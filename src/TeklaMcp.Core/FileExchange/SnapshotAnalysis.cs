using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace TeklaMcp.Core.FileExchange;

/// <summary>One row of a snapshot file, flattened: column → text.</summary>
public sealed class SnapshotRow
{
    public string Guid { get; set; } = "";
    public Dictionary<string, string> Values { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public string Get(string column) => Values.TryGetValue(column, out var v) ? v ?? "" : "";

    public double? Number(string column) =>
        double.TryParse(Get(column).Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : (double?)null;

    /// <summary>The solid AABB when the file has it (CSV minX…maxZ columns, or flattened 'solidAabb.minX').</summary>
    public bool TryGetBox(out double[] box)
    {
        box = new double[6];
        var names = new[] { "minX", "minY", "minZ", "maxX", "maxY", "maxZ" };
        for (var i = 0; i < 6; i++)
        {
            var v = Number(names[i]) ?? Number("solidAabb." + names[i]) ?? Number("aabb." + names[i]);
            if (v == null) return false;
            box[i] = v.Value;
        }
        return true;
    }
}

public sealed class SnapshotTable
{
    public string Path { get; set; } = "";
    public List<string> Columns { get; set; } = new List<string>();
    public List<SnapshotRow> Rows { get; set; } = new List<SnapshotRow>();
    public int BadRows { get; set; }
    public List<string> Errors { get; set; } = new List<string>();
}

public sealed class SnapshotSummary
{
    public string Path { get; set; } = "";
    public int RowCount { get; set; }
    public int BadRows { get; set; }
    public List<string> Columns { get; set; } = new List<string>();
    /// <summary>For each grouping column present (type, profile, material, class, name, assemblyPos): top values with counts.</summary>
    public Dictionary<string, List<ValueCount>> Top { get; set; } = new Dictionary<string, List<ValueCount>>();
    public double? TotalWeightKg { get; set; }
    public double? TotalLengthMm { get; set; }
}

public sealed class ValueCount
{
    public string Value { get; set; } = "";
    public int Count { get; set; }
    public double? WeightKg { get; set; }
}

public sealed class SnapshotQueryResult
{
    public string Path { get; set; } = "";
    public int MatchedRows { get; set; }
    public int Offset { get; set; }
    public List<Dictionary<string, string>> Rows { get; set; } = new List<Dictionary<string, string>>();
    public List<ValueCount> Distinct { get; set; } = new List<ValueCount>();
    public bool Truncated { get; set; }
    public int? NextOffset { get; set; }
    public string? Message { get; set; }
}

public sealed class SnapshotChange
{
    public string Guid { get; set; } = "";
    /// <summary>Column → [old, new].</summary>
    public Dictionary<string, string[]> Changes { get; set; } = new Dictionary<string, string[]>();
}

public sealed class SnapshotDiffResult
{
    public string OldPath { get; set; } = "";
    public string NewPath { get; set; } = "";
    public int OldRows { get; set; }
    public int NewRows { get; set; }
    public int AddedCount { get; set; }
    public int RemovedCount { get; set; }
    public int ChangedCount { get; set; }
    public int UnchangedCount { get; set; }
    public List<string> ComparedColumns { get; set; } = new List<string>();
    public Dictionary<string, int> ChangesByColumn { get; set; } = new Dictionary<string, int>();
    public List<Dictionary<string, string>> Added { get; set; } = new List<Dictionary<string, string>>();
    public List<Dictionary<string, string>> Removed { get; set; } = new List<Dictionary<string, string>>();
    public List<SnapshotChange> Changed { get; set; } = new List<SnapshotChange>();
    public bool Truncated { get; set; }
    public string? Message { get; set; }
}

public sealed class NearbyHit
{
    public string Guid { get; set; } = "";
    public double GapMm { get; set; }
    public bool Overlaps { get; set; }
    public Dictionary<string, string> Row { get; set; } = new Dictionary<string, string>();
}

public sealed class NearbyResult
{
    public string TargetGuid { get; set; } = "";
    public double DistanceMm { get; set; }
    public int Scanned { get; set; }
    public int WithoutBox { get; set; }
    public List<NearbyHit> Hits { get; set; } = new List<NearbyHit>();
    public bool Truncated { get; set; }
    public string? Message { get; set; }
}

public sealed class NumberingConflict
{
    /// <summary>The mark column the conflict was found on (partPos / assemblyPos).</summary>
    public string MarkColumn { get; set; } = "";
    public string Mark { get; set; } = "";
    public int Objects { get; set; }
    /// <summary>Column → distinct values found under this one mark.</summary>
    public Dictionary<string, List<string>> Varying { get; set; } = new Dictionary<string, List<string>>();
    public List<string> SampleGuids { get; set; } = new List<string>();
}

public sealed class NumberingConflictResult
{
    public string Path { get; set; } = "";
    public int Rows { get; set; }
    public int MarksChecked { get; set; }
    public int UnnumberedRows { get; set; }
    public List<string> ComparedColumns { get; set; } = new List<string>();
    public List<NumberingConflict> Conflicts { get; set; } = new List<NumberingConflict>();
    public bool Truncated { get; set; }
    public string? Message { get; set; }
}

public sealed class ReferenceMatch
{
    public string PartGuid { get; set; } = "";
    public string ReferenceKey { get; set; } = "";
    /// <summary>Overlap volume / smaller box volume (0..1).</summary>
    public double Overlap { get; set; }
    public Dictionary<string, string> Values { get; set; } = new Dictionary<string, string>();
}

public sealed class ReferenceMatchResult
{
    public int Parts { get; set; }
    public int ReferenceObjects { get; set; }
    public int Matched { get; set; }
    public int Ambiguous { get; set; }
    public string? OutputPath { get; set; }
    public List<ReferenceMatch> Sample { get; set; } = new List<ReferenceMatch>();
    public string? Message { get; set; }
}

/// <summary>
/// Analyses over exchange files written by the export tools (a "snapshot" of the model): summary,
/// filtered/projected pages, distinct values, a GUID-keyed diff of two snapshots, nearby objects by
/// solid boxes, numbering conflicts, and IFC reference ↔ part matching by box overlap. Everything
/// stays on disk and only small answers go back to the agent. Tekla-free and unit-tested.
/// </summary>
public static class SnapshotAnalysis
{
    public static readonly string[] SummaryColumns = { "type", "profile", "material", "class", "name", "assemblyPos" };

    public static SnapshotTable Load(string path, int maxErrors = 20)
    {
        var table = new SnapshotTable { Path = path };
        if (!DataFileReader.TryResolveFormat(null, path, out var format, out var error))
        {
            table.Errors.Add(error);
            return table;
        }
        var reader = new DataFileReader(format, "guid");
        var columns = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var text = new StreamReader(path))
        {
            foreach (var record in reader.Read(text))
            {
                if (record.Error != null && string.IsNullOrEmpty(record.Guid) && record.Values.Count == 0)
                {
                    table.BadRows++;
                    if (table.Errors.Count < maxErrors) table.Errors.Add("line " + record.LineNumber + ": " + record.Error);
                    continue;
                }
                var row = new SnapshotRow { Guid = record.Guid ?? "" };
                row.Values["guid"] = row.Guid;
                if (seen.Add("guid")) columns.Add("guid");
                foreach (var kv in record.Values)
                {
                    row.Values[kv.Key] = kv.Value;
                    if (seen.Add(kv.Key)) columns.Add(kv.Key);
                }
                table.Rows.Add(row);
            }
        }
        table.Columns = columns;
        return table;
    }

    public static SnapshotSummary Summarize(SnapshotTable table, int top = 10)
    {
        var summary = new SnapshotSummary
        {
            Path = table.Path,
            RowCount = table.Rows.Count,
            BadRows = table.BadRows,
            Columns = table.Columns.ToList(),
        };
        var hasWeight = table.Columns.Contains("weightKg", StringComparer.OrdinalIgnoreCase);
        foreach (var column in SummaryColumns.Where(c => table.Columns.Contains(c, StringComparer.OrdinalIgnoreCase)))
            summary.Top[column] = Distinct(table.Rows, column, hasWeight).Take(top).ToList();
        if (hasWeight) summary.TotalWeightKg = Math.Round(table.Rows.Sum(r => r.Number("weightKg") ?? 0), 2);
        if (table.Columns.Contains("lengthMm", StringComparer.OrdinalIgnoreCase))
            summary.TotalLengthMm = Math.Round(table.Rows.Sum(r => r.Number("lengthMm") ?? 0), 1);
        return summary;
    }

    public static IEnumerable<ValueCount> Distinct(IEnumerable<SnapshotRow> rows, string column, bool withWeight) =>
        rows.GroupBy(r => r.Get(column), StringComparer.Ordinal)
            .Select(g => new ValueCount
            {
                Value = g.Key,
                Count = g.Count(),
                WeightKg = withWeight ? Math.Round(g.Sum(r => r.Number("weightKg") ?? 0), 2) : (double?)null,
            })
            .OrderByDescending(v => v.Count)
            .ThenBy(v => v.Value, StringComparer.Ordinal);

    /// <summary>
    /// Rows matching every "column op value" condition (op: = != ~ (contains) &gt; &lt;), projected to
    /// <paramref name="fields"/> (all when empty), paged by offset; or the distinct values of
    /// <paramref name="distinctColumn"/> among the matches.
    /// </summary>
    public static SnapshotQueryResult Query(
        SnapshotTable table,
        IReadOnlyList<string> conditions,
        IReadOnlyList<string> fields,
        string? distinctColumn,
        int offset,
        int limit)
    {
        var result = new SnapshotQueryResult { Path = table.Path, Offset = Math.Max(0, offset) };
        var parsed = new List<Func<SnapshotRow, bool>>();
        foreach (var raw in conditions)
        {
            var predicate = ParseCondition(raw, out var error);
            if (predicate == null)
            {
                result.Message = error;
                return result;
            }
            parsed.Add(predicate);
        }
        var matches = table.Rows.Where(r => parsed.All(p => p(r))).ToList();
        result.MatchedRows = matches.Count;

        if (!string.IsNullOrWhiteSpace(distinctColumn))
        {
            var all = Distinct(matches, distinctColumn!.Trim(),
                table.Columns.Contains("weightKg", StringComparer.OrdinalIgnoreCase)).ToList();
            result.Distinct = all.Skip(result.Offset).Take(limit).ToList();
            result.Truncated = all.Count > result.Offset + limit;
            if (result.Truncated) result.NextOffset = result.Offset + limit;
            return result;
        }

        var page = matches.Skip(result.Offset).Take(limit);
        foreach (var row in page)
            result.Rows.Add(fields.Count == 0
                ? new Dictionary<string, string>(row.Values)
                : fields.ToDictionary(f => f, f => row.Get(f)));
        result.Truncated = matches.Count > result.Offset + limit;
        if (result.Truncated) result.NextOffset = result.Offset + limit;
        return result;
    }

    private static readonly string[] Operators = { "!=", ">=", "<=", "=", "~", ">", "<" };

    public static Func<SnapshotRow, bool>? ParseCondition(string raw, out string error)
    {
        error = "";
        var text = (raw ?? "").Trim();
        foreach (var op in Operators)
        {
            var at = text.IndexOf(op, StringComparison.Ordinal);
            if (at <= 0) continue;
            var column = text.Substring(0, at).Trim();
            var value = text.Substring(at + op.Length).Trim();
            switch (op)
            {
                case "=": return r => string.Equals(r.Get(column), value, StringComparison.OrdinalIgnoreCase);
                case "!=": return r => !string.Equals(r.Get(column), value, StringComparison.OrdinalIgnoreCase);
                case "~": return r => r.Get(column).IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            if (!double.TryParse(value.Replace(",", "."), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
            {
                error = "Condition '" + text + "': '" + op + "' needs a number.";
                return null;
            }
            switch (op)
            {
                case ">": return r => r.Number(column) is double v && v > number;
                case "<": return r => r.Number(column) is double v && v < number;
                case ">=": return r => r.Number(column) is double v && v >= number;
                default: return r => r.Number(column) is double v && v <= number;
            }
        }
        error = "Condition '" + text + "' is not 'column OP value' with OP one of = != ~ > < >= <=.";
        return null;
    }

    /// <summary>GUID-keyed diff of two snapshots over the columns both files share (or <paramref name="columns"/>).</summary>
    public static SnapshotDiffResult Diff(
        SnapshotTable older, SnapshotTable newer, IReadOnlyList<string> columns, double numericTolerance, int maxRows)
    {
        var result = new SnapshotDiffResult
        {
            OldPath = older.Path,
            NewPath = newer.Path,
            OldRows = older.Rows.Count,
            NewRows = newer.Rows.Count,
        };
        var shared = columns.Count > 0
            ? columns.ToList()
            : older.Columns.Where(c => newer.Columns.Contains(c, StringComparer.OrdinalIgnoreCase))
                .Where(c => !string.Equals(c, "guid", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(c, "id", StringComparison.OrdinalIgnoreCase))
                .ToList();
        result.ComparedColumns = shared;

        var oldByGuid = Index(older);
        var newByGuid = Index(newer);
        foreach (var kv in newByGuid)
        {
            if (!oldByGuid.TryGetValue(kv.Key, out var before))
            {
                result.AddedCount++;
                if (result.Added.Count < maxRows) result.Added.Add(Brief(kv.Value)); else result.Truncated = true;
                continue;
            }
            var change = new SnapshotChange { Guid = kv.Key };
            foreach (var column in shared)
            {
                var a = before.Get(column);
                var b = kv.Value.Get(column);
                if (SameValue(a, b, numericTolerance)) continue;
                change.Changes[column] = new[] { a, b };
                result.ChangesByColumn[column] = result.ChangesByColumn.TryGetValue(column, out var n) ? n + 1 : 1;
            }
            if (change.Changes.Count == 0) { result.UnchangedCount++; continue; }
            result.ChangedCount++;
            if (result.Changed.Count < maxRows) result.Changed.Add(change); else result.Truncated = true;
        }
        foreach (var kv in oldByGuid)
        {
            if (newByGuid.ContainsKey(kv.Key)) continue;
            result.RemovedCount++;
            if (result.Removed.Count < maxRows) result.Removed.Add(Brief(kv.Value)); else result.Truncated = true;
        }
        result.Message = result.AddedCount + " added, " + result.RemovedCount + " removed, " + result.ChangedCount +
                         " changed, " + result.UnchangedCount + " unchanged (by GUID)." +
                         (result.Truncated ? " Lists are capped at " + maxRows + " rows each; counts are complete." : "");
        return result;
    }

    private static bool SameValue(string a, string b, double tolerance)
    {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) &&
            double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            return Math.Abs(x - y) <= tolerance;
        return false;
    }

    private static Dictionary<string, SnapshotRow> Index(SnapshotTable table)
    {
        var map = new Dictionary<string, SnapshotRow>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in table.Rows)
            if (!string.IsNullOrEmpty(row.Guid)) map[row.Guid] = row;
        return map;
    }

    private static readonly string[] BriefColumns = { "guid", "type", "name", "profile", "material", "assemblyPos", "partPos" };

    private static Dictionary<string, string> Brief(SnapshotRow row) =>
        BriefColumns.Where(c => row.Values.ContainsKey(c)).ToDictionary(c => c, c => row.Get(c));

    /// <summary>Objects whose solid box is within <paramref name="distanceMm"/> of the target's box (box gap, not true distance).</summary>
    public static NearbyResult Nearby(SnapshotTable table, string targetGuid, double distanceMm, int maxHits)
    {
        var result = new NearbyResult { TargetGuid = targetGuid, DistanceMm = distanceMm };
        var target = table.Rows.FirstOrDefault(r => string.Equals(r.Guid, targetGuid, StringComparison.OrdinalIgnoreCase));
        if (target == null) { result.Message = "Target GUID not in the snapshot."; return result; }
        if (!target.TryGetBox(out var t))
        {
            result.Message = "The snapshot has no solid box for the target: export it with fields including 'solidAabb'.";
            return result;
        }
        var hits = new List<NearbyHit>();
        foreach (var row in table.Rows)
        {
            if (ReferenceEquals(row, target)) continue;
            result.Scanned++;
            if (!row.TryGetBox(out var b)) { result.WithoutBox++; continue; }
            var gap = BoxGap(t, b);
            if (gap > distanceMm) continue;
            hits.Add(new NearbyHit { Guid = row.Guid, GapMm = Math.Round(gap, 1), Overlaps = gap <= 0, Row = Brief(row) });
        }
        result.Hits = hits.OrderBy(h => h.GapMm).Take(maxHits).ToList();
        result.Truncated = hits.Count > maxHits;
        result.Message = hits.Count + " object(s) within " + distanceMm + " mm (box gap; 0 = boxes touch or overlap).";
        return result;
    }

    /// <summary>Distance between two AABBs (0 when they touch or overlap).</summary>
    public static double BoxGap(double[] a, double[] b)
    {
        double sum = 0;
        for (var i = 0; i < 3; i++)
        {
            var d = Math.Max(0, Math.Max(a[i] - b[i + 3], b[i] - a[i + 3]));
            sum += d * d;
        }
        return Math.Sqrt(sum);
    }

    /// <summary>Overlap volume / volume of the smaller box (0..1); flat boxes count by area.</summary>
    public static double BoxOverlap(double[] a, double[] b)
    {
        double inter = 1, va = 1, vb = 1;
        for (var i = 0; i < 3; i++)
        {
            var lo = Math.Max(a[i], b[i]);
            var hi = Math.Min(a[i + 3], b[i + 3]);
            var la = Math.Max(a[i + 3] - a[i], 1e-3);
            var lb = Math.Max(b[i + 3] - b[i], 1e-3);
            var li = hi - lo;
            if (li < -1e-6) return 0;
            inter *= Math.Max(li, 1e-3);
            va *= la;
            vb *= lb;
        }
        return Math.Min(1, inter / Math.Min(va, vb));
    }

    /// <summary>
    /// Same mark, different objects: groups rows by each mark column present (partPos/assemblyPos or
    /// the given ones) and reports marks whose rows disagree on profile/material/length/weight/name.
    /// </summary>
    public static NumberingConflictResult NumberingConflicts(
        SnapshotTable table, IReadOnlyList<string> markColumns, IReadOnlyList<string> compareColumns,
        double lengthToleranceMm, int maxConflicts)
    {
        var result = new NumberingConflictResult { Path = table.Path, Rows = table.Rows.Count };
        var marks = (markColumns.Count > 0 ? markColumns : new[] { "partPos", "assemblyPos" })
            .Where(c => table.Columns.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        if (marks.Count == 0)
        {
            result.Message = "The snapshot has no mark column. Export with fields including 'partPos' or 'assemblyPos' " +
                             "(e.g. attr:PART_POS) after numbering.";
            return result;
        }
        var compare = (compareColumns.Count > 0 ? compareColumns : new[] { "profile", "material", "lengthMm", "name" })
            .Where(c => table.Columns.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
        result.ComparedColumns = compare;
        foreach (var markColumn in marks)
        {
            foreach (var group in table.Rows.GroupBy(r => r.Get(markColumn).Trim(), StringComparer.OrdinalIgnoreCase))
            {
                if (group.Key.Length == 0 || group.Key == "?") { result.UnnumberedRows += group.Count(); continue; }
                result.MarksChecked++;
                if (group.Count() < 2) continue;
                var conflict = new NumberingConflict { MarkColumn = markColumn, Mark = group.Key, Objects = group.Count() };
                foreach (var column in compare)
                {
                    var values = group.Select(r => r.Get(column)).ToList();
                    List<string> distinct;
                    if (column.EndsWith("Mm", StringComparison.OrdinalIgnoreCase) || column.EndsWith("Kg", StringComparison.OrdinalIgnoreCase))
                    {
                        var numbers = group.Select(r => r.Number(column)).Where(v => v.HasValue).Select(v => v!.Value).ToList();
                        if (numbers.Count == 0 || numbers.Max() - numbers.Min() <= lengthToleranceMm) continue;
                        distinct = numbers.Distinct().OrderBy(v => v).Take(10)
                            .Select(v => v.ToString("0.##", CultureInfo.InvariantCulture)).ToList();
                    }
                    else
                    {
                        distinct = values.Distinct(StringComparer.Ordinal).Take(10).ToList();
                        if (distinct.Count <= 1) continue;
                    }
                    conflict.Varying[column] = distinct;
                }
                if (conflict.Varying.Count == 0) continue;
                conflict.SampleGuids = group.Select(r => r.Guid).Take(10).ToList();
                if (result.Conflicts.Count < maxConflicts) result.Conflicts.Add(conflict); else result.Truncated = true;
            }
        }
        result.Message = result.Conflicts.Count == 0
            ? "No conflicts: every mark groups objects that agree on " + string.Join(", ", compare) + "."
            : result.Conflicts.Count + (result.Truncated ? "+" : "") + " mark(s) group objects that differ. " +
              "Usually the numbering is out of date (renumber) or the numbering settings ignore the differing property.";
        return result;
    }

    /// <summary>
    /// Match model parts to IFC reference objects by solid-box overlap; each part takes the reference
    /// object it overlaps most (at least <paramref name="minOverlap"/>), and copies the reference columns
    /// named in <paramref name="copyColumns"/> as target names (source=target, or "source>target").
    /// </summary>
    public static (ReferenceMatchResult Result, List<ReferenceMatch> Matches) MatchReferences(
        SnapshotTable parts, SnapshotTable references, IReadOnlyList<string> copyColumns,
        string referenceKeyColumn, double minOverlap, int sample)
    {
        var result = new ReferenceMatchResult { Parts = parts.Rows.Count, ReferenceObjects = references.Rows.Count };
        var mapping = copyColumns.Select(c =>
        {
            var at = c.IndexOf('>');
            return at > 0 ? (Source: c.Substring(0, at).Trim(), Target: c.Substring(at + 1).Trim()) : (Source: c.Trim(), Target: c.Trim());
        }).Where(m => m.Source.Length > 0 && m.Target.Length > 0).ToList();

        var refs = new List<(SnapshotRow Row, double[] Box)>();
        foreach (var r in references.Rows)
            if (r.TryGetBox(out var box)) refs.Add((r, box));

        var matches = new List<ReferenceMatch>();
        foreach (var part in parts.Rows)
        {
            if (!part.TryGetBox(out var p)) continue;
            var scored = refs.Select(r => (r.Row, Score: BoxOverlap(p, r.Box)))
                .Where(x => x.Score >= minOverlap)
                .OrderByDescending(x => x.Score)
                .Take(2)
                .ToList();
            if (scored.Count == 0) continue;
            if (scored.Count == 2 && scored[1].Score >= scored[0].Score - 0.05) result.Ambiguous++;
            var best = scored[0];
            var match = new ReferenceMatch
            {
                PartGuid = part.Guid,
                ReferenceKey = best.Row.Get(referenceKeyColumn),
                Overlap = Math.Round(best.Score, 3),
            };
            foreach (var m in mapping)
            {
                var value = best.Row.Get(m.Source);
                if (value.Length > 0) match.Values[m.Target] = value;
            }
            matches.Add(match);
        }
        result.Matched = matches.Count;
        result.Sample = matches.Take(sample).ToList();
        result.Message = result.Matched + " of " + result.Parts + " part(s) matched a reference object" +
                         (result.Ambiguous > 0 ? "; " + result.Ambiguous + " had a near-tie (check them)." : ".") +
                         (refs.Count < references.Rows.Count ? " " + (references.Rows.Count - refs.Count) + " reference row(s) had no box." : "");
        return (result, matches);
    }

    /// <summary>
    /// Write matches as JSONL keyed by "guid" — the input format of tekla_set_udas_from_file.
    /// Returns the number of lines written.
    /// </summary>
    public static int WriteMatches(string path, IEnumerable<ReferenceMatch> matches)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var n = 0;
        var sb = new System.Text.StringBuilder(256);
        using (var w = new StreamWriter(path, false, new System.Text.UTF8Encoding(false)))
        {
            foreach (var m in matches)
            {
                if (m.Values.Count == 0) continue;
                sb.Clear();
                sb.Append('{');
                JsonText.AppendString(sb, "guid");
                sb.Append(':');
                JsonText.AppendString(sb, m.PartGuid);
                foreach (var kv in m.Values)
                {
                    sb.Append(',');
                    JsonText.AppendString(sb, kv.Key);
                    sb.Append(':');
                    JsonText.AppendString(sb, kv.Value);
                }
                sb.Append('}');
                w.WriteLine(sb.ToString());
                n++;
            }
        }
        return n;
    }
}
