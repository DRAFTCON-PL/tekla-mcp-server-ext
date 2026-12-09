using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

// DTOs of the model-operations area (clash check, IFC/NC/report export, catalog validation,
// detailing writes, phases, temporary visualization, macros, filters, drawing content checks).
// Flat, serializable, no Tekla types (AGENTS.md golden rule #5).

/// <summary>Request for <see cref="ITeklaModelService.RunClashCheck"/>.</summary>
public sealed class ClashCheckRequest
{
    /// <summary>Objects to check. Empty + <see cref="UseSelection"/>=false = every object in the model.</summary>
    public List<string> Guids { get; set; } = new List<string>();

    /// <summary>Check the objects currently selected in the Tekla UI.</summary>
    public bool UseSelection { get; set; }

    public bool BetweenParts { get; set; } = true;
    public bool BetweenReferenceModels { get; set; }
    public bool InsideReferenceModels { get; set; }

    /// <summary>Minimum distance (mm) reported as a clash (CLASH_TYPE_MINDISTANCE). 0 = touching/overlap only.</summary>
    public double MinDistance { get; set; }

    /// <summary>How long to wait for ClashCheckDone before answering with what was collected.</summary>
    public int TimeoutSeconds { get; set; } = 50;

    /// <summary>Cap on returned clash rows (all clashes are still counted).</summary>
    public int MaxClashes { get; set; } = 300;
}

public sealed class ClashInfo
{
    public string Guid1 { get; set; } = "";
    public string Guid2 { get; set; } = "";
    public int Id1 { get; set; }
    public int Id2 { get; set; }
    /// <summary>clash / min_distance / cut_through / exact_match / is_inside / complex_clash / failed_solid / failed_test / invalid.</summary>
    public string Type { get; set; } = "";
    /// <summary>Overlap reported by Tekla (mm).</summary>
    public double Overlap { get; set; }
    public string? Type1 { get; set; }
    public string? Name1 { get; set; }
    public string? Profile1 { get; set; }
    public string? Type2 { get; set; }
    public string? Name2 { get; set; }
    public string? Profile2 { get; set; }
}

public sealed class ClashCheckResult
{
    public string Backend { get; set; } = "";
    public WriteTarget? Target { get; set; }
    /// <summary>How many objects were selected for the check (0 = whole model / Tekla's own scope).</summary>
    public int CheckedObjects { get; set; }
    public bool Started { get; set; }
    /// <summary>True when Tekla raised ClashCheckDone before the timeout.</summary>
    public bool Completed { get; set; }
    public bool TimedOut { get; set; }
    /// <summary>Clashes received (ClashDetected events) — complete only when <see cref="Completed"/>.</summary>
    public int ClashCount { get; set; }
    /// <summary>Count Tekla reported in ClashCheckDone, when it did.</summary>
    public int? ReportedCount { get; set; }
    public Dictionary<string, int> ByType { get; set; } = new Dictionary<string, int>();
    public List<ClashInfo> Clashes { get; set; } = new List<ClashInfo>();
    public bool Truncated { get; set; }
    public double ElapsedSeconds { get; set; }
    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

/// <summary>Request for <see cref="ITeklaModelService.ExportModelData"/>.</summary>
public sealed class ModelExportRequest
{
    /// <summary>ifc / nc / report.</summary>
    public string Kind { get; set; } = "";

    /// <summary>ifc/report: output FILE; nc: output DIRECTORY.</summary>
    public string Path { get; set; } = "";

    /// <summary>Objects to export. Empty + UseSelection=false = all objects.</summary>
    public List<string> Guids { get; set; } = new List<string>();
    public bool UseSelection { get; set; }

    public bool Apply { get; set; }

    // --- IFC4 ---
    /// <summary>reference_view (default) / design_transfer_view.</summary>
    public string IfcViewType { get; set; } = "reference_view";
    /// <summary>Property set definition files (.xml), absolute or relative to Tekla's IFC folder as Tekla resolves them.</summary>
    public List<string> PropertySets { get; set; } = new List<string>();
    /// <summary>model_origin (default) / work_plane / base_point.</summary>
    public string BasePoint { get; set; } = "model_origin";
    public string? BasePointGuid { get; set; }
    /// <summary>__Name__ (default) / __Phase__ / a UDA name.</summary>
    public string LayersAs { get; set; } = "__Name__";
    /// <summary>ByObjectClass (default) or an object-representation name.</summary>
    public string ObjectColoring { get; set; } = "ByObjectClass";
    public bool IncludeAssemblies { get; set; } = true;
    public bool IncludeBolts { get; set; } = true;
    public bool IncludeWelds { get; set; }
    public bool IncludeGrids { get; set; } = true;
    public bool IncludeRebars { get; set; } = true;
    public bool IncludePours { get; set; }
    public bool IncludeSurfaceTreatments { get; set; }
    public bool FlatBeamsAsPlates { get; set; } = true;
    public bool LocationFromOrganizer { get; set; }

    // --- NC ---
    /// <summary>NC settings name, e.g. 'DSTV for profiles'.</summary>
    public string? NcSettings { get; set; }

    // --- Report ---
    /// <summary>Report template name without .rpt.</summary>
    public string? ReportTemplate { get; set; }
    public string? Title1 { get; set; }
    public string? Title2 { get; set; }
    public string? Title3 { get; set; }
}

public sealed class ModelExportResult
{
    public string Operation { get; set; } = "";
    public bool Applied { get; set; }
    /// <summary>planned / not_written / committed (file(s) produced) / unknown.</summary>
    public string Outcome { get; set; } = "";
    public WriteTarget? Target { get; set; }
    public string Backend { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>How many objects were exported (null = whole model, not counted).</summary>
    public int? ObjectCount { get; set; }
    /// <summary>Files found at the output after the call (size in bytes).</summary>
    public List<OutputFileInfo> Files { get; set; } = new List<OutputFileInfo>();
    /// <summary>Report text when tekla_create_report was asked for it (returnContentChars).</summary>
    public string? Content { get; set; }
    public List<string> Errors { get; set; } = new List<string>();
    public List<string> Warnings { get; set; } = new List<string>();
    public string? Message { get; set; }
}

public sealed class OutputFileInfo
{
    public string Path { get; set; } = "";
    public long Bytes { get; set; }
}

/// <summary>One name checked by <see cref="ITeklaModelService.ValidateCatalogNames"/>.</summary>
public sealed class CatalogCheckItem
{
    /// <summary>profile / material.</summary>
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Found { get; set; }
    /// <summary>library / parametric / material / none.</summary>
    public string Match { get; set; } = "none";
    /// <summary>Catalog spelling when it differs from the request (case), or the parametric prefix.</summary>
    public string? CatalogName { get; set; }
    public List<string> Suggestions { get; set; } = new List<string>();
    public string? Note { get; set; }
}

public sealed class CatalogCheckResult
{
    public string Backend { get; set; } = "";
    public bool AllFound { get; set; }
    public List<CatalogCheckItem> Items { get; set; } = new List<CatalogCheckItem>();
    public int ProfilesInCatalog { get; set; }
    public int ParametricPrefixes { get; set; }
    public int MaterialsInCatalog { get; set; }
    public string? Message { get; set; }
}

// --- Detailing writes -----------------------------------------------------------------

public sealed class BoltGroupSpec
{
    public string PartToBoltGuid { get; set; } = "";
    /// <summary>Further parts bolted (OtherPartsToBolt), optional.</summary>
    public List<string> OtherPartGuids { get; set; } = new List<string>();
    public string PartToBeBoltedGuid { get; set; } = "";
    public Point3D? FirstPoint { get; set; }
    public Point3D? SecondPoint { get; set; }
    public string BoltStandard { get; set; } = "7990";
    public double BoltSize { get; set; } = 16;
    public double Tolerance { get; set; } = 2;
    /// <summary>site / workshop.</summary>
    public string BoltType { get; set; } = "site";
    /// <summary>Distances along the bolt line (mm), e.g. [60,60] = 3 bolts at 60 mm pitch (BoltArray.AddBoltDistX).</summary>
    public List<double> DistancesX { get; set; } = new List<double>();
    /// <summary>Distances across (mm), e.g. [80] = 2 rows (AddBoltDistY).</summary>
    public List<double> DistancesY { get; set; } = new List<double>();
    public double StartPointOffsetDx { get; set; }
    public double EndPointOffsetDx { get; set; }
    public string? Plane { get; set; }
    public double? PlaneOffset { get; set; }
    public string? Rotation { get; set; }
    public double? RotationOffset { get; set; }
    public string? Depth { get; set; }
    public double? DepthOffset { get; set; }
}

public sealed class WeldSpec
{
    public string MainPartGuid { get; set; } = "";
    public string SecondaryPartGuid { get; set; } = "";
    /// <summary>fillet / bevel_groove_single_v_butt / bevel_groove_single_bevel_butt / square_groove_square_butt / … (Weld type above line).</summary>
    public string TypeAbove { get; set; } = "fillet";
    public double SizeAbove { get; set; } = 5;
    public string? TypeBelow { get; set; }
    public double SizeBelow { get; set; }
    public bool AroundWeld { get; set; } = true;
    public bool ShopWeld { get; set; } = true;
}

public sealed class CutSpec
{
    /// <summary>fitting (plane through Point + X/Y axes) / part_cut (another part as cutting body).</summary>
    public string Kind { get; set; } = "fitting";
    public string TargetGuid { get; set; } = "";
    // fitting
    public Point3D? Origin { get; set; }
    public Point3D? AxisX { get; set; }
    public Point3D? AxisY { get; set; }
    // part_cut
    public string? CutterGuid { get; set; }
    /// <summary>part_cut: delete the cutter part after the cut (Tekla keeps the operative part as a cut body).</summary>
    public bool DeleteCutter { get; set; }
}

public sealed class TransformSpec
{
    public List<string> Guids { get; set; } = new List<string>();
    public double Dx { get; set; }
    public double Dy { get; set; }
    public double Dz { get; set; }
    /// <summary>copy = Operation.CopyObject, move = Operation.MoveObject.</summary>
    public bool Copy { get; set; }
    /// <summary>Number of copies (copy only), each shifted by the vector again.</summary>
    public int Copies { get; set; } = 1;
    /// <summary>After the move/copy, Modify() every component (connection, detail, component)
    /// attached to the moved parts and to the copies, so they follow the new geometry.</summary>
    public bool UpdateComponents { get; set; } = true;

    /// <summary>After the move/copy (and component update), run numbering of modified objects
    /// (tekla_run_numbering); false = only warn when numbering is out of date.</summary>
    public bool Renumber { get; set; } = true;
}

public sealed class JoinPartsSpec
{
    /// <summary>combine (Operation.Combine of two beams) / bent_plate (Operation.CreateBentPlateByParts).</summary>
    public string Kind { get; set; } = "";
    public string FirstGuid { get; set; } = "";
    public string SecondGuid { get; set; } = "";
    /// <summary>bent_plate: bend radius (mm); null = Tekla default.</summary>
    public double? Radius { get; set; }
}

public sealed class PhaseInfo
{
    public int Number { get; set; }
    public string Name { get; set; } = "";
    public string Comment { get; set; } = "";
    public bool IsCurrent { get; set; }
}

public sealed class PhaseListResult
{
    public string Backend { get; set; } = "";
    public List<PhaseInfo> Phases { get; set; } = new List<PhaseInfo>();
    public string? Message { get; set; }
}

// --- Temporary visualization ----------------------------------------------------------

public sealed class VisualizationRequest
{
    /// <summary>color / hide / transparent / show_only / zoom / clear.</summary>
    public string Action { get; set; } = "";
    public List<string> Guids { get; set; } = new List<string>();
    public bool UseSelection { get; set; }
    /// <summary>Color 0..1 (color action).</summary>
    public double Red { get; set; } = 1;
    public double Green { get; set; }
    public double Blue { get; set; }
    /// <summary>Temporary labels/lines to draw (draw action).</summary>
    public List<TemporaryGraphic> Graphics { get; set; } = new List<TemporaryGraphic>();
}

public sealed class TemporaryGraphic
{
    /// <summary>text / line.</summary>
    public string Kind { get; set; } = "text";
    public Point3D? Point { get; set; }
    public Point3D? EndPoint { get; set; }
    public string? Text { get; set; }
}

public sealed class VisualizationResult
{
    public string Backend { get; set; } = "";
    public string Action { get; set; } = "";
    public int AffectedObjects { get; set; }
    public bool Succeeded { get; set; }
    public string? Message { get; set; }
    public List<string> Warnings { get; set; } = new List<string>();
}

// --- Macros, filters ------------------------------------------------------------------

public sealed class MacroInfo
{
    public string Name { get; set; } = "";
    /// <summary>modeling / drawings / root.</summary>
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class MacroListResult
{
    public string Backend { get; set; } = "";
    public List<string> Directories { get; set; } = new List<string>();
    public List<MacroInfo> Macros { get; set; } = new List<MacroInfo>();
    public string? Message { get; set; }
}

public sealed class FilterRule
{
    /// <summary>Category.property, e.g. 'part.profile', 'part.material', 'part.name', 'part.class', 'part.phase', 'assembly.position', 'object.type', or 'uda:NAME' (part UDA).</summary>
    public string Property { get; set; } = "";
    /// <summary>equals / not_equals / contains / not_contains / starts_with / ends_with / greater / less.</summary>
    public string Operator { get; set; } = "equals";
    public string Value { get; set; } = "";
}

public sealed class FilterSpec
{
    public string Name { get; set; } = "";
    /// <summary>selection (.SObjGrp) / view (.VObjGrp).</summary>
    public string Kind { get; set; } = "selection";
    public List<FilterRule> Rules { get; set; } = new List<FilterRule>();
    /// <summary>and / or between rules.</summary>
    public string Combine { get; set; } = "and";
    public bool Overwrite { get; set; }
}

public sealed class FilterInfo
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
}

public sealed class FilterOperationResult
{
    public string Backend { get; set; } = "";
    public string Operation { get; set; } = "";
    public bool Applied { get; set; }
    public string Outcome { get; set; } = "";
    public WriteTarget? Target { get; set; }
    public string? Path { get; set; }
    public int? MatchedObjects { get; set; }
    public List<FilterInfo> Filters { get; set; } = new List<FilterInfo>();
    public List<string> Errors { get; set; } = new List<string>();
    public string? Message { get; set; }
}

// --- Object comparison ----------------------------------------------------------------

/// <summary>Everything that drives numbering, flattened to name → text for a field-by-field diff.</summary>
public sealed class ObjectSignature
{
    public string Guid { get; set; } = "";
    public string Type { get; set; } = "";
    public bool Found { get; set; }
    public Dictionary<string, string> Properties { get; set; } = new Dictionary<string, string>();
    public Dictionary<string, string> Udas { get; set; } = new Dictionary<string, string>();
    /// <summary>Cuts, fittings, welds, bolts, rebars, surface treatments attached to the part, as stable text lines.</summary>
    public List<string> Details { get; set; } = new List<string>();
    public string? Message { get; set; }
}

// --- Drawing content checks -----------------------------------------------------------

public sealed class DrawingContentIssue
{
    /// <summary>unmarked_part / overlapping_annotations.</summary>
    public string Kind { get; set; } = "";
    public int ViewId { get; set; }
    public string? ViewName { get; set; }
    public string? ModelGuid { get; set; }
    public string? Detail { get; set; }
    public List<int> DrawingObjectIds { get; set; } = new List<int>();
}

public sealed class DrawingContentCheckResult
{
    public string Backend { get; set; } = "";
    public string? Drawing { get; set; }
    public int ViewsChecked { get; set; }
    public int PartsChecked { get; set; }
    public int AnnotationsChecked { get; set; }
    public Dictionary<string, int> CountsByKind { get; set; } = new Dictionary<string, int>();
    public List<DrawingContentIssue> Issues { get; set; } = new List<DrawingContentIssue>();
    public bool Truncated { get; set; }
    public string? Message { get; set; }
}

/// <summary>An object that probably belongs to another assembly / host part (tekla_find_orphans).</summary>
public sealed class OrphanInfo
{
    public string Guid { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Name { get; set; }
    public string? Profile { get; set; }
    /// <summary>rebar: current Father GUID (empty when none); loose part: its own assembly.</summary>
    public string? CurrentHostGuid { get; set; }
    public string? SuggestedHostGuid { get; set; }
    public string? SuggestedHostName { get; set; }
    /// <summary>Share of the object's box inside the suggested host's box (0..1).</summary>
    public double Inside { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class OrphanCheckResult
{
    public string Backend { get; set; } = "";
    public string Kind { get; set; } = "";
    public int Scanned { get; set; }
    public int Candidates { get; set; }
    public List<OrphanInfo> Orphans { get; set; } = new List<OrphanInfo>();
    public bool Truncated { get; set; }
    public string? Message { get; set; }
}
