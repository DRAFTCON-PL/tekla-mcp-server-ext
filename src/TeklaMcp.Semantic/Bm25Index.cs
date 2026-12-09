using System;
using System.Collections.Generic;
using System.Linq;

namespace TeklaMcp.Semantic;

/// <summary>Okapi BM25 over <see cref="SearchDocument.Title"/> (weighted ×2) and <see cref="SearchDocument.Text"/>.</summary>
public sealed class Bm25Index
{
    private const double K1 = 1.2;
    private const double B = 0.75;
    private readonly Dictionary<string, List<(int Doc, int Tf)>> _postings = new Dictionary<string, List<(int, int)>>(StringComparer.Ordinal);
    private readonly int[] _lengths;
    private readonly double _avgLength;

    public IReadOnlyList<SearchDocument> Documents { get; }

    public Bm25Index(IReadOnlyList<SearchDocument> documents)
    {
        Documents = documents;
        _lengths = new int[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            var tokens = TextAnalysis.Tokenize(documents[i].Title);
            tokens.AddRange(tokens.ToList());
            tokens.AddRange(TextAnalysis.Tokenize(documents[i].Text));
            _lengths[i] = tokens.Count;
            foreach (var g in tokens.GroupBy(t => t))
            {
                if (!_postings.TryGetValue(g.Key, out var list)) _postings[g.Key] = list = new List<(int, int)>();
                list.Add((i, g.Count()));
            }
        }
        _avgLength = documents.Count == 0 ? 1 : Math.Max(1, _lengths.Average());
    }

    /// <summary>Best documents for the query, (index, score), best first.</summary>
    public List<(int Doc, double Score)> Search(string query, int limit, Func<SearchDocument, bool>? filter = null)
    {
        var scores = new Dictionary<int, double>();
        var n = Documents.Count;
        foreach (var term in TextAnalysis.Tokenize(query).Distinct())
        {
            if (!_postings.TryGetValue(term, out var list)) continue;
            var idf = Math.Log(1 + (n - list.Count + 0.5) / (list.Count + 0.5));
            foreach (var (doc, tf) in list)
            {
                var norm = tf * (K1 + 1) / (tf + K1 * (1 - B + B * _lengths[doc] / _avgLength));
                scores.TryGetValue(doc, out var s);
                scores[doc] = s + idf * norm;
            }
        }
        return scores
            .Where(kv => filter == null || filter(Documents[kv.Key]))
            .OrderByDescending(kv => kv.Value)
            .Take(limit)
            .Select(kv => (kv.Key, kv.Value))
            .ToList();
    }
}
