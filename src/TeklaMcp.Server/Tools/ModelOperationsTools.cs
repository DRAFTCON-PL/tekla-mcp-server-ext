using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// Clash check, catalog validation and Tekla's own exporters (IFC4 with property sets, NC/DSTV,
/// report templates). Exports are preview-by-default and write only under the file-exchange roots.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Model)]
public static class ModelCheckTools
{
    [McpServerTool(Name = "tekla_run_clash_check", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Run Tekla's clash check and RETURN the clashes (pairs of GUIDs, clash type, overlap mm, names/profiles). " +
        "Scope: guids (selected in Tekla for the check, then the previous selection is restored), useSelection, " +
        "or — with neither — every part of the model (slow on big models: prefer a scope). Waits for Tekla's " +
        "ClashCheckDone up to timeoutSeconds (max 55 — MCP clients drop longer calls); when timedOut=true the " +
        "list is PARTIAL: split the scope. Changes the UI selection temporarily; writes nothing to the model.")]
    public static ClashCheckResult RunClashCheck(
        ITeklaModelService model,
        [Description("Comma-separated GUIDs to check. Empty = useSelection or whole model.")] string? guids = null,
        [Description("Check the objects currently selected in Tekla.")] bool useSelection = false,
        [Description("Optional selection filter name (.SObjGrp, tekla_list_filters): check only the objects it matches.")] string? filterName = null,
        [Description("Check clashes between native parts (default true).")] bool betweenParts = true,
        [Description("Check clashes between reference models.")] bool betweenReferenceModels = false,
        [Description("Check objects inside reference models.")] bool insideReferenceModels = false,
        [Description("Report pairs closer than this (mm) as min_distance clashes. 0 = only touching/overlapping.")] double minDistance = 0,
        [Description("Seconds to wait for the result (5..55, default 50).")] int timeoutSeconds = 50,
        [Description("Max clash rows returned (all are counted). Default 300.")] int maxClashes = 300)
    {
        ServerMode.ThrowIfReadOnly("tekla_run_clash_check (it changes the Tekla UI selection)");
        if (!string.IsNullOrWhiteSpace(filterName))
        {
            var selected = model.UseFilter(filterName!.Trim(), "select", null);
            if (selected.MatchedObjects is int n && n == 0)
                throw new McpException("Filter '" + filterName + "' matches no objects. " + selected.Message);
            useSelection = true;
            guids = null;
        }
        return model.RunClashCheck(new ClashCheckRequest
        {
            Guids = ToolHelpers.ParseList(guids),
            UseSelection = useSelection,
            BetweenParts = betweenParts,
            BetweenReferenceModels = betweenReferenceModels,
            InsideReferenceModels = insideReferenceModels,
            MinDistance = minDistance,
            TimeoutSeconds = timeoutSeconds,
            MaxClashes = maxClashes,
        });
    }

    [McpServerTool(Name = "tekla_validate_catalog", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Check profile and material names against the catalogs of the OPEN model BEFORE creating parts: library " +
        "profiles (exact; wrong letter case is reported with the catalog spelling), parametric profiles by prefix " +
        "(PL10*200, D60, RHS… — dimensions are not validated) and materials. Unknown names get up to 5 close " +
        "suggestions. tekla_create_beam(s)/column/plate and the generators run this check themselves.")]
    public static CatalogCheckResult ValidateCatalog(
        ITeklaModelService model,
        [Description("Comma-separated profile names, e.g. 'HEA300,IPE 300,PL10*200'.")] string? profiles = null,
        [Description("Comma-separated material names, e.g. 'S355J2,S235'.")] string? materials = null)
        => model.ValidateCatalogNames(ToolHelpers.ParseList(profiles), ToolHelpers.ParseList(materials));
}

[McpServerToolType]
[Toolset(ToolExposure.Files)]
public static class ModelExportTools
{
    private const string ScopeHelp =
        "Scope: guids (selected in Tekla for the export, previous selection restored), useSelection, or all objects. ";

    [McpServerTool(Name = "tekla_export_ifc", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Export IFC4 with Tekla's own exporter (Operation.CreateIFC4ExportFrom*, Tekla 2022+). " + ScopeHelp +
        "propertySets = Tekla property-set definition files (.xml) to include, e.g. the files from " +
        "'…\\Environments\\common\\inp\\IFC\\AdditionalPSets' or your own. The path must end with .ifc or .ifcZip " +
        "and lie under the file-exchange roots (TEKLA_MCP_FILE_ROOT, default %LOCALAPPDATA%\\TeklaMcp\\exchange, plus " +
        "the model folder). Replaces an existing file. Preview unless apply=true.")]
    public static ModelExportResult ExportIfc(
        ITeklaModelService model,
        [Description("Absolute output path (.ifc / .ifcZip).")] string path,
        [Description("Comma-separated GUIDs to export. Empty = useSelection or all.")] string? guids = null,
        [Description("Export the objects currently selected in Tekla.")] bool useSelection = false,
        [Description("reference_view (default) or design_transfer_view.")] string viewType = "reference_view",
        [Description("Property set files (.xml), separated by ';' or newlines.")] string? propertySets = null,
        [Description("model_origin (default), work_plane or base_point.")] string basePoint = "model_origin",
        [Description("Base point GUID when basePoint=base_point.")] string? basePointGuid = null,
        [Description("IFC layer names from: __Name__ (default), __Phase__, or a UDA name.")] string layersAs = "__Name__",
        [Description("Colors: ByObjectClass (default) or an object representation name.")] string objectColoring = "ByObjectClass",
        [Description("Export assemblies (default true).")] bool includeAssemblies = true,
        [Description("Export bolts (default true).")] bool includeBolts = true,
        [Description("Export welds.")] bool includeWelds = false,
        [Description("Export grids (default true).")] bool includeGrids = true,
        [Description("Export reinforcement (default true).")] bool includeRebars = true,
        [Description("Export pour objects.")] bool includePours = false,
        [Description("Export surface treatments and surfaces.")] bool includeSurfaceTreatments = false,
        [Description("Flat beams as plates (default true).")] bool flatBeamsAsPlates = true,
        [Description("Spatial location from the Organizer instead of building hierarchy.")] bool locationFromOrganizer = false,
        [Description("Set true to export. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.ExportModelData(new ModelExportRequest
        {
            Kind = "ifc",
            Path = path,
            Guids = ToolHelpers.ParseList(guids),
            UseSelection = useSelection,
            IfcViewType = viewType,
            PropertySets = (propertySets ?? "").Split(new[] { ';', '\r', '\n' }, System.StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim()).Where(p => p.Length > 0).ToList(),
            BasePoint = basePoint,
            BasePointGuid = basePointGuid,
            LayersAs = layersAs,
            ObjectColoring = objectColoring,
            IncludeAssemblies = includeAssemblies,
            IncludeBolts = includeBolts,
            IncludeWelds = includeWelds,
            IncludeGrids = includeGrids,
            IncludeRebars = includeRebars,
            IncludePours = includePours,
            IncludeSurfaceTreatments = includeSurfaceTreatments,
            FlatBeamsAsPlates = flatBeamsAsPlates,
            LocationFromOrganizer = locationFromOrganizer,
            Apply = apply,
        }));

    [McpServerTool(Name = "tekla_export_nc_files", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Create NC (DSTV) fabrication files with Tekla's NC settings (Operation.CreateNCFilesFrom*). " + ScopeHelp +
        "Parts must be numbered (tekla_get_numbering_status). outputDirectory must lie under the file-exchange roots. " +
        "Overwrites files of the same names. Preview unless apply=true.")]
    public static ModelExportResult ExportNcFiles(
        ITeklaModelService model,
        [Description("NC settings name, e.g. 'DSTV for profiles' or 'DSTV for plates'.")] string ncSettings,
        [Description("Absolute output directory.")] string outputDirectory,
        [Description("Comma-separated part GUIDs. Empty = useSelection or all.")] string? guids = null,
        [Description("Export the parts currently selected in Tekla.")] bool useSelection = false,
        [Description("Set true to export. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.ExportModelData(new ModelExportRequest
        {
            Kind = "nc", Path = outputDirectory, NcSettings = ncSettings,
            Guids = ToolHelpers.ParseList(guids), UseSelection = useSelection, Apply = apply,
        }));

    [McpServerTool(Name = "tekla_create_report", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Create a report from a Tekla report template (.rpt, e.g. 'Assembly_list', 'Material_list', 'Bolt_list') " +
        "with Operation.CreateReportFrom*. " + ScopeHelp + "The output file must lie under the file-exchange " +
        "roots (.xsr, .txt, .csv, .xml, .html, .xls(x)). returnContentChars>0 returns the report text in 'content' " +
        "(waits ≤ 20 s for Tekla to finish the file). Preview unless apply=true.")]
    public static ModelExportResult CreateReport(
        ITeklaModelService model,
        [Description("Template name without .rpt.")] string template,
        [Description("Absolute output file path.")] string path,
        [Description("Comma-separated GUIDs. Empty = useSelection or all.")] string? guids = null,
        [Description("Report the objects currently selected in Tekla.")] bool useSelection = false,
        [Description("Title line 1.")] string? title1 = null,
        [Description("Title line 2.")] string? title2 = null,
        [Description("Title line 3.")] string? title3 = null,
        [Description("After apply: wait for the file (≤ 20 s) and return its text, up to this many characters (0 = don't, max 60000).")] int returnContentChars = 0,
        [Description("Set true to create. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
    {
        var result = ToolHelpers.Write(model, expectedModelPath, () => model.ExportModelData(new ModelExportRequest
        {
            Kind = "report", Path = path, ReportTemplate = template, Title1 = title1, Title2 = title2, Title3 = title3,
            Guids = ToolHelpers.ParseList(guids), UseSelection = useSelection, Apply = apply,
        }));
        if (apply && returnContentChars > 0)
            result.Content = ReadReportText(result.Path, System.Math.Min(60000, returnContentChars), out _, out _);
        return result;
    }

    private static string? ReadReportText(string path, int maxChars, out bool truncated, out string? note)
    {
        truncated = false;
        note = null;
        var deadline = System.DateTime.UtcNow.AddSeconds(20);
        long lastSize = -1;
        while (System.DateTime.UtcNow < deadline)
        {
            try
            {
                var info = new System.IO.FileInfo(path);
                if (info.Exists && info.Length > 0 && info.Length == lastSize)
                {
                    var text = System.IO.File.ReadAllText(path, System.Text.Encoding.Default);
                    truncated = text.Length > maxChars;
                    return truncated ? text.Substring(0, maxChars) + "\n… (truncated; read the file for the rest)" : text;
                }
                lastSize = info.Exists ? info.Length : -1;
            }
            catch (System.IO.IOException) { /* still being written */ }
            System.Threading.Thread.Sleep(500);
        }
        note = "Report file not ready within 20 s.";
        return null;
    }
}

/// <summary>
/// Detailing writes: bolts, welds, fittings and part cuts, move/copy, combine beams, bent plates,
/// assembly membership and phases. All preview-by-default, stamped with MCP_ORIGIN, committed once.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Model)]
public static class ModelDetailingTools
{
    [McpServerTool(Name = "tekla_create_bolt_groups", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Insert bolt arrays (BoltArray) — up to 100 per call. Each item: partToBoltGuid (main), partToBeBoltedGuid, " +
        "otherPartGuids (optional), firstPoint/secondPoint (GLOBAL mm, the bolt line), boltStandard (e.g. '7990'), " +
        "boltSize (mm), tolerance, boltType site|workshop, distancesX (pitches along the line, e.g. [70,70] = 3 bolts), " +
        "distancesY (gauges across, e.g. [100] = 2 rows), start/endPointOffsetDx, optional plane/rotation/depth. " +
        "Preview unless apply=true.")]
    public static WriteResult CreateBoltGroups(
        ITeklaModelService model,
        [Description("Bolt group specifications (max 100).")] IReadOnlyList<BoltGroupSpec> bolts,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.CreateBoltGroups((bolts ?? new List<BoltGroupSpec>()).Take(100).ToList(), apply));

    [McpServerTool(Name = "tekla_create_welds", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description(
        "Insert welds between part pairs — up to 200 per call. typeAbove/typeBelow: fillet, bevel_groove_single_v_butt, " +
        "bevel_groove_single_bevel_butt, square_groove_square_butt, plug, … (Tekla WeldTypeEnum names without " +
        "WELD_TYPE_). sizeAbove/sizeBelow in mm; aroundWeld, shopWeld. Preview unless apply=true.")]
    public static WriteResult CreateWelds(
        ITeklaModelService model,
        [Description("Weld specifications (max 200).")] IReadOnlyList<WeldSpec> welds,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.CreateWelds((welds ?? new List<WeldSpec>()).Take(200).ToList(), apply));

    [McpServerTool(Name = "tekla_create_cuts", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Cut parts. kind='fitting': end cut by a plane through origin with axisX/axisY (GLOBAL mm/vectors; the part " +
        "end on the far side is removed). kind='part_cut': cut targetGuid with the body of cutterGuid (BooleanPart, " +
        "BOOLEAN_CUT); deleteCutter=true removes the cutter part afterwards. Up to 100 per call. Preview unless apply=true.")]
    public static WriteResult CreateCuts(
        ITeklaModelService model,
        [Description("Cut specifications (max 100).")] IReadOnlyList<CutSpec> cuts,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.CreateCuts((cuts ?? new List<CutSpec>()).Take(100).ToList(), apply));

    [McpServerTool(Name = "tekla_move_objects", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Move or copy objects by a GLOBAL vector (dx, dy, dz mm) with Operation.MoveObject / CopyObject (parts keep " +
        "their details: cuts, welds, bolts, components follow Tekla's rules). copy=true + copies=N makes N copies at " +
        "1×, 2×, … N× the vector. Max 200 objects, 100 copies. Preview unless apply=true.")]
    public static WriteResult MoveObjects(
        ITeklaModelService model,
        [Description("Comma-separated GUIDs.")] string guids,
        [Description("Vector X (mm).")] double dx = 0,
        [Description("Vector Y (mm).")] double dy = 0,
        [Description("Vector Z (mm).")] double dz = 0,
        [Description("Copy instead of move.")] bool copy = false,
        [Description("Number of copies (copy only), default 1.")] int copies = 1,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null,
        [Description("After the move/copy, update (Modify) every connection/detail/component attached to the moved " +
                     "parts and the copies so they follow the new geometry. Default true.")] bool updateComponents = true,
        [Description("After the move/copy (and component update), run numbering of modified objects with the current " +
                     "settings (as tekla_run_numbering). false = only warn when numbering is out of date. Default true.")] bool renumber = true)
    {
        var list = ToolHelpers.ParseList(guids).Take(200).ToList();
        if (list.Count == 0) throw new McpException("guids is required.");
        return ToolHelpers.Write(model, expectedModelPath, () => model.TransformObjects(new TransformSpec
        {
            Guids = list, Dx = dx, Dy = dy, Dz = dz, Copy = copy, Copies = copies, UpdateComponents = updateComponents, Renumber = renumber,
        }, apply));
    }

    [McpServerTool(Name = "tekla_refresh_components", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Update (Modify, i.e. re-run) every connection, detail and component attached to the given parts/assemblies " +
        "(or to component GUIDs directly), or to the Tekla selection — the API equivalent of opening each component " +
        "and pressing Modify. Use it after parts were moved, resized or edited and their components did not follow. " +
        "Returns updated/failed counts. Preview (list of components) unless apply=true.")]
    public static WriteResult RefreshComponents(
        ITeklaModelService model,
        [Description("Comma-separated GUIDs of parts, assemblies or components. Empty = useSelection.")] string? guids = null,
        [Description("Use the objects selected in Tekla.")] bool useSelection = false,
        [Description("Max components updated (default 2000, max 5000).")] int limit = 2000,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null,
        [Description("After the update, run numbering of modified objects with the current settings (as " +
                     "tekla_run_numbering). false = only warn when numbering is out of date. Default true.")] bool renumber = true)
    {
        var list = ToolHelpers.ParseList(guids).Take(5000).ToList();
        if (list.Count == 0 && !useSelection) throw new McpException("Give guids or useSelection=true.");
        return ToolHelpers.Write(model, expectedModelPath, () => model.RefreshComponents(list, useSelection, limit, apply, renumber));
    }

    [McpServerTool(Name = "tekla_join_parts", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Join part pairs. kind='combine': two beams into one (Operation.Combine; the second beam is deleted). " +
        "kind='bent_plate': two contour plates into a bent plate (Operation.CreateBentPlateByParts, optional radius mm; " +
        "the plates are replaced). Up to 50 pairs. Preview unless apply=true.")]
    public static WriteResult JoinParts(
        ITeklaModelService model,
        [Description("Join specifications (max 50).")] IReadOnlyList<JoinPartsSpec> joins,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.JoinParts((joins ?? new List<JoinPartsSpec>()).Take(50).ToList(), apply));

    [McpServerTool(Name = "tekla_attach_to_assembly", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Add loose parts (or, with asSubAssemblies=true, whole assemblies as sub-assemblies) to the assembly of " +
        "mainGuid (a part of that assembly, or the assembly). Typical use: embeds/loose plates/rebars that ended up in " +
        "their own assembly. Max 200. Preview unless apply=true.")]
    public static WriteResult AttachToAssembly(
        ITeklaModelService model,
        [Description("GUID of a part of the target assembly (or the assembly).")] string mainGuid,
        [Description("Comma-separated GUIDs to attach.")] string guids,
        [Description("Attach their assemblies as sub-assemblies instead of the parts.")] bool asSubAssemblies = false,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath,
            () => model.AttachToAssembly(mainGuid, ToolHelpers.ParseList(guids).Take(200).ToList(), asSubAssemblies, apply));

    [McpServerTool(Name = "tekla_list_phases", ReadOnly = true, OpenWorld = false)]
    [Description("List the phases of the open model (number, name, comment, current).")]
    public static PhaseListResult ListPhases(ITeklaModelService model) => model.GetPhases();

    [McpServerTool(Name = "tekla_create_phase", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a phase. Refused when the number exists. Preview unless apply=true.")]
    public static WriteResult CreatePhase(
        ITeklaModelService model,
        [Description("Phase number.")] int number,
        [Description("Phase name.")] string name,
        [Description("Phase comment.")] string? comment = null,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.CreatePhase(number, name, comment, apply));

    [McpServerTool(Name = "tekla_set_phase", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Assign objects (max 500) to an existing phase. Preview unless apply=true.")]
    public static WriteResult SetPhase(
        ITeklaModelService model,
        [Description("Comma-separated GUIDs.")] string guids,
        [Description("Existing phase number (tekla_list_phases).")] int phaseNumber,
        [Description("Set true to commit. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath,
            () => model.SetObjectsPhase(ToolHelpers.ParseList(guids).Take(500).ToList(), phaseNumber, apply));
}

/// <summary>Temporary, UI-only visualization in the model views.</summary>
[McpServerToolType]
[Toolset(ToolExposure.Visual)]
public static class ModelVisualizationTools
{
    [McpServerTool(Name = "tekla_visualize_objects", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Temporary display in the Tekla model views — nothing is written to the model: action=color (red/green/blue " +
        "0..1), hide, transparent, show_only (hide everything else), zoom (fit views to the objects), draw (temporary " +
        "text/lines: graphics=[{kind:'text',point:{x,y,z},text:'A1'}, {kind:'line',point:…,endPoint:…}]), clear " +
        "(undo colors/visibility and redraw), redraw (refresh the views). Scope: guids or useSelection. Use it to SHOW the user what you found (clashes, " +
        "unmarked parts, conflicts) and clear it afterwards.")]
    public static VisualizationResult Visualize(
        ITeklaModelService model,
        [Description("color, hide, transparent, show_only, zoom, draw, clear or redraw.")] string action,
        [Description("Comma-separated GUIDs.")] string? guids = null,
        [Description("Use the current Tekla selection.")] bool useSelection = false,
        [Description("Red 0..1 (color/draw).")] double red = 1,
        [Description("Green 0..1 (color/draw).")] double green = 0,
        [Description("Blue 0..1 (color/draw).")] double blue = 0,
        [Description("Temporary graphics for action=draw (max 500).")] IReadOnlyList<TemporaryGraphic>? graphics = null)
    {
        ServerMode.ThrowIfReadOnly("tekla_visualize_objects (it changes the Tekla views)");
        return model.Visualize(new VisualizationRequest
        {
            Action = action,
            Guids = ToolHelpers.ParseList(guids).Take(5000).ToList(),
            UseSelection = useSelection,
            Red = red, Green = green, Blue = blue,
            Graphics = (graphics ?? new List<TemporaryGraphic>()).Take(500).ToList(),
        });
    }
}

/// <summary>Tekla macros (.cs in XS_MACRO_DIRECTORY).</summary>
[McpServerToolType]
[Toolset(ToolExposure.Scripting)]
public static class ModelMacroTools
{
    [McpServerTool(Name = "tekla_list_macros", ReadOnly = true, OpenWorld = false)]
    [Description("List the macros (.cs) in the XS_MACRO_DIRECTORY folders, modeling and drawings.")]
    public static MacroListResult ListMacros(ITeklaModelService model) => model.ListMacros();

    [McpServerTool(Name = "tekla_run_macro", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Run a Tekla macro by file name (Operation.RunMacro) and wait up to 45 s for it to finish. A macro can change " +
        "ANYTHING and cannot be previewed: show the user the macro (its path is in the preview) and get their " +
        "go-ahead before apply=true. Preview unless apply=true.")]
    public static WriteResult RunMacro(
        ITeklaModelService model,
        [Description("Macro file name, e.g. 'MyMacro.cs' (from tekla_list_macros).")] string name,
        [Description("Set true to run. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.RunMacro(name, apply));

    [McpServerTool(Name = "tekla_run_numbering", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Run model numbering (Numbering > Number modified objects, with the current numbering settings). The Tekla 2022 " +
        "Open API has no numbering call, so this runs the Akit command 'acmd_partnumbers_all' through a small macro " +
        "written to %LOCALAPPDATA%\\TeklaMcp\\macros (never into the Tekla installation). Preview shows whether numbering " +
        "is up to date; apply=true runs it and reports IsNumberingUpToDateAll before/after. Changes part and assembly " +
        "positions. Preview unless apply=true.")]
    public static WriteResult RunNumbering(
        ITeklaModelService model,
        [Description("Set true to run numbering. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.RunNumbering(apply));
}

/// <summary>Selection and view filters (.SObjGrp / .VObjGrp).</summary>
[McpServerToolType]
[Toolset(ToolExposure.Model)]
public static class ModelFilterTools
{
    [McpServerTool(Name = "tekla_list_filters", ReadOnly = true, OpenWorld = false)]
    [Description("List the selection (.SObjGrp) and view (.VObjGrp) filters in the model's attributes folder.")]
    public static FilterOperationResult ListFilters(ITeklaModelService model) => model.ListFilters();

    [McpServerTool(Name = "tekla_create_filter", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Write a selection (kind=selection → .SObjGrp) or view (kind=view → .VObjGrp) filter into the model's " +
        "attributes folder with Tekla.Structures.Filtering. rules=[{property:'part.profile', operator:'starts_with', " +
        "value:'HEA'}, …]; properties: part.profile/material/name/class/finish/prefix/phase/position, " +
        "assembly.name/prefix/position/phase, uda:NAME; operators: equals, not_equals, contains, not_contains, " +
        "starts_with, ends_with (text), equals/not_equals/greater/less (numbers). combine: and|or. Preview unless apply=true.")]
    public static FilterOperationResult CreateFilter(
        ITeklaModelService model,
        [Description("Filter name (file name without extension).")] string name,
        [Description("Rules.")] IReadOnlyList<FilterRule> rules,
        [Description("selection (default) or view.")] string kind = "selection",
        [Description("and (default) or or.")] string combine = "and",
        [Description("Replace an existing filter of that name.")] bool overwrite = false,
        [Description("Set true to write. Default false = preview.")] bool apply = false,
        [Description(ToolHelpers.ExpectedModelPathDescription)] string? expectedModelPath = null)
        => ToolHelpers.Write(model, expectedModelPath, () => model.CreateFilter(new FilterSpec
        {
            Name = name, Kind = kind, Combine = combine, Overwrite = overwrite,
            Rules = (rules ?? new List<FilterRule>()).ToList(),
        }, apply));

    [McpServerTool(Name = "tekla_count_by_filter", ReadOnly = true, OpenWorld = false)]
    [Description("Count the objects a named SELECTION filter matches (ModelObjectSelector.GetObjectsByFilterName). Changes nothing.")]
    public static FilterOperationResult CountByFilter(
        ITeklaModelService model,
        [Description("Selection filter name (case-sensitive).")] string filterName)
        => model.UseFilter(filterName, "count", null);

    [McpServerTool(Name = "tekla_use_filter", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "action=select: select in Tekla every object a named SELECTION filter matches. action=apply_view: set a VIEW " +
        "filter on the open model view named viewName (all visible views when omitted).")]
    public static FilterOperationResult UseFilter(
        ITeklaModelService model,
        [Description("Filter name (case-sensitive).")] string filterName,
        [Description("select or apply_view.")] string action = "select",
        [Description("apply_view: the view name; empty = all visible views.")] string? viewName = null)
    {
        ServerMode.ThrowIfReadOnly("tekla_use_filter (it changes the Tekla selection or views)");
        if (action != "select" && action != "apply_view") throw new McpException("action must be select or apply_view.");
        return model.UseFilter(filterName, action, viewName);
    }
}

/// <summary>Selection conversion and orphan detection.</summary>
[McpServerToolType]
[Toolset(ToolExposure.Analytics)]
public static class ModelSelectionOpsTools
{
    [McpServerTool(Name = "tekla_convert_selection", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Replace the current Tekla selection by the ASSEMBLIES (mode=assemblies) or the MAIN PARTS (mode=main_parts) " +
        "of the selected objects (rebars: via their host part). Typical before tekla_create_report, NC export or " +
        "assembly drawings.")]
    public static SelectionResult ConvertSelection(
        ITeklaModelService model,
        [Description("assemblies or main_parts.")] string mode = "assemblies",
        [Description("Max objects selected (default 5000).")] int limit = 5000)
    {
        ServerMode.ThrowIfReadOnly("tekla_convert_selection (it replaces the Tekla selection)");
        var m = (mode ?? "").Trim().ToLowerInvariant();
        if (m != "assemblies" && m != "main_parts") throw new McpException("mode must be assemblies or main_parts.");
        return model.ConvertSelection(m, System.Math.Max(1, System.Math.Min(20000, limit)));
    }

    [McpServerTool(Name = "tekla_find_orphans", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Find objects that probably belong elsewhere. kind=parts: single-part assemblies (embeds, loose plates, anchors) " +
        "whose box lies inside a part of ANOTHER assembly (≥ minInside of their box). kind=rebars: rebars with no host " +
        "part or lying outside their host. Each hit suggests a host; fix with tekla_attach_to_assembly (preview first). " +
        "Scans up to maxScan parts (box per part via GetSolid, ~1.5 ms each) — scope with useSelection on big models.")]
    public static OrphanCheckResult FindOrphans(
        ITeklaModelService model,
        [Description("parts (default) or rebars.")] string kind = "parts",
        [Description("Only check the objects selected in Tekla (hosts are still searched in the whole model).")] bool useSelection = false,
        [Description("Minimum share of the box inside the host, 0..1 (default 0.9).")] double minInside = 0.9,
        [Description("Box tolerance in mm (default 5).")] double toleranceMm = 5,
        [Description("Max parts scanned (default 30000).")] int maxScan = 30000,
        [Description("Max hits returned (default 200).")] int maxResults = 200)
        => model.FindOrphans(kind, useSelection, System.Math.Max(0.05, System.Math.Min(1, minInside)), System.Math.Max(0, toleranceMm),
            System.Math.Max(100, System.Math.Min(200000, maxScan)), System.Math.Max(1, System.Math.Min(2000, maxResults)));
}
