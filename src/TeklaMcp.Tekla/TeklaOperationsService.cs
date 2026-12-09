using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using TeklaMcp.Core;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TS = Tekla.Structures;
using TSC = Tekla.Structures.Catalogs;
using TSD = Tekla.Structures.Drawing;
using TSDI = Tekla.Structures.DrawingInternal;
using TSF = Tekla.Structures.Filtering;
using TSFC = Tekla.Structures.Filtering.Categories;
using TSG = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;
using TSMO = Tekla.Structures.Model.Operations;
using TSMUI = Tekla.Structures.Model.UI;

namespace TeklaMcp.Tekla;

/// <summary>
/// Live half of the model-operations area: clash check, IFC4/NC/report exports, catalog
/// validation, detailing writes (bolts, welds, fittings, part cuts, move/copy, combine, bent
/// plates), phases, assemblies, temporary visualization, macros, filters, object signatures and
/// drawing content checks.
///
/// Every member used here exists in the Tekla 2021 AND 2022 Open API (compiled against both NuGet
/// packages); IFC4 export (CreateIFC4ExportFrom*) appeared in 2022 and is called reflectively so a
/// 2021 build still compiles and says so at runtime. TODO(windows): run each operation live — see
/// docs/tekla-api-notes.md "Model operations".
/// </summary>
public sealed partial class TeklaModelService
{
    // -- Selection helpers ----------------------------------------------------------------

    private static List<TSM.ModelObject> SelectByGuids(TSM.Model model, IEnumerable<string> guids, List<string> errors)
    {
        var result = new List<TSM.ModelObject>();
        foreach (var raw in guids ?? Array.Empty<string>())
        {
            var text = (raw ?? "").Trim();
            if (!Guid.TryParse(text, out var g)) { errors.Add("Not a GUID: '" + text + "'."); continue; }
            var mo = model.SelectModelObject(new TS.Identifier(g));
            if (mo == null) { errors.Add("Not found: " + text); continue; }
            result.Add(mo);
        }
        return result;
    }

    private static List<TSM.ModelObject> CurrentUiSelection()
    {
        var list = new List<TSM.ModelObject>();
        var en = new TSMUI.ModelObjectSelector().GetSelectedObjects();
        while (en.MoveNext()) if (en.Current != null) list.Add(en.Current);
        return list;
    }

    private static void SelectInUi(IEnumerable<TSM.ModelObject> objects) =>
        new TSMUI.ModelObjectSelector().Select(new ArrayList(objects.ToList()));

    private static string GuidOf(TSM.ModelObject? mo)
    {
        try { return mo == null ? "" : mo.Identifier.GUID.ToString(); }
        catch { return ""; }
    }

    // -- Clash check -----------------------------------------------------------------------

    public ClashCheckResult RunClashCheck(ClashCheckRequest request)
    {
        var model = GetConnectedModel();
        var result = new ClashCheckResult { Backend = BackendName };
        var errors = new List<string>();
        List<TSM.ModelObject>? previousSelection = null;

        if (request.Guids.Count > 0)
        {
            var objects = SelectByGuids(model, request.Guids, errors);
            result.Warnings.AddRange(errors);
            if (objects.Count == 0) { result.Message = "None of the GUIDs exist; nothing checked."; return result; }
            previousSelection = CurrentUiSelection();
            SelectInUi(objects);
            result.CheckedObjects = objects.Count;
        }
        else if (request.UseSelection)
        {
            result.CheckedObjects = CurrentUiSelection().Count;
            if (result.CheckedObjects == 0) { result.Message = "Nothing is selected in Tekla; nothing checked."; return result; }
        }
        else
        {
            // Tekla checks the selected objects; "whole model" = select every part first.
            var all = new List<TSM.ModelObject>();
            var en = model.GetModelObjectSelector().GetAllObjectsWithType(TSM.ModelObject.ModelObjectEnum.UNKNOWN);
            en.SelectInstances = false;
            while (en.MoveNext()) if (en.Current is TSM.Part p) all.Add(p);
            previousSelection = CurrentUiSelection();
            SelectInUi(all);
            result.CheckedObjects = all.Count;
            result.Warnings.Add("Whole model: every part was selected for the check, then the previous selection restored.");
        }

        var gate = new object();
        var done = new ManualResetEventSlim(false);
        var rows = new List<TSM.ClashCheckData>();
        var events = new TSM.Events();
        var watch = Stopwatch.StartNew();
        try
        {
            events.ClashDetected += data =>
            {
                lock (gate) rows.Add(data);
            };
            events.ClashCheckDone += count =>
            {
                lock (gate) result.ReportedCount = count;
                done.Set();
            };
            events.Register();

            var handler = model.GetClashCheckHandler();
            result.Started = handler.RunClashCheckWithOptions(
                request.BetweenReferenceModels, request.InsideReferenceModels, Math.Max(0, request.MinDistance), request.BetweenParts);
            if (!result.Started)
            {
                result.Message = "Tekla refused to start the clash check (RunClashCheckWithOptions returned false).";
                return result;
            }
            result.Completed = done.Wait(TimeSpan.FromSeconds(Math.Max(5, Math.Min(request.TimeoutSeconds, 55))));
            result.TimedOut = !result.Completed;
            if (result.TimedOut)
            {
                try { handler.StopClashCheck(); } catch { /* best effort */ }
                result.Warnings.Add("The clash check did not finish within the timeout and was stopped: the list is partial. " +
                                    "Check fewer objects (guids) or raise timeoutSeconds.");
            }
            // Detected events can trail ClashCheckDone a little.
            Thread.Sleep(300);
        }
        finally
        {
            try { events.UnRegister(); } catch { /* best effort */ }
            if (previousSelection != null)
                try { SelectInUi(previousSelection); } catch { /* best effort */ }
        }
        result.ElapsedSeconds = Math.Round(watch.Elapsed.TotalSeconds, 1);

        List<TSM.ClashCheckData> snapshot;
        lock (gate) snapshot = rows.ToList();
        result.ClashCount = snapshot.Count;
        foreach (var data in snapshot)
        {
            var type = ClashTypeName(data.Type);
            result.ByType[type] = result.ByType.TryGetValue(type, out var n) ? n + 1 : 1;
            if (result.Clashes.Count >= Math.Max(1, request.MaxClashes)) { result.Truncated = true; continue; }
            var info = new ClashInfo { Type = type, Overlap = Math.Round(data.Overlap, 1) };
            Describe(model, data.Object1, out var g1, out var id1, out var t1, out var n1, out var p1);
            Describe(model, data.Object2, out var g2, out var id2, out var t2, out var n2, out var p2);
            info.Guid1 = g1; info.Id1 = id1; info.Type1 = t1; info.Name1 = n1; info.Profile1 = p1;
            info.Guid2 = g2; info.Id2 = id2; info.Type2 = t2; info.Name2 = n2; info.Profile2 = p2;
            result.Clashes.Add(info);
        }
        result.Message = result.ClashCount + " clash(es)" + (result.Completed ? "" : " so far (partial)") + ".";
        return result;
    }

    private static void Describe(TSM.Model model, TSM.ModelObject? mo, out string guid, out int id, out string? type,
        out string? name, out string? profile)
    {
        guid = ""; id = 0; type = null; name = null; profile = null;
        if (mo == null) return;
        try
        {
            id = mo.Identifier.ID;
            var full = mo.Identifier.ID != 0 ? model.SelectModelObject(mo.Identifier) ?? mo : mo;
            guid = GuidOf(full);
            type = full.GetType().Name;
            if (full is TSM.Part part)
            {
                name = part.Name;
                profile = part.Profile?.ProfileString;
            }
        }
        catch { /* identifiers of reference-model objects may not resolve */ }
    }

    private static string ClashTypeName(TSM.ClashCheckData.ClashTypeEnum type)
    {
        switch (type)
        {
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_CLASH: return "clash";
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_MINDISTANCE: return "min_distance";
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_CUTTHROUGH: return "cut_through";
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_EXACTMATCH: return "exact_match";
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_ISINSIDE: return "is_inside";
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_COMPLEXCLASH: return "complex_clash";
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_FAILEDSOLID: return "failed_solid";
            case TSM.ClashCheckData.ClashTypeEnum.CLASH_TYPE_FAILEDTEST: return "failed_test";
            default: return "invalid";
        }
    }

    // -- Exports ----------------------------------------------------------------------------

    public ModelExportResult ExportModelData(ModelExportRequest request)
    {
        var kind = (request.Kind ?? "").Trim().ToLowerInvariant();
        var result = new ModelExportResult { Operation = "export_" + kind, Applied = request.Apply, Backend = BackendName };
        var model = GetConnectedModel();
        var policy = FilePathPolicy.FromEnvironment(TryGetModelFolder(model));

        string full, error;
        bool ok;
        switch (kind)
        {
            case "ifc":
                ok = policy.TryResolveExportFile(request.Path, new[] { ".ifc", ".ifczip" }, out full, out error);
                break;
            case "report":
                ok = policy.TryResolveExportFile(request.Path, FilePathPolicy.ExportExtensions, out full, out error);
                if (ok && string.IsNullOrWhiteSpace(request.ReportTemplate)) { ok = false; error = "reportTemplate is required."; }
                break;
            case "nc":
                ok = policy.TryResolveExportDirectory(request.Path, out full, out error);
                if (ok && string.IsNullOrWhiteSpace(request.NcSettings)) { ok = false; error = "ncSettings is required (e.g. 'DSTV for profiles')."; }
                break;
            default:
                ok = false; full = ""; error = "Unknown export kind '" + request.Kind + "'. Use ifc, nc or report.";
                break;
        }
        if (!ok)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Errors.Add(error);
            return result;
        }
        result.Path = full;

        var errors = new List<string>();
        List<TSM.ModelObject>? scope = null;
        if (request.Guids.Count > 0)
        {
            scope = SelectByGuids(model, request.Guids, errors);
            result.Warnings.AddRange(errors);
            if (scope.Count == 0) { result.Outcome = WriteOutcome.NotWritten; result.Errors.Add("None of the GUIDs exist."); return result; }
            result.ObjectCount = scope.Count;
        }
        else if (request.UseSelection)
        {
            result.ObjectCount = CurrentUiSelection().Count;
            if (result.ObjectCount == 0) { result.Outcome = WriteOutcome.NotWritten; result.Errors.Add("Nothing is selected in Tekla."); return result; }
        }
        var selected = scope != null || request.UseSelection;

        // Checks Tekla does not explain when it just returns false: a template name that is not in
        // any template folder, and NC on an un-numbered model.
        List<string>? knownTemplates = null;
        if (kind == "report")
        {
            knownTemplates = FindReportTemplates(model);
            if (knownTemplates.Count > 0 &&
                !knownTemplates.Any(t => string.Equals(t, request.ReportTemplate.Trim(), StringComparison.OrdinalIgnoreCase)))
                result.Warnings.Add("Template '" + request.ReportTemplate + "' was not found in the template folders. " +
                                    SuggestTemplates(knownTemplates, request.ReportTemplate));
        }
        else if (kind == "nc")
        {
            try
            {
                if (!TSMO.Operation.IsNumberingUpToDateAll())
                    result.Warnings.Add("Model numbering is not up to date: Tekla creates no NC files for parts " +
                                        "with outdated numbers. Run numbering in Tekla first (tekla_get_numbering_status).");
            }
            catch { /* status only */ }
        }

        if (!request.Apply)
        {
            result.Outcome = WriteOutcome.Planned;
            result.Message = "Preview: " + kind.ToUpperInvariant() + " export of " +
                             (result.ObjectCount?.ToString(CultureInfo.InvariantCulture) ?? "all") + " object(s) to " + full + ".";
            return result;
        }

        var before = DateTime.UtcNow.AddSeconds(-2);
        List<TSM.ModelObject>? previousSelection = null;
        try
        {
            if (scope != null)
            {
                previousSelection = CurrentUiSelection();
                SelectInUi(scope);
            }
            bool done;
            switch (kind)
            {
                case "ifc": done = RunIfcExport(full, selected, request, result); break;
                case "nc":
                    done = selected
                        ? TSMO.Operation.CreateNCFilesFromSelected(request.NcSettings, full)
                        : TSMO.Operation.CreateNCFilesFromAll(request.NcSettings, full);
                    if (!done) result.Errors.Add("Tekla returned false: numbering not up to date, or NC settings '" + request.NcSettings + "' wrong.");
                    break;
                default:
                    done = selected
                        ? TSMO.Operation.CreateReportFromSelected(request.ReportTemplate, full, request.Title1 ?? "", request.Title2 ?? "", request.Title3 ?? "")
                        : TSMO.Operation.CreateReportFromAll(request.ReportTemplate, full, request.Title1 ?? "", request.Title2 ?? "", request.Title3 ?? "");
                    if (!done) result.Errors.Add("Tekla returned false: check the template name '" + request.ReportTemplate + "'." +
                                                 (knownTemplates != null && knownTemplates.Count > 0 ? " " + SuggestTemplates(knownTemplates, request.ReportTemplate) : ""));
                    break;
            }
            CollectOutputs(kind, full, before, result);
            result.Outcome = done && result.Files.Count > 0 ? WriteOutcome.Committed
                : done ? WriteOutcome.Unknown
                : result.Files.Count > 0 ? WriteOutcome.Unknown : WriteOutcome.NotWritten;
            if (done && result.Files.Count == 0)
                result.Message = "Tekla reported success but no new file is at the output yet (reports/exports can finish " +
                                 "asynchronously). Check the path again before exporting a second time.";
        }
        catch (Exception ex)
        {
            result.Errors.Add(ErrorText.Flatten(ex));
            CollectOutputs(kind, full, before, result);
            result.Outcome = result.Files.Count > 0 ? WriteOutcome.Unknown : WriteOutcome.NotWritten;
        }
        finally
        {
            if (previousSelection != null)
                try { SelectInUi(previousSelection); } catch { /* best effort */ }
        }
        return result;
    }

    private static void CollectOutputs(string kind, string full, DateTime since, ModelExportResult result)
    {
        try
        {
            if (kind == "nc")
            {
                if (!Directory.Exists(full)) return;
                foreach (var file in new DirectoryInfo(full).GetFiles("*", SearchOption.AllDirectories)
                             .Where(f => f.LastWriteTimeUtc >= since).OrderBy(f => f.FullName).Take(500))
                    result.Files.Add(new OutputFileInfo { Path = file.FullName, Bytes = file.Length });
                return;
            }
            var info = new FileInfo(full);
            if (info.Exists && info.LastWriteTimeUtc >= since)
                result.Files.Add(new OutputFileInfo { Path = info.FullName, Bytes = info.Length });
        }
        catch { /* listing is evidence only */ }
    }

    /// <summary>
    /// IFC4 via Operation.CreateIFC4ExportFromAll/FromSelected (Tekla 2022+: path, view type,
    /// property-set files, base point, layers-as, object coloring, flags, base point GUID). Called
    /// reflectively so the 2021 build compiles; newer overloads with more parameters are skipped.
    /// </summary>
    private static bool RunIfcExport(string path, bool selected, ModelExportRequest request, ModelExportResult result)
    {
        var operation = typeof(TSMO.Operation);
        var name = selected ? "CreateIFC4ExportFromSelected" : "CreateIFC4ExportFromAll";
        var method = operation.GetMethods().FirstOrDefault(m => m.Name == name && m.GetParameters().Length == 8);
        if (method == null)
        {
            result.Errors.Add("This Tekla version has no Operation." + name + " with the Tekla 2022 signature (IFC4 export needs Tekla 2022+).");
            return false;
        }
        var parameters = method.GetParameters();
        var flagsType = parameters[6].ParameterType;
        var flags = Activator.CreateInstance(flagsType);
        SetFlag(flags, "IsAssembliesEnabled", request.IncludeAssemblies);
        SetFlag(flags, "IsBoltsEnabled", request.IncludeBolts);
        SetFlag(flags, "IsWeldsEnabled", request.IncludeWelds);
        SetFlag(flags, "IsGridsEnabled", request.IncludeGrids);
        SetFlag(flags, "IsRebarsEnabled", request.IncludeRebars);
        SetFlag(flags, "IsPoursEnabled", request.IncludePours);
        SetFlag(flags, "IsSurfaceTreatmentsAndSurfacesEnabled", request.IncludeSurfaceTreatments);
        SetFlag(flags, "IsFlatBeamsAsPlates", request.FlatBeamsAsPlates);
        SetFlag(flags, "IsLocationFromOrganizer", request.LocationFromOrganizer);

        var viewName = (request.IfcViewType ?? "").Trim().ToUpperInvariant();
        if (viewName.Length == 0) viewName = "REFERENCE_VIEW";
        if (!viewName.EndsWith("_VIEW", StringComparison.Ordinal)) viewName += "_VIEW";
        object view, basePoint;
        try { view = Enum.Parse(parameters[1].ParameterType, viewName, true); }
        catch { result.Errors.Add("Unknown IFC view type '" + request.IfcViewType + "'. Use reference_view or design_transfer_view."); return false; }
        var baseName = (request.BasePoint ?? "").Trim().ToLowerInvariant();
        var baseEnum = baseName == "work_plane" ? "WORK_PLANE" : baseName == "base_point" ? "BASE_POINT" : "GLOBAL";
        basePoint = Enum.Parse(parameters[3].ParameterType, baseEnum);

        var psets = request.PropertySets.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        foreach (var pset in psets.Where(p => Path.IsPathRooted(p) && !File.Exists(p)))
            result.Warnings.Add("Property set file not found: " + pset);

        var args = new object[]
        {
            path, view, psets, basePoint,
            string.IsNullOrWhiteSpace(request.LayersAs) ? "__Name__" : request.LayersAs,
            string.IsNullOrWhiteSpace(request.ObjectColoring) ? "ByObjectClass" : request.ObjectColoring,
            flags!, request.BasePointGuid ?? "",
        };
        var ok = (bool)method.Invoke(null, args);
        if (!ok) result.Errors.Add("Tekla returned false from " + name + " (see the Tekla session log for the reason).");
        return ok;
    }

    private static void SetFlag(object? flags, string name, bool value)
    {
        if (flags == null) return;
        var type = flags.GetType();
        var field = type.GetField(name);
        if (field != null && field.FieldType == typeof(bool)) { field.SetValue(flags, value); return; }
        var property = type.GetProperty(name);
        if (property != null && property.CanWrite && property.PropertyType == typeof(bool)) property.SetValue(flags, value, null);
    }

    // -- Catalog validation ----------------------------------------------------------------

    public CatalogCheckResult ValidateCatalogNames(IReadOnlyList<string> profiles, IReadOnlyList<string> materials)
    {
        GetConnectedModel(); // before any other remoting client (see TeklaEnvironmentService)
        var library = new List<string>();
        var prefixes = new List<string>();
        var catalogMaterials = new List<string>();
        var warnings = new List<string>();
        var catalog = new TSC.CatalogHandler();
        if ((profiles?.Count ?? 0) > 0)
        {
            try
            {
                var en = catalog.GetLibraryProfileItems();
                en.SelectInstances = false;
                while (en.MoveNext())
                    if (en.Current is TSC.LibraryProfileItem item && !string.IsNullOrEmpty(item.ProfileName)) library.Add(item.ProfileName);
            }
            catch (Exception ex) { warnings.Add("Library profiles unreadable: " + ErrorText.Flatten(ex)); }
            try
            {
                var en = catalog.GetParametricProfileItems();
                en.SelectInstances = false;
                while (en.MoveNext())
                    if (en.Current is TSC.ParametricProfileItem item && !string.IsNullOrEmpty(item.ProfilePrefix)) prefixes.Add(item.ProfilePrefix);
            }
            catch (Exception ex) { warnings.Add("Parametric profiles unreadable: " + ErrorText.Flatten(ex)); }
        }
        if ((materials?.Count ?? 0) > 0)
        {
            try
            {
                var en = catalog.GetMaterialItems();
                while (en.MoveNext())
                    if (en.Current is TSC.MaterialItem item && !string.IsNullOrEmpty(item.MaterialName)) catalogMaterials.Add(item.MaterialName);
            }
            catch (Exception ex) { warnings.Add("Materials unreadable: " + ErrorText.Flatten(ex)); }
        }
        var result = CatalogValidation.Check(profiles ?? Array.Empty<string>(), materials ?? Array.Empty<string>(),
            library, prefixes, catalogMaterials);
        result.Backend = BackendName;
        if (warnings.Count > 0) result.Message += " " + string.Join(" ", warnings);
        return result;
    }

    // -- Detailing writes ------------------------------------------------------------------

    /// <summary>
    /// Shared apply loop: global work plane, one write per spec, MCP_ORIGIN stamp, one commit,
    /// outcome from <see cref="WriteProgress"/> (AGENTS.md "Outcomes come from what happened").
    /// </summary>
    private WriteResult RunWrites<T>(string operation, IReadOnlyList<T> specs, bool apply,
        Func<TSM.Model, T, WriteResult, (bool Ok, TSM.ModelObject? Created)> write,
        Func<TSM.Model, T, List<string>, ModelObjectInfo?> preview)
    {
        var result = new WriteResult { Operation = operation, Applied = apply, Backend = BackendName };
        var progress = new WriteProgress();
        if (specs == null || specs.Count == 0) { result.Message = "No specs provided."; return Stamp(result, progress); }
        var model = GetConnectedModel();

        if (!apply)
        {
            foreach (var spec in specs)
            {
                var info = preview(model, spec, result.Errors);
                if (info == null) continue;
                result.PlannedCount++;
                if (result.Preview.Count < 20) result.Preview.Add(info);
            }
            return Stamp(result, progress);
        }

        try
        {
            var wph = model.GetWorkPlaneHandler();
            var previous = wph.GetCurrentTransformationPlane();
            wph.SetCurrentTransformationPlane(new TSM.TransformationPlane());
            try
            {
                foreach (var spec in specs)
                {
                    if (preview(model, spec, result.Errors) == null) continue;
                    result.PlannedCount++;
                    try
                    {
                        progress.BeginWrite();
                        var (ok, created) = write(model, spec, result);
                        if (!ok) continue;
                        if (created != null)
                        {
                            try { created.SetUserProperty("MCP_ORIGIN", "mcp:" + operation); } catch { /* not every object takes UDAs */ }
                            var guid = GuidOf(created);
                            if (guid.Length > 0) result.CreatedGuids.Add(guid);
                            try { result.CreatedIds.Add(created.Identifier.ID); } catch { }
                        }
                    }
                    catch (Exception exItem)
                    {
                        progress.ItemFailed(exItem);
                        result.Errors.Add(ErrorText.Flatten(exItem));
                    }
                }
                model.CommitChanges();
                progress.Complete();
            }
            finally { wph.SetCurrentTransformationPlane(previous); }
        }
        catch (Exception ex)
        {
            progress.Fail(ex);
            result.Message = ErrorText.Flatten(ex);
        }
        return Stamp(result, progress);
    }

    private static TSM.Part? PartByGuid(TSM.Model model, string guid, List<string> errors, string role)
    {
        if (!Guid.TryParse((guid ?? "").Trim(), out var g)) { errors.Add(role + ": not a GUID '" + guid + "'."); return null; }
        var mo = model.SelectModelObject(new TS.Identifier(g));
        if (mo is TSM.Part part) return part;
        errors.Add(role + " " + guid + (mo == null ? ": not found." : ": is a " + mo.GetType().Name + ", not a part."));
        return null;
    }

    private static ModelObjectInfo? PreviewPart(TSM.Part? part) => part == null ? null : MapBasic(part);

    public WriteResult CreateBoltGroups(IReadOnlyList<BoltGroupSpec> specs, bool apply) =>
        RunWrites("create_bolts", specs, apply,
            (model, s, result) =>
            {
                var errors = new List<string>();
                var to = PartByGuid(model, s.PartToBoltGuid, errors, "partToBoltTo");
                var be = PartByGuid(model, s.PartToBeBoltedGuid, errors, "partToBeBolted");
                if (to == null || be == null || s.FirstPoint == null || s.SecondPoint == null)
                {
                    result.Errors.AddRange(errors);
                    if (s.FirstPoint == null || s.SecondPoint == null) result.Errors.Add("firstPoint and secondPoint are required.");
                    return (false, null);
                }
                var bolt = new TSM.BoltArray
                {
                    PartToBoltTo = to,
                    PartToBeBolted = be,
                    FirstPosition = ToPoint(s.FirstPoint),
                    SecondPosition = ToPoint(s.SecondPoint),
                    BoltStandard = s.BoltStandard,
                    BoltSize = s.BoltSize,
                    Tolerance = s.Tolerance,
                    BoltType = string.Equals(s.BoltType, "workshop", StringComparison.OrdinalIgnoreCase)
                        ? TSM.BoltGroup.BoltTypeEnum.BOLT_TYPE_WORKSHOP
                        : TSM.BoltGroup.BoltTypeEnum.BOLT_TYPE_SITE,
                };
                bolt.StartPointOffset.Dx = s.StartPointOffsetDx;
                bolt.EndPointOffset.Dx = s.EndPointOffsetDx;
                foreach (var d in s.DistancesX.DefaultIfEmpty(0)) bolt.AddBoltDistX(d);
                foreach (var d in s.DistancesY.DefaultIfEmpty(0)) bolt.AddBoltDistY(d);
                ApplyPosition(bolt.Position, s.Plane, s.PlaneOffset, s.Rotation, s.RotationOffset, s.Depth, s.DepthOffset, result.Errors);
                foreach (var other in s.OtherPartGuids)
                {
                    var part = PartByGuid(model, other, result.Errors, "otherPart");
                    if (part != null) bolt.AddOtherPartToBolt(part);
                }
                if (!bolt.Insert()) { result.Errors.Add("BoltArray.Insert() refused (" + s.PartToBoltGuid + ")."); return (false, null); }
                result.CreatedCount++;
                return (true, bolt);
            },
            (model, s, errors) =>
            {
                var to = PartByGuid(model, s.PartToBoltGuid, errors, "partToBoltTo");
                var be = PartByGuid(model, s.PartToBeBoltedGuid, errors, "partToBeBolted");
                return to != null && be != null ? PreviewPart(to) : null;
            });

    private static void ApplyPosition(TSM.Position position, string? plane, double? planeOffset, string? rotation,
        double? rotationOffset, string? depth, double? depthOffset, List<string> errors)
    {
        if (!string.IsNullOrWhiteSpace(plane))
        {
            if (Enum.TryParse<TSM.Position.PlaneEnum>(plane, true, out var p)) position.Plane = p;
            else errors.Add("Unknown plane '" + plane + "' (LEFT, MIDDLE, RIGHT).");
        }
        if (planeOffset.HasValue) position.PlaneOffset = planeOffset.Value;
        if (!string.IsNullOrWhiteSpace(rotation))
        {
            if (Enum.TryParse<TSM.Position.RotationEnum>(rotation, true, out var r)) position.Rotation = r;
            else errors.Add("Unknown rotation '" + rotation + "' (FRONT, TOP, BACK, BELOW).");
        }
        if (rotationOffset.HasValue) position.RotationOffset = rotationOffset.Value;
        if (!string.IsNullOrWhiteSpace(depth))
        {
            if (Enum.TryParse<TSM.Position.DepthEnum>(depth, true, out var d)) position.Depth = d;
            else errors.Add("Unknown depth '" + depth + "' (FRONT, MIDDLE, BEHIND).");
        }
        if (depthOffset.HasValue) position.DepthOffset = depthOffset.Value;
    }

    public WriteResult CreateWelds(IReadOnlyList<WeldSpec> specs, bool apply) =>
        RunWrites("create_welds", specs, apply,
            (model, s, result) =>
            {
                var main = PartByGuid(model, s.MainPartGuid, result.Errors, "mainPart");
                var secondary = PartByGuid(model, s.SecondaryPartGuid, result.Errors, "secondaryPart");
                if (main == null || secondary == null) return (false, null);
                if (!TryWeldType(s.TypeAbove, out var above)) { result.Errors.Add("Unknown weld type '" + s.TypeAbove + "'."); return (false, null); }
                var weld = new TSM.Weld
                {
                    MainObject = main,
                    SecondaryObject = secondary,
                    TypeAbove = above,
                    SizeAbove = s.SizeAbove,
                    AroundWeld = s.AroundWeld,
                    ShopWeld = s.ShopWeld,
                };
                if (!string.IsNullOrWhiteSpace(s.TypeBelow))
                {
                    if (!TryWeldType(s.TypeBelow!, out var below)) { result.Errors.Add("Unknown weld type '" + s.TypeBelow + "'."); return (false, null); }
                    weld.TypeBelow = below;
                    weld.SizeBelow = s.SizeBelow;
                }
                if (!weld.Insert()) { result.Errors.Add("Weld.Insert() refused (" + s.MainPartGuid + " + " + s.SecondaryPartGuid + ")."); return (false, null); }
                result.CreatedCount++;
                return (true, weld);
            },
            (model, s, errors) =>
            {
                var main = PartByGuid(model, s.MainPartGuid, errors, "mainPart");
                var secondary = PartByGuid(model, s.SecondaryPartGuid, errors, "secondaryPart");
                if (!TryWeldType(s.TypeAbove, out _)) { errors.Add("Unknown weld type '" + s.TypeAbove + "'."); return null; }
                return main != null && secondary != null ? PreviewPart(main) : null;
            });

    private static bool TryWeldType(string text, out TSM.BaseWeld.WeldTypeEnum type)
    {
        var key = (text ?? "").Trim().ToUpperInvariant().Replace(' ', '_');
        if (!key.StartsWith("WELD_TYPE_", StringComparison.Ordinal)) key = "WELD_TYPE_" + key;
        return Enum.TryParse(key, true, out type);
    }

    public WriteResult CreateCuts(IReadOnlyList<CutSpec> specs, bool apply) =>
        RunWrites("create_cuts", specs, apply,
            (model, s, result) =>
            {
                var target = PartByGuid(model, s.TargetGuid, result.Errors, "target");
                if (target == null) return (false, null);
                if (string.Equals(s.Kind, "part_cut", StringComparison.OrdinalIgnoreCase))
                {
                    var cutter = PartByGuid(model, s.CutterGuid ?? "", result.Errors, "cutter");
                    if (cutter == null) return (false, null);
                    var boolean = new TSM.BooleanPart { Father = target, Type = TSM.BooleanPart.BooleanTypeEnum.BOOLEAN_CUT };
                    boolean.SetOperativePart(cutter);
                    if (!boolean.Insert()) { result.Errors.Add("BooleanPart.Insert() refused (" + s.TargetGuid + ")."); return (false, null); }
                    result.CreatedCount++;
                    if (s.DeleteCutter)
                    {
                        if (cutter.Delete()) result.DeletedCount++;
                        else result.Errors.Add("The cut was made, but deleting the cutter part " + s.CutterGuid + " was refused.");
                    }
                    return (true, boolean);
                }
                if (s.Origin == null || s.AxisX == null || s.AxisY == null)
                {
                    result.Errors.Add("fitting needs origin, axisX and axisY.");
                    return (false, null);
                }
                var fitting = new TSM.Fitting
                {
                    Father = target,
                    Plane = new TSM.Plane
                    {
                        Origin = ToPoint(s.Origin),
                        AxisX = new TSG.Vector(s.AxisX.X, s.AxisX.Y, s.AxisX.Z),
                        AxisY = new TSG.Vector(s.AxisY.X, s.AxisY.Y, s.AxisY.Z),
                    },
                };
                if (!fitting.Insert()) { result.Errors.Add("Fitting.Insert() refused (" + s.TargetGuid + ")."); return (false, null); }
                result.CreatedCount++;
                return (true, fitting);
            },
            (model, s, errors) =>
            {
                var target = PartByGuid(model, s.TargetGuid, errors, "target");
                if (string.Equals(s.Kind, "part_cut", StringComparison.OrdinalIgnoreCase) &&
                    PartByGuid(model, s.CutterGuid ?? "", errors, "cutter") == null) return null;
                return PreviewPart(target);
            });

    public WriteResult TransformObjects(TransformSpec spec, bool apply)
    {
        var copies = spec.Copy ? Math.Max(1, Math.Min(spec.Copies, 100)) : 1;
        var items = spec.Guids.ToList();
        var touched = new List<TSM.ModelObject>();
        var transformResult = RunWrites(spec.Copy ? "copy" : "move", items, apply,
            (model, guid, result) =>
            {
                var errors = new List<string>();
                var mo = SelectByGuids(model, new[] { guid }, errors).FirstOrDefault();
                if (mo == null) { result.Errors.AddRange(errors); return (false, null); }
                if (!spec.Copy)
                {
                    if (!TSMO.Operation.MoveObject(mo, new TSG.Vector(spec.Dx, spec.Dy, spec.Dz)))
                    { result.Errors.Add("MoveObject refused " + guid + "."); return (false, null); }
                    touched.Add(mo);
                    result.ModifiedCount++;
                    return (true, null);
                }
                TSM.ModelObject? last = null;
                for (var k = 1; k <= copies; k++)
                {
                    var copy = TSMO.Operation.CopyObject(mo, new TSG.Vector(spec.Dx * k, spec.Dy * k, spec.Dz * k));
                    if (copy == null) { result.Errors.Add("CopyObject refused " + guid + " (copy " + k + ")."); break; }
                    result.CreatedCount++;
                    touched.Add(copy);
                    var g = GuidOf(copy);
                    if (g.Length > 0 && k < copies) result.CreatedGuids.Add(g);
                    last = copy;
                }
                return (last != null, last);
            },
            (model, guid, errors) =>
            {
                var mo = SelectByGuids(model, new[] { guid }, errors).FirstOrDefault();
                return mo == null ? null : MapBasic(mo) ?? new ModelObjectInfo { Guid = guid, Type = mo.GetType().Name };
            });
        if (spec.UpdateComponents && !apply)
        {
            var model = GetConnectedModel();
            var errs = new List<string>();
            var objects = SelectByGuids(model, items, errs);
            var count = CollectComponents(objects).Count;
            if (count > 0)
                transformResult.Message = AppendNote(transformResult.Message,
                    count + " component(s) attached to these objects will be updated (Modify) after the move/copy.");
        }
        if (spec.UpdateComponents && apply && touched.Count > 0)
        {
            var (ok, failed, notes) = ModifyComponents(GetConnectedModel(), CollectComponents(touched));
            transformResult.Message = AppendNote(transformResult.Message,
                "Components updated: " + ok + (failed > 0 ? ", failed: " + failed + " (" + string.Join("; ", notes.Take(10)) + ")" : "") + ".");
            if (failed > 0) transformResult.Errors.AddRange(notes.Take(20));
        }
        if (!apply || touched.Count > 0) AfterWriteNumbering(transformResult, spec.Renumber, apply);
        return transformResult;
    }

    public WriteResult RefreshComponents(IReadOnlyList<string> guids, bool useSelection, int limit, bool apply, bool renumber = false)
    {
        var model = GetConnectedModel();
        var result = new WriteResult { Operation = "refresh_components", Applied = apply, Backend = BackendName };
        var errors = new List<string>();
        var objects = guids.Count > 0 ? SelectByGuids(model, guids, errors)
            : useSelection ? CurrentUiSelection() : new List<TSM.ModelObject>();
        result.Errors.AddRange(errors);
        if (objects.Count == 0)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Message = guids.Count > 0 ? "None of the GUIDs exist." : "Give guids or useSelection=true (nothing selected).";
            return result;
        }
        var components = CollectComponents(objects).Take(Math.Max(1, Math.Min(limit, 5000))).ToList();
        result.PlannedCount = components.Count;
        foreach (var c in components.Take(50))
            result.ComponentPreview.Add(new ComponentInfo { Guid = GuidOf(c), Id = c.Identifier.ID, Name = c.Name, Number = c.Number, Type = c.GetType().Name });
        if (!apply)
        {
            result.Outcome = WriteOutcome.Planned;
            result.Message = components.Count + " component(s) attached to " + objects.Count + " object(s) would be updated (Modify).";
            AfterWriteNumbering(result, renumber, false);
            return result;
        }
        var (ok, failed, notes) = ModifyComponents(model, components);
        result.ModifiedCount = ok;
        result.Errors.AddRange(notes.Take(50));
        result.Outcome = failed == 0 ? WriteOutcome.Committed : ok > 0 ? WriteOutcome.Partial : WriteOutcome.NotWritten;
        result.Message = "Components updated: " + ok + (failed > 0 ? ", failed: " + failed : "") + ".";
        if (ok > 0) AfterWriteNumbering(result, renumber, true);
        return result;
    }

    /// <summary>After a geometry/component change: run numbering (renumber) or at least warn when
    /// numbering is out of date. Preview only describes what would happen.</summary>
    private void AfterWriteNumbering(WriteResult result, bool renumber, bool apply)
    {
        if (!apply)
        {
            result.Message = AppendNote(result.Message, renumber
                ? "Numbering (modified objects, current settings) will run afterwards (renumber=true)."
                : "Numbering will not run (renumber=false); positions may become out of date.");
            return;
        }
        if (renumber)
        {
            var n = RunNumbering(true);
            result.Message = AppendNote(result.Message, "Numbering: " + (n.Message ?? ""));
            result.Errors.AddRange(n.Errors.Select(e => "numbering: " + e));
            return;
        }
        bool? upToDate = null;
        try { upToDate = TSMO.Operation.IsNumberingUpToDateAll(); } catch { }
        if (upToDate == false)
            result.Message = AppendNote(result.Message, "WARNING: model numbering is not up to date; run tekla_run_numbering before drawings/reports/NC.");
    }

    /// <summary>Components (connections, details, components) attached to parts; assemblies
    /// contribute their main and secondary parts. De-duplicated by ID.</summary>
    private static List<TSM.BaseComponent> CollectComponents(IEnumerable<TSM.ModelObject> objects)
    {
        var parts = new List<TSM.Part>();
        foreach (var mo in objects)
        {
            if (mo is TSM.Part p) parts.Add(p);
            else if (mo is TSM.Assembly a)
            {
                if (a.GetMainPart() is TSM.Part main) parts.Add(main);
                foreach (var s in a.GetSecondaries()) if (s is TSM.Part sp) parts.Add(sp);
            }
        }
        var seen = new HashSet<int>();
        var list = new List<TSM.BaseComponent>();
        foreach (var mo in objects)
            if (mo is TSM.BaseComponent bc && seen.Add(bc.Identifier.ID)) list.Add(bc);
        foreach (var part in parts)
        {
            try
            {
                var e = part.GetComponents();
                while (e.MoveNext())
                    if (e.Current is TSM.BaseComponent c && seen.Add(c.Identifier.ID)) list.Add(c);
            }
            catch { /* part without components */ }
        }
        return list;
    }

    private static (int Ok, int Failed, List<string> Notes) ModifyComponents(TSM.Model model, List<TSM.BaseComponent> components)
    {
        int ok = 0, failed = 0;
        var notes = new List<string>();
        foreach (var c in components)
        {
            try
            {
                if (c.Select() && c.Modify()) ok++;
                else { failed++; notes.Add(c.Name + " " + GuidOf(c) + ": Modify refused"); }
            }
            catch (Exception ex) { failed++; notes.Add(c.Name + " " + GuidOf(c) + ": " + ErrorText.Flatten(ex)); }
        }
        if (ok > 0) model.CommitChanges();
        return (ok, failed, notes);
    }

    private static string AppendNote(string? message, string note) =>
        string.IsNullOrEmpty(message) ? note : message + " " + note;

    public WriteResult JoinParts(IReadOnlyList<JoinPartsSpec> specs, bool apply) =>
        RunWrites("join_parts", specs, apply,
            (model, s, result) =>
            {
                var a = PartByGuid(model, s.FirstGuid, result.Errors, "first");
                var b = PartByGuid(model, s.SecondGuid, result.Errors, "second");
                if (a == null || b == null) return (false, null);
                var kind = (s.Kind ?? "").Trim().ToLowerInvariant();
                if (kind == "combine")
                {
                    if (!(a is TSM.Beam beamA) || !(b is TSM.Beam beamB)) { result.Errors.Add("combine needs two beams."); return (false, null); }
                    var combined = TSMO.Operation.Combine(beamA, beamB);
                    if (combined == null) { result.Errors.Add("Operation.Combine refused " + s.FirstGuid + " + " + s.SecondGuid + "."); return (false, null); }
                    result.ModifiedCount++;
                    result.DeletedCount++;
                    return (true, null);
                }
                if (kind == "bent_plate")
                {
                    var bent = s.Radius.HasValue
                        ? TSMO.Operation.CreateBentPlateByParts(a, b, s.Radius.Value)
                        : TSMO.Operation.CreateBentPlateByParts(a, b);
                    if (bent == null) { result.Errors.Add("CreateBentPlateByParts refused " + s.FirstGuid + " + " + s.SecondGuid + "."); return (false, null); }
                    result.CreatedCount++;
                    result.DeletedCount += 2;
                    return (true, bent);
                }
                result.Errors.Add("Unknown kind '" + s.Kind + "' (combine, bent_plate).");
                return (false, null);
            },
            (model, s, errors) =>
            {
                var a = PartByGuid(model, s.FirstGuid, errors, "first");
                var b = PartByGuid(model, s.SecondGuid, errors, "second");
                var kind = (s.Kind ?? "").Trim().ToLowerInvariant();
                if (kind == "combine" && (!(a is TSM.Beam) || !(b is TSM.Beam))) { errors.Add("combine needs two beams."); return null; }
                if (kind != "combine" && kind != "bent_plate") { errors.Add("Unknown kind '" + s.Kind + "'."); return null; }
                return a != null && b != null ? PreviewPart(a) : null;
            });

    // -- Phases, assemblies -----------------------------------------------------------------

    public PhaseListResult GetPhases()
    {
        var model = GetConnectedModel();
        var result = new PhaseListResult { Backend = BackendName };
        var phases = model.GetPhases();
        foreach (var item in phases)
            if (item is TSM.Phase phase)
                result.Phases.Add(new PhaseInfo
                {
                    Number = phase.PhaseNumber,
                    Name = phase.PhaseName ?? "",
                    Comment = phase.PhaseComment ?? "",
                    IsCurrent = phase.IsCurrentPhase != 0,
                });
        result.Phases = result.Phases.OrderBy(p => p.Number).ToList();
        return result;
    }

    public WriteResult CreatePhase(int number, string name, string? comment, bool apply)
    {
        var result = new WriteResult { Operation = "create_phase", Applied = apply, Backend = BackendName };
        var progress = new WriteProgress();
        if (GetPhases().Phases.Any(p => p.Number == number))
        {
            result.Errors.Add("Phase " + number + " already exists.");
            return Stamp(result, progress);
        }
        result.PlannedCount = 1;
        if (!apply) return Stamp(result, progress);
        var model = GetConnectedModel();
        try
        {
            progress.BeginWrite();
            var phase = new TSM.Phase(number, name ?? "", comment ?? "", 0);
            if (phase.Insert()) { result.CreatedCount = 1; result.CreatedIds.Add(number); }
            else result.Errors.Add("Phase.Insert() refused phase " + number + ".");
            model.CommitChanges();
            progress.Complete();
        }
        catch (Exception ex) { progress.Fail(ex); result.Message = ErrorText.Flatten(ex); }
        return Stamp(result, progress);
    }

    public WriteResult SetObjectsPhase(IReadOnlyList<string> guids, int phaseNumber, bool apply)
    {
        if (GetPhases().Phases.All(p => p.Number != phaseNumber))
            return new WriteResult
            {
                Operation = "set_phase", Applied = apply, Backend = BackendName, Outcome = WriteOutcome.NotWritten,
                Message = "Phase " + phaseNumber + " does not exist — create it with tekla_create_phase first.",
            };
        return RunWrites("set_phase", guids, apply,
            (model, guid, result) =>
            {
                var errors = new List<string>();
                var mo = SelectByGuids(model, new[] { guid }, errors).FirstOrDefault();
                if (mo == null) { result.Errors.AddRange(errors); return (false, null); }
                var phase = new TSM.Phase(phaseNumber);
                // SetPhase writes the phase itself; a following Modify() can write the object's
                // cached (old) phase back — live Tekla 2022 reported success while PHASE stayed.
                // So: SetPhase, read back, and only then try Modify as a fallback.
                if (!mo.SetPhase(phase)) { result.Errors.Add("SetPhase refused " + guid + "."); return (false, null); }
                if (ReadPhase(model, guid) != phaseNumber)
                {
                    mo.Modify();
                    if (ReadPhase(model, guid) != phaseNumber)
                    {
                        result.Errors.Add("Tekla accepted SetPhase but " + guid + " is still in phase " +
                                          ReadPhase(model, guid) + ".");
                        return (false, null);
                    }
                }
                result.ModifiedCount++;
                return (true, null);
            },
            (model, guid, errors) =>
            {
                var mo = SelectByGuids(model, new[] { guid }, errors).FirstOrDefault();
                return mo == null ? null : MapBasic(mo) ?? new ModelObjectInfo { Guid = guid, Type = mo.GetType().Name };
            });
    }

    private static int ReadPhase(TSM.Model model, string guid)
    {
        try
        {
            var fresh = model.SelectModelObject(new TS.Identifier(new Guid(guid)));
            if (fresh != null && fresh.GetPhase(out TSM.Phase p)) return p.PhaseNumber;
        }
        catch { /* unreadable */ }
        return -1;
    }

    public WriteResult AttachToAssembly(string mainGuid, IReadOnlyList<string> guids, bool asSubAssemblies, bool apply)
    {
        var model = GetConnectedModel();
        var errors = new List<string>();
        var main = SelectByGuids(model, new[] { mainGuid }, errors).FirstOrDefault();
        var target = main is TSM.Assembly a ? a : (main as TSM.Part)?.GetAssembly();
        if (target == null)
            return new WriteResult
            {
                Operation = "attach", Applied = apply, Backend = BackendName, Outcome = WriteOutcome.NotWritten,
                Message = "mainGuid must be a part or an assembly. " + string.Join(" ", errors),
            };
        // Parts already in the target assembly would only make Assembly.Add fail (or do nothing):
        // leave them out and say so.
        var already = new List<string>();
        if (!asSubAssemblies)
        {
            foreach (var guid in guids)
            {
                var errs = new List<string>();
                var part = SelectByGuids(model, new[] { guid }, errs).FirstOrDefault() as TSM.Part;
                var own = part?.GetAssembly();
                if (own != null && own.Identifier.ID == target.Identifier.ID) already.Add(guid);
            }
        }
        var todo = guids.Where(g => !already.Contains(g)).ToList();
        var alreadyNote = already.Count == 0 ? null
            : already.Count + " object(s) already belong to the target assembly and were left out: " + string.Join(", ", already) + ".";
        if (todo.Count == 0)
            return new WriteResult
            {
                Operation = asSubAssemblies ? "attach_subassemblies" : "attach_parts", Applied = apply,
                Backend = BackendName, Outcome = WriteOutcome.NotWritten, Message = alreadyNote,
            };
        var attachResult = RunWrites(asSubAssemblies ? "attach_subassemblies" : "attach_parts", todo, apply,
            (m, guid, result) =>
            {
                var errs = new List<string>();
                var mo = SelectByGuids(m, new[] { guid }, errs).FirstOrDefault();
                if (mo == null) { result.Errors.AddRange(errs); return (false, null); }
                bool added;
                if (asSubAssemblies)
                {
                    var sub = mo is TSM.Assembly sa ? sa : (mo as TSM.Part)?.GetAssembly();
                    added = sub != null && target.Add(sub);
                }
                else if (mo is TSM.Reinforcement rebar)
                {
                    // Rebars are re-hosted: the host part becomes their Father.
                    var hostPart = main as TSM.Part ?? target.GetMainPart() as TSM.Part;
                    if (hostPart == null) { result.Errors.Add("No host part for rebar " + guid + "."); return (false, null); }
                    rebar.Father = hostPart;
                    if (!rebar.Modify()) { result.Errors.Add("Rebar.Modify refused " + guid + "."); return (false, null); }
                    result.ModifiedCount++;
                    return (true, null);
                }
                else added = mo is TSM.IAssemblable item && target.Add(item);
                if (!added || !target.Modify()) { result.Errors.Add("Assembly.Add refused " + guid + "."); return (false, null); }
                result.ModifiedCount++;
                return (true, null);
            },
            (m, guid, errs) =>
            {
                var mo = SelectByGuids(m, new[] { guid }, errs).FirstOrDefault();
                return mo == null ? null : MapBasic(mo) ?? new ModelObjectInfo { Guid = guid, Type = mo.GetType().Name };
            });
        if (alreadyNote != null)
            attachResult.Message = string.IsNullOrEmpty(attachResult.Message) ? alreadyNote : attachResult.Message + " " + alreadyNote;
        return attachResult;
    }

    // -- Temporary visualization --------------------------------------------------------------

    private static int RedrawVisibleViews()
    {
        var n = 0;
        try
        {
            var views = TSMUI.ViewHandler.GetVisibleViews();
            while (views.MoveNext())
                if (views.Current is TSMUI.View v && TSMUI.ViewHandler.RedrawView(v)) n++;
        }
        catch { /* UI not available */ }
        return n;
    }

    public VisualizationResult Visualize(VisualizationRequest request)
    {
        var model = GetConnectedModel();
        var action = (request.Action ?? "").Trim().ToLowerInvariant();
        var result = new VisualizationResult { Backend = BackendName, Action = action };
        var errors = new List<string>();
        var objects = request.Guids.Count > 0 ? SelectByGuids(model, request.Guids, errors)
            : request.UseSelection ? CurrentUiSelection() : new List<TSM.ModelObject>();
        result.Warnings.AddRange(errors);
        result.AffectedObjects = objects.Count;
        try
        {
            switch (action)
            {
                case "color":
                    RequireObjects(objects, action);
                    result.Succeeded = TSMUI.ModelObjectVisualization.SetTemporaryState(objects,
                        new TSMUI.Color(Clamp(request.Red), Clamp(request.Green), Clamp(request.Blue)));
                    break;
                case "hide":
                    RequireObjects(objects, action);
                    result.Succeeded = TSMUI.ModelObjectVisualization.SetTransparency(objects, TSMUI.TemporaryTransparency.HIDDEN);
                    break;
                case "transparent":
                    RequireObjects(objects, action);
                    result.Succeeded = TSMUI.ModelObjectVisualization.SetTransparency(objects, TSMUI.TemporaryTransparency.TRANSPARENT);
                    break;
                case "show_only":
                    RequireObjects(objects, action);
                    result.Succeeded = TSMUI.ModelObjectVisualization.SetTransparencyForAll(TSMUI.TemporaryTransparency.HIDDEN) &&
                                       TSMUI.ModelObjectVisualization.SetTransparency(objects, TSMUI.TemporaryTransparency.VISIBLE);
                    break;
                case "zoom":
                    RequireObjects(objects, action);
                    result.Succeeded = ZoomTo(model, objects);
                    break;
                case "draw":
                    var drawer = new TSMUI.GraphicsDrawer();
                    var color = new TSMUI.Color(Clamp(request.Red), Clamp(request.Green), Clamp(request.Blue));
                    var drawn = 0;
                    foreach (var g in request.Graphics)
                    {
                        if (g.Point == null) continue;
                        var ok = string.Equals(g.Kind, "line", StringComparison.OrdinalIgnoreCase) && g.EndPoint != null
                            ? drawer.DrawLineSegment(ToPoint(g.Point), ToPoint(g.EndPoint), color)
                            : drawer.DrawText(ToPoint(g.Point), g.Text ?? "", color);
                        if (ok) drawn++;
                    }
                    result.AffectedObjects = drawn;
                    result.Succeeded = drawn > 0;
                    break;
                case "clear":
                    result.Succeeded = TSMUI.ModelObjectVisualization.ClearAllTemporaryStates();
                    RedrawVisibleViews();
                    result.AffectedObjects = 0;
                    result.Message = "Temporary colors/visibility cleared and views redrawn (temporary text/lines removed).";
                    break;
                case "redraw":
                    result.AffectedObjects = RedrawVisibleViews();
                    result.Succeeded = true;
                    break;
                default:
                    result.Message = "Unknown action '" + request.Action + "'. Use color, hide, transparent, show_only, zoom, draw, clear or redraw.";
                    return result;
            }
        }
        catch (InvalidOperationException ex)
        {
            result.Message = ex.Message;
            return result;
        }
        if (!result.Succeeded && result.Message == null) result.Message = "Tekla refused the '" + action + "' request.";
        return result;
    }

    private static void RequireObjects(List<TSM.ModelObject> objects, string action)
    {
        if (objects.Count == 0) throw new InvalidOperationException("'" + action + "' needs objects: pass guids or useSelection=true.");
    }

    private static double Clamp(double v) => Math.Max(0, Math.Min(1, v));

    private static bool ZoomTo(TSM.Model model, List<TSM.ModelObject> objects)
    {
        return InGlobalWorkPlane(model, () =>
        {
            double[]? box = null;
            foreach (var mo in objects)
            {
                if (!(mo is TSM.Part part)) continue;
                var solid = part.GetSolid();
                if (solid == null) continue;
                var b = new[] { solid.MinimumPoint.X, solid.MinimumPoint.Y, solid.MinimumPoint.Z, solid.MaximumPoint.X, solid.MaximumPoint.Y, solid.MaximumPoint.Z };
                if (box == null) box = b;
                else for (var i = 0; i < 3; i++) { box[i] = Math.Min(box[i], b[i]); box[i + 3] = Math.Max(box[i + 3], b[i + 3]); }
            }
            if (box == null) return false;
            const double margin = 500;
            return TSMUI.ViewHandler.ZoomToBoundingBox(new TSG.AABB(
                new TSG.Point(box[0] - margin, box[1] - margin, box[2] - margin),
                new TSG.Point(box[3] + margin, box[4] + margin, box[5] + margin)));
        });
    }

    /// <summary>Report template names (.rpt, without extension) in the model folder and the
    /// XS_TEMPLATE_DIRECTORY / XS_TEMPLATE_DIRECTORY_SYSTEM / XS_PROJECT / XS_FIRM folders.</summary>
    private static List<string> FindReportTemplates(TSM.Model model)
    {
        var dirs = new List<string>();
        var modelFolder = TryGetModelFolder(model);
        if (!string.IsNullOrEmpty(modelFolder)) dirs.Add(modelFolder!);
        foreach (var option in new[] { "XS_TEMPLATE_DIRECTORY", "XS_TEMPLATE_DIRECTORY_SYSTEM", "XS_PROJECT", "XS_FIRM" })
        {
            var raw = "";
            try { TS.TeklaStructuresSettings.GetAdvancedOption(option, ref raw); } catch { continue; }
            dirs.AddRange((raw ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim()));
        }
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir, "*.rpt"))
                    names.Add(Path.GetFileNameWithoutExtension(file));
            }
            catch { /* unreadable folder */ }
        }
        return names.ToList();
    }

    private static string SuggestTemplates(List<string> templates, string wanted)
    {
        var key = (wanted ?? "").Trim().ToLowerInvariant().Replace("_", "").Replace(" ", "");
        var close = templates
            .Where(t => key.Length >= 3 && (t.ToLowerInvariant().Replace("_", "").Replace(" ", "").Contains(key.Substring(0, Math.Min(key.Length, 5)))))
            .Take(10).ToList();
        var list = close.Count > 0 ? close : templates.Take(20).ToList();
        return (close.Count > 0 ? "Similar: " : "Available (first 20 of " + templates.Count + "): ") + string.Join(", ", list) + ".";
    }

    // -- Macros -----------------------------------------------------------------------------

    public MacroListResult ListMacros()
    {
        GetConnectedModel();
        var result = new MacroListResult { Backend = BackendName };
        var raw = "";
        TS.TeklaStructuresSettings.GetAdvancedOption("XS_MACRO_DIRECTORY", ref raw);
        foreach (var entry in (raw ?? "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim()))
        {
            string dir;
            try { dir = Path.GetFullPath(entry).TrimEnd('\\', '/'); } catch { dir = entry; }
            if (!Directory.Exists(dir) || result.Directories.Contains(dir, StringComparer.OrdinalIgnoreCase)) continue;
            result.Directories.Add(dir);
            foreach (var kind in new[] { "modeling", "drawings" })
            {
                var sub = Path.Combine(dir, kind);
                if (!Directory.Exists(sub)) continue;
                foreach (var file in Directory.GetFiles(sub, "*.cs").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    result.Macros.Add(new MacroInfo { Name = Path.GetFileName(file), Kind = kind, Path = file });
            }
        }
        result.Message = result.Directories.Count == 0
            ? "XS_MACRO_DIRECTORY has no existing folder ('" + raw + "')."
            : result.Macros.Count + " macro(s) in " + result.Directories.Count + " folder(s).";
        return result;
    }

    public WriteResult RunMacro(string name, bool apply)
    {
        var result = new WriteResult { Operation = "run_macro", Applied = apply, Backend = BackendName };
        var progress = new WriteProgress();
        var macros = ListMacros().Macros;
        var macro = macros.FirstOrDefault(m => string.Equals(m.Name, (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) ??
                    macros.FirstOrDefault(m => string.Equals(Path.GetFileNameWithoutExtension(m.Name), (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        if (macro == null)
        {
            result.Message = "Macro '" + name + "' not found in the XS_MACRO_DIRECTORY folders (tekla_list_macros).";
            return Stamp(result, progress);
        }
        result.PlannedCount = 1;
        result.Message = macro.Path;
        if (!apply) return Stamp(result, progress);
        try
        {
            if (TSMO.Operation.IsMacroRunning())
            {
                result.Errors.Add("Another macro is still running in Tekla; try again when it ends.");
                return Stamp(result, progress);
            }
            progress.BeginWrite(); // a macro can change anything
            var relative = macro.Kind == "drawings" ? @"..\drawings\" + macro.Name : macro.Name;
            if (!TSMO.Operation.RunMacro(relative)) { result.Errors.Add("Operation.RunMacro returned false."); return Stamp(result, progress); }
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (TSMO.Operation.IsMacroRunning() && DateTime.UtcNow < deadline) Thread.Sleep(200);
            result.ModifiedCount = 1;
            if (TSMO.Operation.IsMacroRunning())
                result.Message = macro.Path + " — still running after 45 s; its effect is not complete yet.";
            progress.Complete();
        }
        catch (Exception ex) { progress.Fail(ex); result.Errors.Add(ErrorText.Flatten(ex)); }
        return Stamp(result, progress);
    }

    // -- Numbering ----------------------------------------------------------------------------

    // Tekla 2022 Open API has no numbering call; the only route is the Akit command that Tekla's own
    // macro CleanUpNumberingBeforeCreatingDrawings.cs uses ("acmd_partnumbers_all", current numbering
    // settings). The macro file is written under %LOCALAPPDATA%\TeklaMcp\macros, never into the Tekla
    // installation folder, and is run through Operation.RunMacro with a path relative to the macro folder.
    private const string NumberingMacroName = "TeklaMcp_RunNumbering.cs";
    private const string NumberingMacroBody =
        "namespace Tekla.Technology.Akit.UserScript\r\n{\r\n    public class Script\r\n    {\r\n" +
        "        public static void Run(Tekla.Technology.Akit.IScript akit)\r\n        {\r\n" +
        "            akit.Callback(\"acmd_partnumbers_all\", \"\", \"main_frame\");\r\n" +
        "        }\r\n    }\r\n}\r\n";

    public WriteResult RunNumbering(bool apply)
    {
        GetConnectedModel();
        var result = new WriteResult { Operation = "run_numbering", Applied = apply, Backend = BackendName };
        var progress = new WriteProgress();
        bool? before = null;
        try { before = TSMO.Operation.IsNumberingUpToDateAll(); } catch { }
        result.PlannedCount = 1;
        result.Message = "Numbering up to date before: " + (before?.ToString() ?? "unknown") +
                         ". Runs Akit 'acmd_partnumbers_all' (Numbering > Number modified objects, current numbering settings).";
        if (!apply) return Stamp(result, progress);

        var macroDirs = ListMacros().Directories;
        if (macroDirs.Count == 0) { result.Errors.Add("XS_MACRO_DIRECTORY has no existing folder; cannot run a macro."); return Stamp(result, progress); }
        try
        {
            if (TSMO.Operation.IsMacroRunning())
            {
                result.Errors.Add("Another macro is still running in Tekla; try again when it ends.");
                return Stamp(result, progress);
            }
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeklaMcp", "macros", "modeling");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, NumberingMacroName);
            File.WriteAllText(file, NumberingMacroBody);
            var baseUri = new Uri(Path.Combine(macroDirs[0], "modeling") + Path.DirectorySeparatorChar);
            var relUri = baseUri.MakeRelativeUri(new Uri(file));
            var relative = relUri.IsAbsoluteUri ? file : Uri.UnescapeDataString(relUri.ToString()).Replace('/', '\\');

            progress.BeginWrite();
            if (!TSMO.Operation.RunMacro(relative)) { result.Errors.Add("Operation.RunMacro returned false (" + relative + ")."); return Stamp(result, progress); }
            var deadline = DateTime.UtcNow.AddSeconds(180);
            Thread.Sleep(500);
            while (TSMO.Operation.IsMacroRunning() && DateTime.UtcNow < deadline) Thread.Sleep(300);
            if (TSMO.Operation.IsMacroRunning())
            {
                result.Message += " Still running after 180 s; check tekla_get_numbering_status later.";
                progress.Complete();
                return Stamp(result, progress);
            }
            bool? after = null;
            try { after = TSMO.Operation.IsNumberingUpToDateAll(); } catch { }
            result.ModifiedCount = 1;
            result.Message = "Numbering up to date before: " + (before?.ToString() ?? "unknown") + ", after: " + (after?.ToString() ?? "unknown") + ". Macro: " + file;
            if (after != true)
                result.Message += " WARNING: numbering is still not up to date after the command. Tekla may have shown a dialog (numbering warnings) or the command differs in this version; run Numbering manually and report it.";
            progress.Complete();
        }
        catch (Exception ex) { progress.Fail(ex); result.Errors.Add(ErrorText.Flatten(ex)); }
        return Stamp(result, progress);
    }

    // -- Filters ------------------------------------------------------------------------------

    private static string AttributesFolder(TSM.Model model) => Path.Combine(model.GetInfo().ModelPath ?? "", "attributes");

    public FilterOperationResult ListFilters()
    {
        var model = GetConnectedModel();
        var result = new FilterOperationResult { Backend = BackendName, Operation = "list_filters", Outcome = "read" };
        var folder = AttributesFolder(model);
        if (!Directory.Exists(folder)) { result.Message = "No attributes folder: " + folder; return result; }
        foreach (var file in Directory.GetFiles(folder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var ext = Path.GetExtension(file);
            var kind = ext.Equals(".SObjGrp", StringComparison.OrdinalIgnoreCase) ? "selection"
                : ext.Equals(".VObjGrp", StringComparison.OrdinalIgnoreCase) ? "view" : null;
            if (kind != null)
                result.Filters.Add(new FilterInfo { Name = Path.GetFileNameWithoutExtension(file), Kind = kind, Path = file });
        }
        result.Message = result.Filters.Count + " filter(s) in the model's attributes folder (environment/firm filters are not listed).";
        return result;
    }

    public FilterOperationResult CreateFilter(FilterSpec spec, bool apply)
    {
        var model = GetConnectedModel();
        var kind = string.Equals(spec.Kind, "view", StringComparison.OrdinalIgnoreCase) ? "view" : "selection";
        var result = new FilterOperationResult { Backend = BackendName, Operation = "create_filter", Applied = apply };
        var name = (spec.Name ?? "").Trim();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Errors.Add("Invalid filter name '" + spec.Name + "'.");
            return result;
        }
        var folder = AttributesFolder(model);
        var path = Path.Combine(folder, name + (kind == "view" ? ".VObjGrp" : ".SObjGrp"));
        result.Path = path;
        if (File.Exists(path) && !spec.Overwrite)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Errors.Add("Filter file exists: " + path + ". Pass overwrite=true to replace it.");
            return result;
        }
        TSF.BinaryFilterExpressionCollection collection;
        try { collection = BuildFilter(spec); }
        catch (ArgumentException ex)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Errors.Add(ex.Message);
            return result;
        }
        if (!apply) { result.Outcome = WriteOutcome.Planned; result.Message = "Preview: would write " + path + "."; return result; }
        try
        {
            Directory.CreateDirectory(folder);
            var filter = new TSF.Filter(collection);
            filter.CreateFile(kind == "view" ? TSF.FilterExpressionFileType.OBJECT_GROUP_VIEW : TSF.FilterExpressionFileType.OBJECT_GROUP_SELECTION,
                Path.Combine(folder, name));
            result.Outcome = File.Exists(path) ? WriteOutcome.Committed : WriteOutcome.Unknown;
            if (result.Outcome == WriteOutcome.Unknown) result.Message = "Filter.CreateFile returned, but " + path + " is not there.";
        }
        catch (Exception ex)
        {
            result.Outcome = File.Exists(path) ? WriteOutcome.Unknown : WriteOutcome.NotWritten;
            result.Errors.Add(ErrorText.Flatten(ex));
        }
        return result;
    }

    private static TSF.BinaryFilterExpressionCollection BuildFilter(FilterSpec spec)
    {
        if (spec.Rules.Count == 0) throw new ArgumentException("A filter needs at least one rule.");
        var join = string.Equals(spec.Combine, "or", StringComparison.OrdinalIgnoreCase)
            ? TSF.BinaryFilterOperatorType.BOOLEAN_OR : TSF.BinaryFilterOperatorType.BOOLEAN_AND;
        var collection = new TSF.BinaryFilterExpressionCollection();
        for (var i = 0; i < spec.Rules.Count; i++)
        {
            var expression = BuildRule(spec.Rules[i]);
            collection.Add(i < spec.Rules.Count - 1
                ? new TSF.BinaryFilterExpressionItem(expression, join)
                : new TSF.BinaryFilterExpressionItem(expression));
        }
        return collection;
    }

    private static TSF.BinaryFilterExpression BuildRule(FilterRule rule)
    {
        var property = (rule.Property ?? "").Trim();
        var key = property.ToLowerInvariant();
        TSF.DataFilterExpression data;
        if (key.StartsWith("uda:", StringComparison.Ordinal)) data = new TSFC.PartFilterExpressions.CustomString(property.Substring(4).Trim());
        else
            switch (key)
            {
                case "part.profile": case "profile": data = new TSFC.PartFilterExpressions.Profile(); break;
                case "part.material": case "material": data = new TSFC.PartFilterExpressions.Material(); break;
                case "part.name": case "name": data = new TSFC.PartFilterExpressions.Name(); break;
                case "part.class": case "class": data = new TSFC.PartFilterExpressions.Class(); break;
                case "part.finish": case "finish": data = new TSFC.PartFilterExpressions.Finish(); break;
                case "part.prefix": data = new TSFC.PartFilterExpressions.Prefix(); break;
                case "part.phase": case "phase": data = new TSFC.PartFilterExpressions.Phase(); break;
                case "part.position": data = new TSFC.PartFilterExpressions.PositionNumber(); break;
                case "assembly.name": data = new TSFC.AssemblyFilterExpressions.Name(); break;
                case "assembly.prefix": data = new TSFC.AssemblyFilterExpressions.Prefix(); break;
                case "assembly.position": data = new TSFC.AssemblyFilterExpressions.PositionNumber(); break;
                case "assembly.phase": data = new TSFC.AssemblyFilterExpressions.Phase(); break;
                default:
                    throw new ArgumentException("Unsupported filter property '" + property + "'. Use part.profile, part.material, " +
                                                "part.name, part.class, part.finish, part.prefix, part.phase, part.position, " +
                                                "assembly.name, assembly.prefix, assembly.position, assembly.phase or uda:NAME.");
            }
        var op = (rule.Operator ?? "equals").Trim().ToLowerInvariant();
        var value = rule.Value ?? "";
        if (data is TSF.StringFilterExpression text)
        {
            TSF.StringOperatorType sop;
            switch (op)
            {
                case "equals": sop = TSF.StringOperatorType.IS_EQUAL; break;
                case "not_equals": sop = TSF.StringOperatorType.IS_NOT_EQUAL; break;
                case "contains": sop = TSF.StringOperatorType.CONTAINS; break;
                case "not_contains": sop = TSF.StringOperatorType.NOT_CONTAINS; break;
                case "starts_with": sop = TSF.StringOperatorType.STARTS_WITH; break;
                case "ends_with": sop = TSF.StringOperatorType.ENDS_WITH; break;
                default: throw new ArgumentException("Operator '" + rule.Operator + "' does not apply to text property '" + property + "'.");
            }
            return new TSF.BinaryFilterExpression(text, sop, new TSF.StringConstantFilterExpression(value));
        }
        if (data is TSF.NumericFilterExpression number)
        {
            if (!double.TryParse(value.Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                throw new ArgumentException("Property '" + property + "' is numeric; '" + value + "' is not a number.");
            TSF.NumericOperatorType nop;
            switch (op)
            {
                case "equals": nop = TSF.NumericOperatorType.IS_EQUAL; break;
                case "not_equals": nop = TSF.NumericOperatorType.IS_NOT_EQUAL; break;
                case "greater": nop = TSF.NumericOperatorType.GREATER_THAN; break;
                case "less": nop = TSF.NumericOperatorType.SMALLER_THAN; break;
                default: throw new ArgumentException("Operator '" + rule.Operator + "' does not apply to numeric property '" + property + "'.");
            }
            return new TSF.BinaryFilterExpression(number, nop, new TSF.NumericConstantFilterExpression(v));
        }
        throw new ArgumentException("Property '" + property + "' has an unsupported value type.");
    }

    public FilterOperationResult UseFilter(string filterName, string action, string? viewName)
    {
        var model = GetConnectedModel();
        var act = (action ?? "").Trim().ToLowerInvariant();
        var result = new FilterOperationResult { Backend = BackendName, Operation = "filter_" + act, Applied = true };
        var name = (filterName ?? "").Trim();
        if (act == "count" || act == "select")
        {
            var en = model.GetModelObjectSelector().GetObjectsByFilterName(name);
            var list = new List<TSM.ModelObject>();
            while (en.MoveNext()) if (en.Current != null) list.Add(en.Current);
            result.MatchedObjects = list.Count;
            if (act == "select") SelectInUi(list);
            result.Outcome = act == "count" ? "read" : WriteOutcome.Committed;
            if (list.Count == 0)
                result.Message = "0 objects: the filter matches nothing, or no selection filter named '" + name + "' exists " +
                                 "(tekla_list_filters; names are case-sensitive).";
            return result;
        }
        if (act == "apply_view")
        {
            var views = TSMUI.ViewHandler.GetVisibleViews();
            var changed = 0;
            while (views.MoveNext())
            {
                var view = views.Current;
                if (view == null) continue;
                if (!string.IsNullOrWhiteSpace(viewName) && !string.Equals(view.Name, viewName!.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                view.ViewFilter = name;
                if (view.Modify()) changed++;
                else result.Errors.Add("View '" + view.Name + "' refused the filter.");
            }
            result.MatchedObjects = changed;
            result.Outcome = changed > 0 ? WriteOutcome.Committed : WriteOutcome.NotWritten;
            result.Message = changed + " view(s) now use view filter '" + name + "'.";
            return result;
        }
        result.Outcome = WriteOutcome.NotWritten;
        result.Errors.Add("Unknown action '" + action + "' (count, select, apply_view).");
        return result;
    }

    // -- Object signatures (comparison) -----------------------------------------------------------

    private static readonly string[] SignatureStrings = { "NAME", "PROFILE", "MATERIAL", "FINISH", "CLASS", "PART_PREFIX", "ASSEMBLY_PREFIX", "PROFILE_TYPE" };
    private static readonly string[] SignatureDoubles = { "LENGTH", "WIDTH", "HEIGHT", "WEIGHT", "AREA", "VOLUME" };

    public IReadOnlyList<ObjectSignature> GetObjectSignatures(IReadOnlyList<string> guids)
    {
        var model = GetConnectedModel();
        var result = new List<ObjectSignature>();
        InGlobalWorkPlane(model, () =>
        {
            foreach (var raw in guids)
            {
                var signature = new ObjectSignature { Guid = (raw ?? "").Trim() };
                result.Add(signature);
                var errors = new List<string>();
                var mo = SelectByGuids(model, new[] { signature.Guid }, errors).FirstOrDefault();
                if (mo == null) { signature.Message = string.Join(" ", errors); continue; }
                signature.Found = true;
                signature.Type = mo.GetType().Name;
                foreach (var name in SignatureStrings)
                {
                    var text = "";
                    if (mo.GetReportProperty(name, ref text)) signature.Properties[name] = text ?? "";
                }
                foreach (var name in SignatureDoubles)
                {
                    var number = 0.0;
                    if (mo.GetReportProperty(name, ref number))
                        signature.Properties[name] = Math.Round(number, name == "WEIGHT" ? 2 : 1).ToString(CultureInfo.InvariantCulture);
                }
                if (mo is TSM.Part part)
                {
                    signature.Properties["POSITION"] = part.Position.Plane + "/" + part.Position.Rotation + "/" + part.Position.Depth;
                    try
                    {
                        var en = part.GetBooleans();
                        while (en.MoveNext())
                        {
                            if (en.Current is TSM.BooleanPart b)
                                signature.Details.Add("cut: " + (b.OperativePart?.Profile?.ProfileString ?? "?") + " (" + b.Type + ")");
                            else if (en.Current is TSM.Fitting) signature.Details.Add("fitting");
                            else if (en.Current is TSM.CutPlane) signature.Details.Add("cut plane");
                            else if (en.Current != null) signature.Details.Add("boolean: " + en.Current.GetType().Name);
                        }
                    }
                    catch (Exception ex) { signature.Details.Add("(booleans unreadable: " + ex.Message + ")"); }
                    try
                    {
                        var en = part.GetWelds();
                        while (en.MoveNext())
                            if (en.Current is TSM.BaseWeld w)
                                signature.Details.Add("weld: " + w.TypeAbove + " " + w.SizeAbove.ToString("0.#", CultureInfo.InvariantCulture) +
                                                      (w.TypeBelow != TSM.BaseWeld.WeldTypeEnum.WELD_TYPE_NONE ? " / " + w.TypeBelow + " " + w.SizeBelow.ToString("0.#", CultureInfo.InvariantCulture) : ""));
                    }
                    catch (Exception ex) { signature.Details.Add("(welds unreadable: " + ex.Message + ")"); }
                    try
                    {
                        var en = part.GetBolts();
                        while (en.MoveNext())
                            if (en.Current is TSM.BoltGroup g)
                                signature.Details.Add("bolts: " + g.BoltStandard + " M" + g.BoltSize.ToString("0.#", CultureInfo.InvariantCulture) +
                                                      " x" + (g.BoltPositions?.Count ?? 0));
                    }
                    catch (Exception ex) { signature.Details.Add("(bolts unreadable: " + ex.Message + ")"); }
                    try
                    {
                        var en = part.GetReinforcements();
                        while (en.MoveNext())
                            if (en.Current is TSM.Reinforcement r)
                                signature.Details.Add("rebar: " + r.Grade + " " + r.GetType().Name);
                    }
                    catch (Exception ex) { signature.Details.Add("(reinforcement unreadable: " + ex.Message + ")"); }
                }
                var udas = new Hashtable();
                try
                {
                    if (mo.GetAllUserProperties(ref udas))
                        foreach (DictionaryEntry kv in udas)
                            signature.Udas[kv.Key?.ToString() ?? ""] = Convert.ToString(kv.Value, CultureInfo.InvariantCulture) ?? "";
                }
                catch (Exception ex) { signature.Message = "UDAs unreadable: " + ex.Message; }
            }
            return 0;
        });
        return result;
    }

    // -- Drawing content checks ------------------------------------------------------------------

    public DrawingContentCheckResult CheckDrawingContent(int? viewId, int maxIssues)
    {
        var handler = GetDrawingHandler();
        var result = new DrawingContentCheckResult { Backend = BackendName };
        var drawing = TryGetActiveDrawing(handler);
        if (drawing == null) { result.Message = "No drawing is open. Open one with tekla_open_drawing."; return result; }
        result.Drawing = drawing.Mark + " " + drawing.Name;
        maxIssues = Math.Max(1, Math.Min(maxIssues, 1000));

        foreach (var view in EnumerateViews(drawing))
        {
            int id;
            try { id = GetOwnViewIdentifier(view).ID; } catch { id = 0; }
            if (viewId.HasValue && id != viewId.Value) continue;
            result.ViewsChecked++;
            var viewName = SafeViewName(view);

            var parts = new List<TSD.Part>();
            var marked = new HashSet<int>();
            var boxes = new List<(int Id, string Kind, double MinX, double MinY, double MaxX, double MaxY)>();
            var objects = view.GetAllObjects();
            while (objects.MoveNext())
            {
                var item = objects.Current;
                if (item is TSD.Part part) { parts.Add(part); continue; }
                if (item is TSD.Mark mark)
                {
                    try
                    {
                        var related = mark.GetRelatedObjects();
                        while (related.MoveNext())
                            if (related.Current is TSD.ModelObject rel) marked.Add(rel.ModelIdentifier.ID);
                        var box = mark.GetAxisAlignedBoundingBox();
                        boxes.Add((TSDI.DatabaseObjectExtensions.GetIdentifier(mark).ID, "mark", box.MinPoint.X, box.MinPoint.Y, box.MaxPoint.X, box.MaxPoint.Y));
                    }
                    catch { /* a mark that cannot be read is skipped */ }
                    continue;
                }
                if (item is TSD.Text text)
                {
                    try
                    {
                        var box = text.GetAxisAlignedBoundingBox();
                        boxes.Add((TSDI.DatabaseObjectExtensions.GetIdentifier(text).ID, "text", box.MinPoint.X, box.MinPoint.Y, box.MaxPoint.X, box.MaxPoint.Y));
                    }
                    catch { /* skip */ }
                }
            }

            result.PartsChecked += parts.Count;
            result.AnnotationsChecked += boxes.Count;
            if (parts.Count > 0 && marked.Count == 0)
            {
                // A view with parts and not one part mark has marks switched off on purpose
                // (3D, schematic, GA overview): one finding for the view, not one per part.
                AddIssue(result, maxIssues, new DrawingContentIssue
                {
                    Kind = "view_without_part_marks", ViewId = id, ViewName = viewName,
                    Detail = parts.Count + " part(s) shown and no part marks in this view — marks are probably " +
                             "switched off for it (3D/schematic view). Check it with viewId if it should have marks.",
                });
            }
            else foreach (var part in parts)
            {
                var modelId = part.ModelIdentifier.ID;
                if (marked.Contains(modelId)) continue;
                var mo = GetConnectedModel().SelectModelObject(part.ModelIdentifier);
                AddIssue(result, maxIssues, new DrawingContentIssue
                {
                    Kind = "unmarked_part", ViewId = id, ViewName = viewName, ModelGuid = GuidOf(mo),
                    Detail = (mo as TSM.Part)?.Name + " " + (mo as TSM.Part)?.Profile?.ProfileString,
                    DrawingObjectIds = { TSDI.DatabaseObjectExtensions.GetIdentifier(part).ID },
                });
            }

            var capped = boxes.Take(600).ToList();
            for (var i = 0; i < capped.Count; i++)
            for (var j = i + 1; j < capped.Count; j++)
            {
                var a = capped[i];
                var b = capped[j];
                var w = Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX);
                var h = Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY);
                if (w <= 0.5 || h <= 0.5) continue; // touching is fine
                AddIssue(result, maxIssues, new DrawingContentIssue
                {
                    Kind = "overlapping_annotations", ViewId = id, ViewName = viewName,
                    Detail = a.Kind + " " + a.Id + " overlaps " + b.Kind + " " + b.Id + " by " +
                             w.ToString("0.#", CultureInfo.InvariantCulture) + " x " + h.ToString("0.#", CultureInfo.InvariantCulture) + " (view units)",
                    DrawingObjectIds = { a.Id, b.Id },
                });
            }
        }
        result.Message = result.Issues.Count == 0 && !result.Truncated
            ? "No unmarked parts and no overlapping marks/texts in " + result.ViewsChecked + " view(s)."
            : string.Join(", ", result.CountsByKind.Select(kv => kv.Value + " " + kv.Key)) + (result.Truncated ? " (list capped)" : "") + ".";
        return result;
    }

    private static string? SafeViewName(TSD.View view)
    {
        try { return view.Name; } catch { return null; }
    }

    private static void AddIssue(DrawingContentCheckResult result, int max, DrawingContentIssue issue)
    {
        result.CountsByKind[issue.Kind] = result.CountsByKind.TryGetValue(issue.Kind, out var n) ? n + 1 : 1;
        if (result.Issues.Count < max) result.Issues.Add(issue); else result.Truncated = true;
    }
}
