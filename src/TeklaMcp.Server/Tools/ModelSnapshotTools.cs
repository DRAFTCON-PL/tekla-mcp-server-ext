using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// Large results stay on disk: analyses over the files written by tekla_export_parts_file /
/// tekla_export_reference_objects_file ("snapshots"). Only small answers go back to the agent.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Files)]
public static class ModelSnapshotTools
{
    private const string SnapshotHelp =
        "A snapshot is a csv/jsonl file written by tekla_export_parts_file (or tekla_export_reference_objects_file); " +
        "the path must lie under the file-exchange roots. ";

    [McpServerTool(Name = "tekla_summarize_snapshot", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Summarize a snapshot file without loading it into the conversation: row count, columns, top values (with " +
        "weight) per type/profile/material/class/name/assemblyPos, total weight and length. " + SnapshotHelp +
        "Workflow for big models: tekla_export_parts_file → tekla_summarize_snapshot → tekla_query_snapshot.")]
    public static SnapshotSummary SummarizeSnapshot(
        ITeklaModelService model,
        [Description("Snapshot path.")] string path,
        [Description("Top values per column (1..50, default 10).")] int top = 10)
        => SnapshotAnalysis.Summarize(Load(model, path), Math.Max(1, Math.Min(50, top)));

    [McpServerTool(Name = "tekla_query_snapshot", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Filter, project and page a snapshot file. where = conditions joined by AND, one per line or ';', each " +
        "'column OP value' with OP = (equals, case-insensitive), != , ~ (contains), >, <, >=, <= (numbers), e.g. " +
        "'profile ~ HEA; lengthMm > 6000'. fields = columns to return (all when empty). distinct = a column: return " +
        "its distinct values (with counts and weight) among the matches instead of rows. " + SnapshotHelp)]
    public static SnapshotQueryResult QuerySnapshot(
        ITeklaModelService model,
        [Description("Snapshot path.")] string path,
        [Description("Conditions, e.g. 'material = S355J2; weightKg > 100'.")] string? where = null,
        [Description("Comma-separated columns to return.")] string? fields = null,
        [Description("Return distinct values of this column instead of rows.")] string? distinct = null,
        [Description("Zero-based row offset.")] int offset = 0,
        [Description("Rows per page (1..500, default 100).")] int limit = 100)
        => SnapshotAnalysis.Query(Load(model, path), SplitConditions(where), ToolHelpers.ParseList(fields), distinct,
            Math.Max(0, offset), Math.Max(1, Math.Min(500, limit)));

    [McpServerTool(Name = "tekla_diff_snapshots", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Compare two snapshots of the same model by GUID (e.g. before/after a revision): added, removed and " +
        "changed objects with old→new values per column, plus counts per changed column. Numbers within tolerance " +
        "count as equal. Export both with the same fields. " + SnapshotHelp)]
    public static SnapshotDiffResult DiffSnapshots(
        ITeklaModelService model,
        [Description("Older snapshot path.")] string oldPath,
        [Description("Newer snapshot path.")] string newPath,
        [Description("Comma-separated columns to compare. Empty = all columns both files share.")] string? columns = null,
        [Description("Numeric tolerance (default 0.5).")] double tolerance = 0.5,
        [Description("Max rows listed per category (default 200).")] int maxRows = 200)
        => SnapshotAnalysis.Diff(Load(model, oldPath), Load(model, newPath), ToolHelpers.ParseList(columns),
            Math.Max(0, tolerance), Math.Max(1, Math.Min(2000, maxRows)));

    [McpServerTool(Name = "tekla_find_nearby_objects", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Objects whose solid boxes lie within distanceMm of the object guid (gap 0 / overlaps=true = touching or " +
        "intersecting), nearest first. Needs a CSV snapshot exported with fields including solidAabb. " + SnapshotHelp)]
    public static NearbyResult FindNearbyObjects(
        ITeklaModelService model,
        [Description("Snapshot path (csv with solidAabb).")] string path,
        [Description("GUID of the object to search around.")] string guid,
        [Description("Search distance in mm (default 100).")] double distanceMm = 100,
        [Description("Max hits (default 100).")] int maxHits = 100)
        => SnapshotAnalysis.Nearby(Load(model, path), guid, Math.Max(0, distanceMm), Math.Max(1, Math.Min(2000, maxHits)));

    [McpServerTool(Name = "tekla_find_numbering_conflicts", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Find marks shared by objects that differ (same partPos/assemblyPos but a different profile, material, " +
        "length or name) — typical after modeling changes without renumbering. Needs a snapshot exported after " +
        "numbering with fields including partPos and/or assemblyPos and the columns to compare. " + SnapshotHelp)]
    public static NumberingConflictResult FindNumberingConflicts(
        ITeklaModelService model,
        [Description("Snapshot path.")] string path,
        [Description("Mark columns (default partPos,assemblyPos).")] string? markColumns = null,
        [Description("Columns that must agree (default profile,material,lengthMm,name).")] string? compareColumns = null,
        [Description("Length tolerance in mm (default 1).")] double lengthToleranceMm = 1,
        [Description("Max conflicts listed (default 100).")] int maxConflicts = 100)
        => SnapshotAnalysis.NumberingConflicts(Load(model, path), ToolHelpers.ParseList(markColumns),
            ToolHelpers.ParseList(compareColumns), Math.Max(0, lengthToleranceMm), Math.Max(1, Math.Min(2000, maxConflicts)));

    [McpServerTool(Name = "tekla_match_reference_objects", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Copy properties from IFC reference objects to the Tekla parts they coincide with: each part (partsPath, " +
        "csv with solidAabb) is matched to the reference object (referencesPath, csv from " +
        "tekla_export_reference_objects_file with boxes) whose box overlaps it most (≥ minOverlap of the smaller box). " +
        "copyColumns 'SOURCE>UDA_NAME' (or just NAME) chooses what is copied. Writes outputPath as JSONL " +
        "{guid, UDA…} — review the sample, then apply with tekla_set_udas_from_file (preview first). Writes no model data.")]
    public static ReferenceMatchResult MatchReferenceObjects(
        ITeklaModelService model,
        [Description("Parts snapshot (csv with solidAabb).")] string partsPath,
        [Description("Reference objects snapshot (csv with boxes).")] string referencesPath,
        [Description("Comma-separated 'source>target' columns, e.g. 'Mark>USER_FIELD_1,Name>COMMENT'.")] string copyColumns,
        [Description("Output JSONL path for tekla_set_udas_from_file.")] string outputPath,
        [Description("Reference key column shown in the sample (default guid).")] string referenceKeyColumn = "guid",
        [Description("Minimum overlap ratio 0..1 (default 0.5).")] double minOverlap = 0.5,
        [Description("Sample matches returned (default 20).")] int sample = 20)
    {
        ServerMode.ThrowIfReadOnly("tekla_match_reference_objects (it writes a file)");
        var policy = Policy(model);
        if (!policy.TryResolveForWrite(outputPath, out var output, out var error)) throw new McpException(error);
        var copy = ToolHelpers.ParseList(copyColumns);
        if (copy.Count == 0) throw new McpException("copyColumns is required, e.g. 'Mark>USER_FIELD_1'.");
        var (result, matches) = SnapshotAnalysis.MatchReferences(Load(model, partsPath, policy), Load(model, referencesPath, policy),
            copy, referenceKeyColumn, Math.Max(0, Math.Min(1, minOverlap)), Math.Max(0, Math.Min(200, sample)));
        SnapshotAnalysis.WriteMatches(output, matches);
        result.OutputPath = output;
        return result;
    }

    private static List<string> SplitConditions(string? where) =>
        (where ?? "").Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(c => c.Trim()).Where(c => c.Length > 0).ToList();

    internal static FilePathPolicy Policy(ITeklaModelService model)
    {
        string? folder = null;
        try { folder = model.GetWriteTarget().ModelPath; } catch { /* no model: exchange root only */ }
        return FilePathPolicy.FromEnvironment(string.IsNullOrWhiteSpace(folder) ? null : folder);
    }

    private static SnapshotTable Load(ITeklaModelService model, string path, FilePathPolicy? policy = null)
    {
        policy ??= Policy(model);
        if (!policy.TryResolveForRead(path, out var full, out var error)) throw new McpException(error);
        var table = SnapshotAnalysis.Load(full);
        if (table.Rows.Count == 0 && table.Errors.Count > 0)
            throw new McpException("Could not read '" + full + "': " + string.Join("; ", table.Errors.Take(3)));
        return table;
    }
}

/// <summary>Compare objects, check drawing content, and go from drawings back to the model.</summary>
[McpServerToolType]
[Toolset(ToolExposure.Analytics)]
public static class ModelInspectionTools
{
    [McpServerTool(Name = "tekla_compare_objects", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Compare 2..20 objects and return ONLY what differs: report properties (profile, material, length, " +
        "position marks…), UDAs and details (cuts, fittings, welds, bolts, rebars as counts). Answers 'why did " +
        "these get different numbers' or 'what is different about this copy'. GUID/ID/MCP_ORIGIN are ignored unless " +
        "includeIdentity=true.")]
    public static ObjectComparisonResult CompareObjects(
        ITeklaModelService model,
        [Description("Comma-separated GUIDs (2..20).")] string guids,
        [Description("Also report identity fields.")] bool includeIdentity = false)
    {
        var list = ToolHelpers.ParseList(guids).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count < 2 || list.Count > 20) throw new McpException("Give 2 to 20 GUIDs.");
        return ObjectComparison.Compare(model.GetObjectSignatures(list), includeIdentity);
    }

    [McpServerTool(Name = "tekla_check_drawing_content", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Check the ACTIVE drawing's content (complements tekla_find_drawing_issues, which checks the drawing list): " +
        "parts shown without a part mark, and marks/texts whose boxes overlap. viewId limits the check to one view " +
        "(tekla_list_drawing_views). Show the findings with tekla_select_drawing_objects.")]
    public static DrawingContentCheckResult CheckDrawingContent(
        ITeklaModelService model,
        [Description("Optional view ID.")] int? viewId = null,
        [Description("Max issues returned (default 200).")] int maxIssues = 200)
        => model.CheckDrawingContent(viewId, Math.Max(1, Math.Min(2000, maxIssues)));

    [McpServerTool(Name = "tekla_select_model_objects_from_drawings", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Select in the model the objects shown on one or more drawings (keys or exact marks from tekla_list_drawings). " +
        "Replaces the Tekla selection. Up to 20 drawings and `limit` objects.")]
    public static SelectionResult SelectModelObjectsFromDrawings(
        ITeklaModelService model,
        [Description("Comma-separated drawing keys or exact marks.")] string drawings,
        [Description("Max objects selected (default 5000).")] int limit = 5000)
    {
        ServerMode.ThrowIfReadOnly("tekla_select_model_objects_from_drawings (it replaces the Tekla selection)");
        var keys = ToolHelpers.ParseList(drawings).Take(20).ToList();
        if (keys.Count == 0) throw new McpException("drawings is required.");
        var cap = Math.Max(1, Math.Min(20000, limit));
        var guids = new List<string>();
        foreach (var key in keys)
        {
            var offset = 0;
            while (guids.Count < cap)
            {
                var page = model.GetDrawingModelObjects(key, offset, 5000);
                guids.AddRange(page.Items.Select(i => i.Guid).Where(g => !string.IsNullOrWhiteSpace(g)));
                if (!page.Truncated || page.ReturnedCount == 0) break;
                offset += page.ReturnedCount;
            }
        }
        guids = guids.Distinct(StringComparer.OrdinalIgnoreCase).Take(cap).ToList();
        if (guids.Count == 0) throw new McpException("The drawings show no model objects (or none were found).");
        return model.SelectObjects(new ObjectQuery { GuidIn = guids }, cap);
    }
}
