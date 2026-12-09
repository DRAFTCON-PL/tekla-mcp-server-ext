using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TeklaMcp.Semantic;

/// <summary>Keyword tokenizer for BM25: folds case and diacritics, splits identifiers.</summary>
public static class TextAnalysis
{
    private static readonly HashSet<string> Stop = new HashSet<string>(StringComparer.Ordinal)
    {
        "the", "a", "an", "of", "to", "in", "is", "and", "or", "for", "on", "by", "with", "be", "as", "at",
        "this", "that", "it", "from", "get", "set", "value", "returns",
        "i", "w", "z", "na", "do", "jak", "co", "sie", "się", "jest", "oraz", "dla",
    };

    public static string Fold(string text)
    {
        var decomposed = (text ?? "").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(c == 'ł' ? 'l' : c == 'Ł' ? 'L' : c);
        }
        return sb.ToString();
    }

    /// <summary>Lower-case tokens; identifiers are also split at camelCase, '_' and digits.</summary>
    public static List<string> Tokenize(string text)
    {
        var result = new List<string>();
        var folded = Fold(text);
        var word = new StringBuilder();
        void Flush()
        {
            if (word.Length == 0) return;
            var w = word.ToString();
            word.Clear();
            var lower = w.ToLowerInvariant();
            if (lower.Length >= 2 && !Stop.Contains(lower)) result.Add(lower);
            var parts = SplitIdentifier(w);
            if (parts.Count > 1)
                foreach (var p in parts)
                {
                    var lp = p.ToLowerInvariant();
                    if (lp.Length >= 2 && !Stop.Contains(lp)) result.Add(lp);
                }
        }
        foreach (var c in folded)
        {
            if (char.IsLetterOrDigit(c) || c == '_') word.Append(c);
            else Flush();
        }
        Flush();
        return result;
    }

    public static List<string> SplitIdentifier(string w)
    {
        var parts = new List<string>();
        var cur = new StringBuilder();
        for (var i = 0; i < w.Length; i++)
        {
            var c = w[i];
            if (c == '_')
            {
                if (cur.Length > 0) { parts.Add(cur.ToString()); cur.Clear(); }
                continue;
            }
            if (cur.Length > 0)
            {
                var prev = cur[cur.Length - 1];
                var boundary =
                    (char.IsUpper(c) && char.IsLower(prev)) ||
                    (char.IsDigit(c) != char.IsDigit(prev)) ||
                    (char.IsUpper(c) && char.IsUpper(prev) && i + 1 < w.Length && char.IsLower(w[i + 1]));
                if (boundary) { parts.Add(cur.ToString()); cur.Clear(); }
            }
            cur.Append(c);
        }
        if (cur.Length > 0) parts.Add(cur.ToString());
        return parts;
    }
}
