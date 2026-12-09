using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Core;

/// <summary>
/// Backend-agnostic half of <see cref="ITeklaModelService.ValidateCatalogNames"/>: given the
/// catalog contents (library profile names, parametric prefixes, material names) decide whether a
/// requested name exists and suggest close names when it does not. Both backends feed it the
/// same way, so the matching rules are unit-tested here once.
/// </summary>
public static class CatalogValidation
{
    public const int MaxSuggestions = 5;

    public static CatalogCheckResult Check(
        IReadOnlyList<string> profiles,
        IReadOnlyList<string> materials,
        IReadOnlyCollection<string> libraryProfiles,
        IReadOnlyCollection<string> parametricPrefixes,
        IReadOnlyCollection<string> catalogMaterials)
    {
        var result = new CatalogCheckResult
        {
            ProfilesInCatalog = libraryProfiles.Count,
            ParametricPrefixes = parametricPrefixes.Count,
            MaterialsInCatalog = catalogMaterials.Count,
        };

        var libraryExact = new HashSet<string>(libraryProfiles, StringComparer.Ordinal);
        var libraryByUpper = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in libraryProfiles)
            if (!libraryByUpper.ContainsKey(name)) libraryByUpper[name] = name;
        // Longest prefix first: "RHS" must win over "R" for "RHS200*100*8".
        var prefixes = parametricPrefixes
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(p => p.Length)
            .ToList();

        foreach (var raw in Distinct(profiles))
        {
            var item = new CatalogCheckItem { Kind = "profile", Name = raw };
            if (libraryExact.Contains(raw))
            {
                item.Found = true;
                item.Match = "library";
            }
            else if (libraryByUpper.TryGetValue(raw, out var spelled))
            {
                // Tekla profile names are case-sensitive in the catalog; insertion with a wrong case
                // gives a default profile, so this is reported as found WITH the catalog spelling.
                item.Found = true;
                item.Match = "library";
                item.CatalogName = spelled;
                item.Note = "Different letter case than the catalog — use '" + spelled + "'.";
            }
            else
            {
                var prefix = ParametricPrefixOf(raw, prefixes);
                if (prefix != null)
                {
                    item.Found = true;
                    item.Match = "parametric";
                    item.CatalogName = prefix;
                    item.Note = "Parametric profile '" + prefix + "': the prefix exists; dimensions are not validated.";
                }
                else
                {
                    item.Suggestions = Suggest(raw, libraryProfiles, MaxSuggestions);
                    item.Note = libraryProfiles.Count == 0
                        ? "The profile catalog could not be read, so the name could not be checked."
                        : "Not in the profile catalog of the open model.";
                }
            }
            result.Items.Add(item);
        }

        var materialExact = new HashSet<string>(catalogMaterials, StringComparer.Ordinal);
        var materialByUpper = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in catalogMaterials)
            if (!materialByUpper.ContainsKey(name)) materialByUpper[name] = name;

        foreach (var raw in Distinct(materials))
        {
            var item = new CatalogCheckItem { Kind = "material", Name = raw };
            if (materialExact.Contains(raw))
            {
                item.Found = true;
                item.Match = "material";
            }
            else if (materialByUpper.TryGetValue(raw, out var spelled))
            {
                item.Found = true;
                item.Match = "material";
                item.CatalogName = spelled;
                item.Note = "Different letter case than the catalog — use '" + spelled + "'.";
            }
            else
            {
                item.Suggestions = Suggest(raw, catalogMaterials, MaxSuggestions);
                item.Note = catalogMaterials.Count == 0
                    ? "The material catalog could not be read, so the name could not be checked."
                    : "Not in the material catalog of the open model.";
            }
            result.Items.Add(item);
        }

        result.AllFound = result.Items.All(i => i.Found);
        var missing = result.Items.Where(i => !i.Found).Select(i => i.Kind + " '" + i.Name + "'").ToList();
        result.Message = result.Items.Count == 0
            ? "Nothing to check: pass profiles and/or materials."
            : missing.Count == 0
                ? "All " + result.Items.Count + " name(s) exist in the catalogs."
                : "Unknown: " + string.Join(", ", missing) + ". See suggestions.";
        return result;
    }

    /// <summary>
    /// The parametric prefix a profile string uses: the prefix followed by a digit (PL10*200, D60,
    /// RHS200*100*8, HEA? — no: HEA300 is a library name). Null when none fits.
    /// </summary>
    public static string? ParametricPrefixOf(string name, IReadOnlyList<string> prefixesLongestFirst)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        foreach (var prefix in prefixesLongestFirst)
        {
            if (name.Length <= prefix.Length) continue;
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var next = name[prefix.Length];
            if (char.IsDigit(next) || next == '.') return prefix;
        }
        return null;
    }

    /// <summary>Closest catalog names: same-start names first, then by edit distance on the upper-cased text.</summary>
    public static List<string> Suggest(string name, IEnumerable<string> catalog, int max)
    {
        var key = Normalize(name);
        if (key.Length == 0) return new List<string>();
        return catalog
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => new { Name = c, Key = Normalize(c) })
            .Select(c => new
            {
                c.Name,
                Score = Levenshtein(key, c.Key) - (c.Key.StartsWith(key.Substring(0, Math.Min(3, key.Length)), StringComparison.Ordinal) ? 2 : 0),
            })
            .Where(c => c.Score <= Math.Max(3, key.Length / 2))
            .OrderBy(c => c.Score)
            .ThenBy(c => c.Name, StringComparer.Ordinal)
            .Select(c => c.Name)
            .Distinct()
            .Take(max)
            .ToList();
    }

    private static string Normalize(string s) =>
        new string((s ?? "").ToUpperInvariant().Where(ch => !char.IsWhiteSpace(ch) && ch != '-' && ch != '_').ToArray());

    public static int Levenshtein(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) previous[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }
            var swap = previous; previous = current; current = swap;
        }
        return previous[b.Length];
    }

    private static IEnumerable<string> Distinct(IReadOnlyList<string>? names) =>
        (names ?? Array.Empty<string>())
            .Select(n => (n ?? "").Trim())
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal);
}
