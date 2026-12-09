using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Mock;

/// <summary>
/// Mock half of the model-operations area: clash check, IFC/NC/report exports, catalog validation,
/// detailing writes, phases, temporary visualization, macros, filters, object signatures and
/// drawing content checks. Believable, deterministic answers; writes change the in-memory model.
/// </summary>
public sealed partial class MockTeklaModelService
{
    private readonly List<PhaseInfo> _phases = new List<PhaseInfo>
    {
        new PhaseInfo { Number = 1, Name = "Phase 1", Comment = "", IsCurrent = true },
    };
    private readonly Dictionary<string, int> _phaseByGuid = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _detailsByGuid = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FilterSpec> _filters = new Dictionary<string, FilterSpec>(StringComparer.OrdinalIgnoreCase);

    // -- Clash check --------------------------------------------------------------------

    public ClashCheckResult RunClashCheck(ClashCheckRequest request)
    {
        var scope = ScopeObjects(request.Guids, request.UseSelection).Where(o => o.MinX.HasValue && o.MaxX.HasValue).ToList();
        var result = new ClashCheckResult { Backend = BackendName, Started = true, Completed = true, CheckedObjects = scope.Count };
        for (var i = 0; i < scope.Count; i++)
        for (var j = i + 1; j < scope.Count; j++)
        {
            var a = Box(scope[i]);
            var b = Box(scope[j]);
            var gap = SnapshotAnalysis.BoxGap(a, b);
            string? type = gap <= 0 ? "clash" : gap <= request.MinDistance ? "min_distance" : null;
            if (type == null) continue;
            result.ClashCount++;
            result.ByType[type] = result.ByType.TryGetValue(type, out var n) ? n + 1 : 1;
            if (result.Clashes.Count >= request.MaxClashes) { result.Truncated = true; continue; }
            result.Clashes.Add(new ClashInfo
            {
                Guid1 = scope[i].Guid, Id1 = scope[i].Id, Type1 = scope[i].Type, Name1 = scope[i].Name, Profile1 = scope[i].Profile,
                Guid2 = scope[j].Guid, Id2 = scope[j].Id, Type2 = scope[j].Type, Name2 = scope[j].Name, Profile2 = scope[j].Profile,
                Type = type,
                Overlap = Math.Round(Math.Max(0, -gap), 1),
            });
        }
        result.ReportedCount = result.ClashCount;
        result.Message = "Mock clash check by bounding boxes (live Tekla checks solids).";
        return result;
    }

    private static double[] Box(ModelObjectInfo o) => new[]
    {
        o.MinX ?? 0, o.MinY ?? 0, o.MinZ ?? 0, o.MaxX ?? 0, o.MaxY ?? 0, o.MaxZ ?? 0,
    };

    private List<ModelObjectInfo> ScopeObjects(IReadOnlyList<string> guids, bool useSelection)
    {
        if (guids != null && guids.Count > 0)
            return _objects.Where(o => guids.Contains(o.Guid, StringComparer.OrdinalIgnoreCase)).ToList();
        return useSelection ? _selectedObjects.ToList() : _objects.ToList();
    }

    // -- Exports ------------------------------------------------------------------------

    public ModelExportResult ExportModelData(ModelExportRequest request)
    {
        var kind = (request.Kind ?? "").Trim().ToLowerInvariant();
        var result = new ModelExportResult { Operation = "export_" + kind, Applied = request.Apply, Backend = BackendName };
        var policy = ResolveFilePolicy();
        string full, error;
        var ok = kind == "nc"
            ? policy.TryResolveExportDirectory(request.Path, out full, out error)
            : policy.TryResolveExportFile(request.Path,
                kind == "ifc" ? new[] { ".ifc", ".ifczip" } : FilePathPolicy.ExportExtensions, out full, out error);
        if (!ok)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Errors.Add(error);
            return result;
        }
        result.Path = full;
        var scope = ScopeObjects(request.Guids, request.UseSelection);
        result.ObjectCount = request.Guids.Count > 0 || request.UseSelection ? scope.Count : (int?)null;
        if (!request.Apply)
        {
            result.Outcome = WriteOutcome.Planned;
            result.Message = "Preview: would export " + (result.ObjectCount?.ToString(CultureInfo.InvariantCulture) ?? "all") +
                             " object(s) to " + full + ".";
            return result;
        }

        var target = kind == "nc" ? Path.Combine(full, "mock.nc1") : full;
        File.WriteAllText(target, "MOCK " + kind.ToUpperInvariant() + " EXPORT\n" +
                                  string.Join("\n", scope.Select(o => o.Guid + ";" + o.Profile)) + "\n");
        result.Files.Add(new OutputFileInfo { Path = target, Bytes = new FileInfo(target).Length });
        result.Outcome = WriteOutcome.Committed;
        result.Message = "Mock export (placeholder file, not real " + kind.ToUpperInvariant() + ").";
        return result;
    }

    // -- Catalog validation -------------------------------------------------------------

    public CatalogCheckResult ValidateCatalogNames(IReadOnlyList<string> profiles, IReadOnlyList<string> materials)
    {
        var result = CatalogValidation.Check(
            profiles, materials,
            MockCatalog("profiles").Select(i => i.Name).ToList(),
            MockCatalog("parametric_profiles").Select(i => i.Name).ToList(),
            MockCatalog("materials").Select(i => i.Name).ToList());
        result.Backend = BackendName;
        return result;
    }

    // -- Detailing writes ---------------------------------------------------------------

    public WriteResult CreateBoltGroups(IReadOnlyList<BoltGroupSpec> specs, bool apply) =>
        AddDetails("create_bolts", specs, s => s.PartToBoltGuid, s => new[] { s.PartToBeBoltedGuid },
            s => "bolt " + s.BoltStandard + " M" + s.BoltSize.ToString(CultureInfo.InvariantCulture) +
                 " x" + Math.Max(1, s.DistancesX.Count + 1) * Math.Max(1, s.DistancesY.Count + 1), apply);

    public WriteResult CreateWelds(IReadOnlyList<WeldSpec> specs, bool apply) =>
        AddDetails("create_welds", specs, s => s.MainPartGuid, s => new[] { s.SecondaryPartGuid },
            s => "weld " + s.TypeAbove + " " + s.SizeAbove.ToString(CultureInfo.InvariantCulture), apply);

    public WriteResult CreateCuts(IReadOnlyList<CutSpec> specs, bool apply) =>
        AddDetails("create_cuts", specs, s => s.TargetGuid,
            s => string.IsNullOrWhiteSpace(s.CutterGuid) ? Array.Empty<string>() : new[] { s.CutterGuid! },
            s => s.Kind == "part_cut" ? "cut by part" : "fitting", apply);

    private WriteResult AddDetails<T>(
        string operation, IReadOnlyList<T> specs, Func<T, string> main, Func<T, IEnumerable<string>> others,
        Func<T, string> line, bool apply)
    {
        var result = new WriteResult { Operation = operation, Applied = apply, Backend = BackendName };
        if (specs == null || specs.Count == 0) { result.Message = "No specs provided."; return result; }
        foreach (var spec in specs)
        {
            var mainObj = GetObjectByGuid(main(spec));
            if (mainObj == null) { result.Errors.Add("Not found: " + main(spec)); continue; }
            var missing = others(spec).Where(g => !string.IsNullOrWhiteSpace(g) && GetObjectByGuid(g) == null).ToList();
            if (missing.Count > 0) { result.Errors.Add("Not found: " + string.Join(", ", missing)); continue; }
            result.PlannedCount++;
            if (result.Preview.Count < 20) result.Preview.Add(mainObj);
            if (!apply) continue;
            if (!_detailsByGuid.TryGetValue(mainObj.Guid, out var list)) _detailsByGuid[mainObj.Guid] = list = new List<string>();
            list.Add(line(spec));
            var guid = Guid.NewGuid().ToString();
            result.CreatedCount++;
            result.CreatedGuids.Add(guid);
            result.CreatedIds.Add(_nextId++);
        }
        return result;
    }

    public WriteResult TransformObjects(TransformSpec spec, bool apply)
    {
        var result = new WriteResult { Operation = spec.Copy ? "copy" : "move", Applied = apply, Backend = BackendName };
        var copies = spec.Copy ? Math.Max(1, spec.Copies) : 1;
        foreach (var guid in spec.Guids)
        {
            var obj = GetObjectByGuid(guid);
            if (obj == null) { result.Errors.Add("Not found: " + guid); continue; }
            result.PlannedCount++;
            if (result.Preview.Count < 20) result.Preview.Add(obj);
            if (!apply) continue;
            if (!spec.Copy) { Shift(obj, spec.Dx, spec.Dy, spec.Dz); result.ModifiedCount++; continue; }
            for (var k = 1; k <= copies; k++)
            {
                var copy = Clone(obj, Guid.NewGuid().ToString(), _nextId++);
                Shift(copy, spec.Dx * k, spec.Dy * k, spec.Dz * k);
                _objects.Add(copy);
                result.CreatedCount++;
                result.CreatedGuids.Add(copy.Guid);
            }
        }
        return result;
    }

    public WriteResult RefreshComponents(IReadOnlyList<string> guids, bool useSelection, int limit, bool apply, bool renumber = false)
    {
        var result = new WriteResult { Operation = "refresh_components", Applied = apply, Backend = BackendName };
        foreach (var guid in guids)
        {
            var obj = GetObjectByGuid(guid);
            if (obj == null) { result.Errors.Add("Not found: " + guid); continue; }
            result.PlannedCount++;
            if (result.Preview.Count < 20) result.Preview.Add(obj);
        }
        result.Outcome = apply ? WriteOutcome.Committed : WriteOutcome.Planned;
        result.Message = "Mock backend: the synthetic model has no components to refresh.";
        return result;
    }

    private static void Shift(ModelObjectInfo o, double dx, double dy, double dz)
    {
        o.StartX += dx; o.StartY += dy; o.StartZ += dz;
        o.EndX += dx; o.EndY += dy; o.EndZ += dz;
        o.CenterX += dx; o.CenterY += dy; o.CenterZ += dz;
        o.MinX += dx; o.MinY += dy; o.MinZ += dz;
        o.MaxX += dx; o.MaxY += dy; o.MaxZ += dz;
    }

    private static ModelObjectInfo Clone(ModelObjectInfo o, string guid, int id) => new ModelObjectInfo
    {
        Guid = guid, Id = id, Type = o.Type, Name = o.Name, Class = o.Class, Profile = o.Profile, Material = o.Material,
        LengthMm = o.LengthMm, WeightKg = o.WeightKg, Finish = o.Finish, AssemblyPos = o.AssemblyPos,
        CenterX = o.CenterX, CenterY = o.CenterY, CenterZ = o.CenterZ,
        StartX = o.StartX, StartY = o.StartY, StartZ = o.StartZ, EndX = o.EndX, EndY = o.EndY, EndZ = o.EndZ,
        MinX = o.MinX, MinY = o.MinY, MinZ = o.MinZ, MaxX = o.MaxX, MaxY = o.MaxY, MaxZ = o.MaxZ,
        Position = o.Position,
    };

    public WriteResult JoinParts(IReadOnlyList<JoinPartsSpec> specs, bool apply)
    {
        var result = new WriteResult { Operation = "join_parts", Applied = apply, Backend = BackendName };
        foreach (var spec in specs ?? Array.Empty<JoinPartsSpec>())
        {
            var a = GetObjectByGuid(spec.FirstGuid);
            var b = GetObjectByGuid(spec.SecondGuid);
            if (a == null || b == null) { result.Errors.Add("Not found: " + (a == null ? spec.FirstGuid : spec.SecondGuid)); continue; }
            var kind = (spec.Kind ?? "").ToLowerInvariant();
            if (kind == "combine" && (a.Type != "Beam" || b.Type != "Beam")) { result.Errors.Add("combine needs two beams."); continue; }
            if (kind == "bent_plate" && (a.Type != "ContourPlate" || b.Type != "ContourPlate")) { result.Errors.Add("bent_plate needs two contour plates."); continue; }
            if (kind != "combine" && kind != "bent_plate") { result.Errors.Add("Unknown kind '" + spec.Kind + "'."); continue; }
            result.PlannedCount++;
            if (result.Preview.Count < 20) { result.Preview.Add(a); result.Preview.Add(b); }
            if (!apply) continue;
            _objects.Remove(b);
            result.DeletedCount++;
            result.ModifiedCount++;
            if (kind == "bent_plate") a.Type = "BentPlate";
        }
        return result;
    }

    // -- Phases ---------------------------------------------------------------------------

    public PhaseListResult GetPhases() => new PhaseListResult
    {
        Backend = BackendName,
        Phases = _phases.Select(p => new PhaseInfo { Number = p.Number, Name = p.Name, Comment = p.Comment, IsCurrent = p.IsCurrent }).ToList(),
    };

    public WriteResult CreatePhase(int number, string name, string? comment, bool apply)
    {
        var result = new WriteResult { Operation = "create_phase", Applied = apply, Backend = BackendName, PlannedCount = 1 };
        if (_phases.Any(p => p.Number == number)) { result.Errors.Add("Phase " + number + " already exists."); result.PlannedCount = 0; return result; }
        if (!apply) return result;
        _phases.Add(new PhaseInfo { Number = number, Name = name ?? "", Comment = comment ?? "" });
        result.CreatedCount = 1;
        result.CreatedIds.Add(number);
        return result;
    }

    public WriteResult SetObjectsPhase(IReadOnlyList<string> guids, int phaseNumber, bool apply)
    {
        var result = new WriteResult { Operation = "set_phase", Applied = apply, Backend = BackendName };
        if (_phases.All(p => p.Number != phaseNumber)) { result.Message = "Phase " + phaseNumber + " does not exist."; return result; }
        foreach (var guid in guids)
        {
            var obj = GetObjectByGuid(guid);
            if (obj == null) { result.Errors.Add("Not found: " + guid); continue; }
            result.PlannedCount++;
            if (result.Preview.Count < 20) result.Preview.Add(obj);
            if (!apply) continue;
            _phaseByGuid[obj.Guid] = phaseNumber;
            result.ModifiedCount++;
        }
        return result;
    }

    public WriteResult AttachToAssembly(string mainGuid, IReadOnlyList<string> guids, bool asSubAssemblies, bool apply)
    {
        var result = new WriteResult { Operation = asSubAssemblies ? "attach_subassemblies" : "attach_parts", Applied = apply, Backend = BackendName };
        var main = GetObjectByGuid(mainGuid);
        if (main == null) { result.Message = "Main object not found: " + mainGuid; return result; }
        foreach (var guid in guids)
        {
            var obj = GetObjectByGuid(guid);
            if (obj == null) { result.Errors.Add("Not found: " + guid); continue; }
            result.PlannedCount++;
            if (result.Preview.Count < 20) result.Preview.Add(obj);
            if (!apply) continue;
            obj.AssemblyPos = main.AssemblyPos;
            result.ModifiedCount++;
        }
        return result;
    }

    // -- Visualization, macros ----------------------------------------------------------

    public VisualizationResult Visualize(VisualizationRequest request)
    {
        var action = (request.Action ?? "").Trim().ToLowerInvariant();
        var scope = ScopeObjects(request.Guids, request.UseSelection);
        return new VisualizationResult
        {
            Backend = BackendName,
            Action = action,
            AffectedObjects = action == "draw" ? request.Graphics.Count : action == "clear" ? 0 : scope.Count,
            Succeeded = true,
            Message = "Mock: nothing is shown (no Tekla UI).",
        };
    }

    public MacroListResult ListMacros() => new MacroListResult
    {
        Backend = BackendName,
        Directories = { @"C:\TeklaStructuresModels\MockModel\macros" },
        Macros =
        {
            new MacroInfo { Name = "Mock_Renumber.cs", Kind = "modeling", Path = @"C:\TeklaStructuresModels\MockModel\macros\modeling\Mock_Renumber.cs" },
            new MacroInfo { Name = "Mock_PrintAll.cs", Kind = "drawings", Path = @"C:\TeklaStructuresModels\MockModel\macros\drawings\Mock_PrintAll.cs" },
        },
    };

    public WriteResult RunMacro(string name, bool apply)
    {
        var result = new WriteResult { Operation = "run_macro", Applied = apply, Backend = BackendName };
        if (ListMacros().Macros.All(m => !string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            result.Message = "Macro '" + name + "' not found in the macro directories.";
            return result;
        }
        result.PlannedCount = 1;
        if (apply) { result.ModifiedCount = 1; result.Message = "Mock: macro not executed."; }
        return result;
    }

    public WriteResult RunNumbering(bool apply)
    {
        var result = new WriteResult { Operation = "run_numbering", Applied = apply, Backend = BackendName, PlannedCount = 1 };
        result.Message = apply ? "Mock: numbering not executed." : "Mock: would run numbering of modified objects.";
        if (apply) result.ModifiedCount = 1;
        return result;
    }

    // -- Filters --------------------------------------------------------------------------

    public FilterOperationResult ListFilters() => new FilterOperationResult
    {
        Backend = BackendName,
        Operation = "list_filters",
        Outcome = "read",
        Filters = _filters.Values.Select(f => new FilterInfo
        {
            Name = f.Name,
            Kind = f.Kind,
            Path = @"C:\TeklaStructuresModels\MockModel\attributes\" + f.Name + (f.Kind == "view" ? ".VObjGrp" : ".SObjGrp"),
        }).ToList(),
    };

    public FilterOperationResult CreateFilter(FilterSpec spec, bool apply)
    {
        var result = new FilterOperationResult { Backend = BackendName, Operation = "create_filter", Applied = apply };
        if (_filters.ContainsKey(spec.Name) && !spec.Overwrite)
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Errors.Add("Filter '" + spec.Name + "' exists; pass overwrite=true to replace it.");
            return result;
        }
        result.Path = @"C:\TeklaStructuresModels\MockModel\attributes\" + spec.Name + (spec.Kind == "view" ? ".VObjGrp" : ".SObjGrp");
        result.MatchedObjects = _objects.Count(o => MatchesFilter(o, spec));
        if (!apply) { result.Outcome = WriteOutcome.Planned; return result; }
        _filters[spec.Name] = spec;
        result.Outcome = WriteOutcome.Committed;
        return result;
    }

    public FilterOperationResult UseFilter(string filterName, string action, string? viewName)
    {
        var result = new FilterOperationResult { Backend = BackendName, Operation = "filter_" + action, Applied = true };
        if (!_filters.TryGetValue(filterName, out var spec))
        {
            result.Outcome = WriteOutcome.NotWritten;
            result.Errors.Add("Filter '" + filterName + "' not found.");
            return result;
        }
        var matched = _objects.Where(o => MatchesFilter(o, spec)).ToList();
        result.MatchedObjects = matched.Count;
        if (action == "select") _selectedObjects = matched;
        result.Outcome = action == "count" ? "read" : WriteOutcome.Committed;
        return result;
    }

    private static bool MatchesFilter(ModelObjectInfo o, FilterSpec spec)
    {
        var checks = spec.Rules.Select(r =>
        {
            var property = (r.Property ?? "").ToLowerInvariant();
            var actual = property.EndsWith("profile") ? o.Profile
                : property.EndsWith("material") ? o.Material
                : property.EndsWith("name") ? o.Name
                : property.EndsWith("class") ? o.Class
                : property.EndsWith("type") ? o.Type
                : "";
            var value = r.Value ?? "";
            switch ((r.Operator ?? "equals").ToLowerInvariant())
            {
                case "not_equals": return !string.Equals(actual, value, StringComparison.OrdinalIgnoreCase);
                case "contains": return actual.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
                case "not_contains": return actual.IndexOf(value, StringComparison.OrdinalIgnoreCase) < 0;
                case "starts_with": return actual.StartsWith(value, StringComparison.OrdinalIgnoreCase);
                case "ends_with": return actual.EndsWith(value, StringComparison.OrdinalIgnoreCase);
                default: return string.Equals(actual, value, StringComparison.OrdinalIgnoreCase);
            }
        }).ToList();
        if (checks.Count == 0) return true;
        return string.Equals(spec.Combine, "or", StringComparison.OrdinalIgnoreCase) ? checks.Any(c => c) : checks.All(c => c);
    }

    // -- Signatures, drawing checks -----------------------------------------------------

    public IReadOnlyList<ObjectSignature> GetObjectSignatures(IReadOnlyList<string> guids)
    {
        var result = new List<ObjectSignature>();
        foreach (var guid in guids)
        {
            var o = GetObjectByGuid(guid);
            var s = new ObjectSignature { Guid = guid, Found = o != null };
            if (o != null)
            {
                s.Type = o.Type;
                s.Properties["NAME"] = o.Name;
                s.Properties["PROFILE"] = o.Profile;
                s.Properties["MATERIAL"] = o.Material;
                s.Properties["CLASS"] = o.Class;
                s.Properties["FINISH"] = o.Finish ?? "";
                s.Properties["LENGTH"] = (o.LengthMm ?? 0).ToString("0.#", CultureInfo.InvariantCulture);
                s.Properties["WEIGHT"] = (o.WeightKg ?? 0).ToString("0.##", CultureInfo.InvariantCulture);
                if (_udasByGuid.TryGetValue(o.Guid, out var udas))
                    foreach (var kv in udas) s.Udas[kv.Key] = kv.Value;
                if (_detailsByGuid.TryGetValue(o.Guid, out var details)) s.Details.AddRange(details);
            }
            else s.Message = "Object not found.";
            result.Add(s);
        }
        return result;
    }

    public DrawingContentCheckResult CheckDrawingContent(int? viewId, int maxIssues)
    {
        var result = new DrawingContentCheckResult { Backend = BackendName, Drawing = _activeDrawingKey };
        if (string.IsNullOrWhiteSpace(_activeDrawingKey)) { result.Message = "No drawing is open."; return result; }
        result.ViewsChecked = 1;
        result.PartsChecked = 2;
        result.AnnotationsChecked = 2;
        result.Issues.Add(new DrawingContentIssue
        {
            Kind = "unmarked_part", ViewId = viewId ?? 1, ViewName = "Front view",
            ModelGuid = _objects.FirstOrDefault()?.Guid, Detail = "Mock: part without a part mark.",
        });
        result.CountsByKind["unmarked_part"] = 1;
        return result;
    }
}
