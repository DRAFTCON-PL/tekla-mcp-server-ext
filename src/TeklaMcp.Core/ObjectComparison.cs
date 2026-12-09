using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core;

/// <summary>One field that is not the same on every compared object.</summary>
public sealed class ComparisonDifference
{
    /// <summary>property / uda / details.</summary>
    public string Section { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>GUID → value ("" = not set on that object).</summary>
    public Dictionary<string, string> Values { get; set; } = new Dictionary<string, string>();
}

public sealed class ObjectComparisonResult
{
    public List<string> Guids { get; set; } = new List<string>();
    public List<string> NotFound { get; set; } = new List<string>();
    public int PropertiesCompared { get; set; }
    public int UdasCompared { get; set; }
    public int DetailsCompared { get; set; }
    public bool Identical { get; set; }
    public List<ComparisonDifference> Differences { get; set; } = new List<ComparisonDifference>();
    /// <summary>Detail lines present on some objects only: GUID → lines only that object has.</summary>
    public Dictionary<string, List<string>> DetailsOnlyOn { get; set; } = new Dictionary<string, List<string>>();
    public string? Message { get; set; }
}

/// <summary>
/// Field-by-field diff of <see cref="ObjectSignature"/>s — "why did these two parts get different
/// numbers?". Only differences are returned. Pure logic, shared by both backends and unit-tested.
/// </summary>
public static class ObjectComparison
{
    /// <summary>Properties that are expected to differ between copies and never explain a number.</summary>
    public static readonly ISet<string> Identity = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "GUID", "ID", "IDENTIFIER", "MCP_ORIGIN",
    };

    public static ObjectComparisonResult Compare(IReadOnlyList<ObjectSignature> signatures, bool includeIdentity = false)
    {
        var result = new ObjectComparisonResult();
        var found = new List<ObjectSignature>();
        foreach (var s in signatures)
        {
            result.Guids.Add(s.Guid);
            if (s.Found) found.Add(s); else result.NotFound.Add(s.Guid);
        }
        if (found.Count < 2)
        {
            result.Message = "Need at least two existing objects to compare (found " + found.Count + ").";
            return result;
        }

        result.PropertiesCompared = DiffSection(found, "property", s => s.Properties, includeIdentity, result.Differences);
        result.UdasCompared = DiffSection(found, "uda", s => s.Udas, includeIdentity, result.Differences);

        // Details are multisets of text lines: compare counts per line.
        var allLines = new HashSet<string>(found.SelectMany(s => s.Details), StringComparer.Ordinal);
        result.DetailsCompared = allLines.Count;
        foreach (var line in allLines.OrderBy(l => l, StringComparer.Ordinal))
        {
            var counts = found.ToDictionary(s => s.Guid, s => s.Details.Count(d => d == line));
            if (counts.Values.Distinct().Count() <= 1) continue;
            result.Differences.Add(new ComparisonDifference
            {
                Section = "details",
                Name = line,
                Values = counts.ToDictionary(kv => kv.Key, kv => kv.Value + "x"),
            });
            foreach (var kv in counts.Where(kv => kv.Value > 0 && counts.Values.Min() == 0))
            {
                if (!result.DetailsOnlyOn.TryGetValue(kv.Key, out var list))
                    result.DetailsOnlyOn[kv.Key] = list = new List<string>();
                list.Add(line);
            }
        }

        result.Identical = result.Differences.Count == 0;
        result.Message = result.Identical
            ? "No differences in " + result.PropertiesCompared + " properties, " + result.UdasCompared +
              " UDAs and " + result.DetailsCompared + " detail lines. Different numbers then come from geometry " +
              "not covered here (e.g. hole positions) or from numbering settings — check with tekla_get_part_solid."
            : result.Differences.Count + " difference(s).";
        return result;
    }

    private static int DiffSection(
        List<ObjectSignature> found,
        string section,
        Func<ObjectSignature, Dictionary<string, string>> pick,
        bool includeIdentity,
        List<ComparisonDifference> output)
    {
        var names = new SortedSet<string>(found.SelectMany(s => pick(s).Keys), StringComparer.OrdinalIgnoreCase);
        var compared = 0;
        foreach (var name in names)
        {
            if (!includeIdentity && Identity.Contains(name)) continue;
            compared++;
            var values = found.ToDictionary(s => s.Guid, s => pick(s).TryGetValue(name, out var v) ? v ?? "" : "");
            if (values.Values.Distinct(StringComparer.Ordinal).Count() <= 1) continue;
            output.Add(new ComparisonDifference { Section = section, Name = name, Values = values });
        }
        return compared;
    }
}
