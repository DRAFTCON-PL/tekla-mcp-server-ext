using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace TeklaMcp.Semantic;

/// <summary>Builds search documents from local Tekla sources. Nothing is downloaded or shipped.</summary>
public static class Corpora
{
    /// <summary>
    /// The generated API reference (one Markdown page per type, see ApiReferenceGenerator): one
    /// document per type (summary, base type) and one per member line ("- `signature` — summary").
    /// </summary>
    public static List<SearchDocument> LoadApiReference(string directory)
    {
        var docs = new List<SearchDocument>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.md").OrderBy(f => f, StringComparer.Ordinal))
        {
            var type = Path.GetFileNameWithoutExtension(file);
            if (type.Equals("INDEX", StringComparison.OrdinalIgnoreCase) || IsInternalType(type)) continue;
            var shortName = type.Substring(type.LastIndexOf('.') + 1);
            string[] lines;
            try { lines = File.ReadAllLines(file); } catch { continue; }

            var summary = new StringBuilder();
            var section = "";
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.StartsWith("# ", StringComparison.Ordinal)) continue;
                if (line.StartsWith("## ", StringComparison.Ordinal)) { section = line.Substring(3).Trim(); continue; }
                if (line.StartsWith("- ", StringComparison.Ordinal) && section.Length > 0)
                {
                    var body = line.Substring(2);
                    var signature = body;
                    var description = "";
                    var dash = body.IndexOf(" — ", StringComparison.Ordinal);
                    if (dash > 0) { signature = body.Substring(0, dash); description = body.Substring(dash + 3); }
                    signature = signature.Trim('`', ' ');
                    var member = MemberName(signature, section);
                    docs.Add(new SearchDocument
                    {
                        Id = type + "#" + signature,
                        Kind = "api_member",
                        Title = shortName + "." + member,
                        Text = type + " " + Singular(section) + ": " + signature + (description.Length > 0 ? " — " + description : ""),
                        Meta = { ["type"] = type, ["section"] = section, ["line"] = line.Length > 300 ? line.Substring(0, 300) + "…" : line },
                    });
                    continue;
                }
                if (section.Length == 0 && line.Length > 0 && summary.Length < 600)
                    summary.Append(line.Replace("**", "").Replace("`", "")).Append(' ');
            }
            docs.Add(new SearchDocument
            {
                Id = type,
                Kind = "api_type",
                Title = type,
                Text = type + " (" + string.Join(" ", TextAnalysis.SplitIdentifier(shortName)) + "): " + summary.ToString().Trim(),
                Meta = { ["type"] = type },
            });
        }
        return docs;
    }

    /// <summary>
    /// Internal/interop types (…Internal…, dotXxx_t structs) are not meant for scripts and only add
    /// noise to meaning-based ranking; the keyword search still finds them.
    /// </summary>
    public static bool IsInternalType(string fullName)
    {
        if (fullName.IndexOf("Internal", StringComparison.Ordinal) >= 0) return true;
        var shortName = fullName.Substring(fullName.LastIndexOf('.') + 1);
        return shortName.StartsWith("dot", StringComparison.Ordinal) && shortName.EndsWith("_t", StringComparison.Ordinal);
    }

    private static string Singular(string section) =>
        section.EndsWith("ies", StringComparison.Ordinal) ? section.Substring(0, section.Length - 3) + "y"
        : section.EndsWith("s", StringComparison.Ordinal) ? section.Substring(0, section.Length - 1) : section;

    private static string MemberName(string signature, string section)
    {
        var paren = signature.IndexOf('(');
        var head = paren > 0 ? signature.Substring(0, paren) : signature;
        var brace = head.IndexOf('{');
        if (brace > 0) head = head.Substring(0, brace);
        var eq = head.IndexOf(" = ", StringComparison.Ordinal);
        if (eq > 0) head = head.Substring(0, eq);
        var parts = head.Trim().Split(' ');
        return parts.Length == 0 ? signature : parts[parts.Length - 1];
    }

    private static readonly Regex AttributeName = new Regex(@"^[A-Z][A-Z0-9_.\-]{1,79}$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Content attribute definition files (contentattributes_global.lst, contentattributes_userdefined.lst
    /// and the like). The parser is lenient: a definition line starts with an UPPER-CASE attribute name,
    /// optionally followed by its value type and a quoted label key; comments (//, #, *) are skipped.
    /// </summary>
    public static List<SearchDocument> LoadAttributeFiles(IEnumerable<string> files)
    {
        var docs = new Dictionary<string, SearchDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string[] lines;
            try { lines = File.ReadAllLines(file, Encoding.Default); } catch { continue; }
            var source = Path.GetFileName(file);
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal) || line[0] == '#' || line[0] == '*' || line[0] == ';')
                    continue;
                var tokens = SplitQuoted(line);
                if (tokens.Count == 0 || !AttributeName.IsMatch(tokens[0])) continue;
                var name = tokens[0];
                if (docs.ContainsKey(name)) continue;
                var valueType = tokens.Count > 1 && !tokens[1].StartsWith("\"", StringComparison.Ordinal) && IsWord(tokens[1]) ? tokens[1] : "";
                var labelKey = tokens.Skip(1).FirstOrDefault(t => t.StartsWith("\"", StringComparison.Ordinal))?.Trim('"') ?? "";
                var label = HumanizeLabel(labelKey);
                docs[name] = new SearchDocument
                {
                    Id = "attr:" + name,
                    Kind = "attribute",
                    Title = name,
                    Text = name + " (" + string.Join(" ", TextAnalysis.SplitIdentifier(name)).ToLowerInvariant() + ")" +
                           (label.Length > 0 ? ": " + label : "") + (valueType.Length > 0 ? " [" + valueType + "]" : "") +
                           " — report/template attribute",
                    Meta = { ["valueType"] = valueType, ["label"] = label, ["source"] = source },
                };
            }
        }
        return docs.Values.ToList();
    }

    /// <summary>"albl_Assembly_position" → "Assembly position".</summary>
    public static string HumanizeLabel(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        var k = key.Trim();
        foreach (var prefix in new[] { "albl_", "j_", "lbl_", "label_" })
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { k = k.Substring(prefix.Length); break; }
        return k.Replace('_', ' ').Trim();
    }

    private static bool IsWord(string s) => s.Length > 0 && s.All(c => char.IsLetter(c) || c == '_');

    private static List<string> SplitQuoted(string line)
    {
        var tokens = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var c in line)
        {
            if (c == '"') { quoted = !quoted; sb.Append(c); continue; }
            if (!quoted && (c == ' ' || c == '\t'))
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            sb.Append(c);
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    /// <summary>Find attribute definition files (*contentattributes*.lst) in the given folders (not recursive below depth 4).</summary>
    public static List<string> FindAttributeFiles(IEnumerable<string> folders, int maxDepth = 4)
    {
        var found = new List<string>();
        foreach (var folder in folders.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase))
            Walk(folder.Trim(), 0, maxDepth, found);
        return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void Walk(string folder, int depth, int maxDepth, List<string> found)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            found.AddRange(Directory.EnumerateFiles(folder, "*contentattributes*.lst"));
            if (depth >= maxDepth || found.Count > 200) return;
            foreach (var sub in Directory.EnumerateDirectories(folder)) Walk(sub, depth + 1, maxDepth, found);
        }
        catch { /* unreadable folder */ }
    }
}
