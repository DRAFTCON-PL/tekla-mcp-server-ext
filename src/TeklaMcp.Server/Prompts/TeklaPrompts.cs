using System.ComponentModel;
using ModelContextProtocol.Server;

namespace TeklaMcp.Server.Prompts;

/// <summary>
/// Ready-made workflows (MCP prompts) the user can pick in the client. Each prompt only tells the
/// agent which tools to use in which order and where to stop for the user's go-ahead; the tools keep
/// their own safety (preview by default, read-only mode).
/// </summary>
[McpServerPromptType]
public static class TeklaPrompts
{
    private const string Safety =
        "\nRules: every write tool is a preview until apply=true — show the preview counts to the user and wait " +
        "for their go-ahead before apply=true. Pass expectedModelPath from tekla_get_model_summary on writes. " +
        "If the server is read-only, stop at the analysis and say which step needs write mode.";

    [McpServerPrompt(Name = "tekla_inspect_model")]
    [Description("Overview of the open model: size, materials, profiles, weights, modeling issues.")]
    public static string InspectModel(
        [Description("Optional focus, e.g. 'columns of axis A' or 'phase 2'.")] string? focus = null) =>
        "Give me an engineering overview of the open Tekla model" + Focus(focus) + ".\n" +
        "1. tekla_get_model_summary and tekla_count_objects.\n" +
        "2. If the model has more than ~2000 parts: tekla_export_parts_file (csv, fields guid,type,name,profile," +
        "material,class,assemblyPos,lengthMm,weightKg) then tekla_summarize_snapshot; otherwise tekla_analyze_by_material " +
        "and tekla_group_weight_by.\n" +
        "3. tekla_find_modeling_issues and tekla_list_phases.\n" +
        "Answer with a short table (material/profile, count, weight) and a list of issues with GUIDs.";

    [McpServerPrompt(Name = "tekla_check_clashes")]
    [Description("Run a clash check on a scope, explain the clashes and show them in the model.")]
    public static string CheckClashes(
        [Description("Scope: 'selection', a list of GUIDs, or empty for the whole model.")] string? scope = null) =>
        "Check clashes in the Tekla model (scope: " + (string.IsNullOrWhiteSpace(scope) ? "whole model" : scope) + ").\n" +
        "1. tekla_run_clash_check with that scope (useSelection=true for 'selection'). If timedOut=true, split the " +
        "scope (e.g. by phase or by tekla_find_objects) and repeat.\n" +
        "2. Group the clashes by profile pair and type; for the worst ones call tekla_compare_objects or " +
        "tekla_get_properties.\n" +
        "3. tekla_visualize_objects action=color red for the clashing parts, action=zoom on the worst one; at the " +
        "end offer action=clear.\n" +
        "Answer: count per type, a short table of the top clashes (GUIDs, names, overlap mm) and suggested fixes." + Safety;

    [McpServerPrompt(Name = "tekla_model_steel_frame")]
    [Description("Model a steel frame from a description: grid, columns, beams, catalog check, preview first.")]
    public static string ModelSteelFrame(
        [Description("What to build, e.g. '3 bays x 6 m, 2 frames at 5 m, columns HEA300, beams IPE400, S355J2'.")] string description) =>
        "Model this steel structure in Tekla: " + description + "\n" +
        "1. tekla_list_grids; if a grid is missing, tekla_create_column_grid (preview).\n" +
        "2. tekla_validate_catalog for every profile and material; replace unknown names with the suggestions after " +
        "asking me.\n" +
        "3. Prefer tekla_generate_frame, otherwise tekla_create_beams / tekla_create_column (batch, preview).\n" +
        "4. After apply: tekla_find_modeling_issues and tekla_run_clash_check on the new parts." + Safety;

    [McpServerPrompt(Name = "tekla_add_connections")]
    [Description("Add bolts, welds and cuts (or a Tekla component) between parts.")]
    public static string AddConnections(
        [Description("What to connect, e.g. 'beam end plates to the columns of axis B, M20 8.8, 4 bolts'.")] string description) =>
        "Detail these connections in Tekla: " + description + "\n" +
        "1. Identify the parts (tekla_get_selected_objects or tekla_find_objects) and their geometry " +
        "(tekla_get_properties, tekla_get_solid_bbox).\n" +
        "2. Prefer a Tekla component when one fits: tekla_find_connections / tekla_copy_connection from a working " +
        "detail, or tekla_create_connection.\n" +
        "3. Otherwise model it: plates (tekla_create_plate), tekla_create_cuts (fitting / part_cut), " +
        "tekla_create_bolt_groups, tekla_create_welds, then tekla_attach_to_assembly where needed.\n" +
        "4. Check: tekla_run_clash_check on the connected parts." + Safety;

    [McpServerPrompt(Name = "tekla_export_and_validate")]
    [Description("Validate, then export IFC (with property sets), NC files or reports.")]
    public static string ExportAndValidate(
        [Description("What to export: ifc, nc, report (or several).")] string what = "ifc",
        [Description("Output folder under the file-exchange roots (optional).")] string? folder = null) =>
        "Prepare and export from Tekla: " + what + (string.IsNullOrWhiteSpace(folder) ? "" : " into " + folder) + ".\n" +
        "1. Validate first: tekla_get_numbering_status (NC and reports need numbered parts), tekla_find_modeling_issues, " +
        "and on a snapshot tekla_find_numbering_conflicts.\n" +
        "2. IFC: tekla_export_ifc (ask me which property set files to include); NC: tekla_export_nc_files (ask for the " +
        "NC settings name); reports: tekla_create_report with the template name.\n" +
        "3. Report the files written (path, size)." + Safety;

    [McpServerPrompt(Name = "tekla_organize_phases")]
    [Description("Create phases and assign objects to them, with filters for the views.")]
    public static string OrganizePhases(
        [Description("Phasing rule, e.g. 'phase 1 = axes 1-3, phase 2 = axes 4-6'.")] string rule) =>
        "Organize the model into phases: " + rule + "\n" +
        "1. tekla_list_phases; create missing ones with tekla_create_phase.\n" +
        "2. Find the objects for each phase (tekla_find_objects, or a snapshot + tekla_query_snapshot) and assign them " +
        "with tekla_set_phase.\n" +
        "3. Optionally tekla_create_filter (kind=view, rule part.phase equals N) per phase and tekla_use_filter " +
        "action=apply_view." + Safety;

    [McpServerPrompt(Name = "tekla_review_drawings")]
    [Description("Review drawings: list problems, unmarked parts, overlapping marks; link back to the model.")]
    public static string ReviewDrawings(
        [Description("Which drawings, e.g. 'all assembly drawings of phase 2' (optional).")] string? scope = null) =>
        "Review Tekla drawings" + Focus(scope) + ".\n" +
        "1. tekla_list_drawings and tekla_find_drawing_issues (status, up-to-date, missing marks/names).\n" +
        "2. For the drawings to check: tekla_open_drawing, then tekla_check_drawing_content (unmarked parts, " +
        "overlapping marks/texts); show findings with tekla_select_drawing_objects; tekla_close_drawing.\n" +
        "3. To find the parts in the model: tekla_select_model_objects_from_drawings.\n" +
        "Answer with a table per drawing: problem, count, objects.";

    [McpServerPrompt(Name = "tekla_compare_revisions")]
    [Description("Snapshot the model now and compare with an earlier snapshot.")]
    public static string CompareRevisions(
        [Description("Path of the earlier snapshot (csv/jsonl), or empty to only take a snapshot now.")] string? oldSnapshot = null) =>
        "Take a model snapshot and compare revisions.\n" +
        "1. tekla_export_parts_file (csv; fields guid,type,name,profile,material,class,assemblyPos,partPos,lengthMm," +
        "weightKg,solidAabb) into a dated file in the exchange folder.\n" +
        (string.IsNullOrWhiteSpace(oldSnapshot)
            ? "2. Report the file path so it can be compared later.\n"
            : "2. tekla_diff_snapshots oldPath=" + oldSnapshot + " newPath=<new file>.\n" +
              "3. Summarize added/removed/changed objects and which properties changed; mark changed parts with " +
              "tekla_visualize_objects.\n");

    private static string Focus(string? focus) =>
        string.IsNullOrWhiteSpace(focus) ? "" : " (focus: " + focus!.Trim() + ")";
}
