using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace TeklaMcp.Semantic;

/// <summary>
/// SentencePiece-Unigram tokenizer read from a Hugging Face <c>tokenizer.json</c> (XLM-RoBERTa
/// family, e.g. multilingual-e5-small). Normalization is approximated by NFKC + whitespace collapse
/// (the "Precompiled" charsmap is mostly NFKC); pre-tokenization is Metaspace ("▁" + word); the
/// segmentation is the exact Viterbi over piece log-probabilities. Ids come from the vocab order,
/// so they already include the special tokens (&lt;s&gt;=0, &lt;pad&gt;=1, &lt;/s&gt;=2, &lt;unk&gt;=3 for XLM-R).
/// </summary>
public sealed class UnigramTokenizer
{
    private const char Space = '▁';
    private readonly Dictionary<string, (int Id, double Score)> _pieces;
    private readonly int _maxPieceLength;
    private readonly double _unkScore;

    public int BosId { get; }
    public int EosId { get; }
    public int PadId { get; }
    public int UnkId { get; }
    public int VocabSize => _pieces.Count;

    private UnigramTokenizer(Dictionary<string, (int, double)> pieces, int maxLen, double minScore, int bos, int eos, int pad, int unk)
    {
        _pieces = pieces;
        _maxPieceLength = maxLen;
        _unkScore = minScore - 10.0;
        BosId = bos; EosId = eos; PadId = pad; UnkId = unk;
    }

    public static UnigramTokenizer Load(string tokenizerJsonPath)
    {
        using var stream = File.OpenRead(tokenizerJsonPath);
        using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 256 });
        var model = doc.RootElement.GetProperty("model");
        if (model.TryGetProperty("type", out var type) && type.GetString() != "Unigram")
            throw new InvalidDataException("tokenizer.json is not a Unigram model (type " + type.GetString() + ").");
        var vocab = model.GetProperty("vocab");
        var pieces = new Dictionary<string, (int, double)>(vocab.GetArrayLength(), StringComparer.Ordinal);
        var maxLen = 1;
        var minScore = 0.0;
        var id = 0;
        foreach (var entry in vocab.EnumerateArray())
        {
            var piece = entry[0].GetString() ?? "";
            var score = entry[1].GetDouble();
            if (!pieces.ContainsKey(piece)) pieces[piece] = (id, score);
            if (piece.Length > maxLen) maxLen = piece.Length;
            if (score < minScore) minScore = score;
            id++;
        }
        var unk = model.TryGetProperty("unk_id", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt32() : 3;
        int Find(string token, int fallback) => pieces.TryGetValue(token, out var p) ? p.Item1 : fallback;
        return new UnigramTokenizer(pieces, Math.Min(maxLen, 64), minScore,
            Find("<s>", 0), Find("</s>", 2), Find("<pad>", 1), unk);
    }

    /// <summary>Token ids with &lt;s&gt; … &lt;/s&gt;, truncated to <paramref name="maxTokens"/>.</summary>
    public List<long> Encode(string text, int maxTokens)
    {
        var ids = new List<long> { BosId };
        var normalized = Normalize(text);
        foreach (var word in normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var pieceId in Segment(Space + word))
            {
                if (ids.Count >= maxTokens - 1) break;
                ids.Add(pieceId);
            }
            if (ids.Count >= maxTokens - 1) break;
        }
        ids.Add(EosId);
        return ids;
    }

    public static string Normalize(string text)
    {
        var s = (text ?? "").Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(s.Length);
        var lastSpace = true;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                if (!lastSpace) sb.Append(' ');
                lastSpace = true;
            }
            else
            {
                sb.Append(c);
                lastSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private List<int> Segment(string word)
    {
        var n = word.Length;
        var best = new double[n + 1];
        var from = new int[n + 1];
        var pieceAt = new int[n + 1];
        for (var i = 1; i <= n; i++) best[i] = double.NegativeInfinity;
        for (var end = 1; end <= n; end++)
        {
            var startMin = Math.Max(0, end - _maxPieceLength);
            for (var start = end - 1; start >= startMin; start--)
            {
                if (double.IsNegativeInfinity(best[start])) continue;
                if (!_pieces.TryGetValue(word.Substring(start, end - start), out var p)) continue;
                var score = best[start] + p.Score;
                if (score > best[end]) { best[end] = score; from[end] = start; pieceAt[end] = p.Id; }
            }
            // A character no piece covers becomes <unk> (one code unit; surrogate pairs stay together).
            if (double.IsNegativeInfinity(best[end]))
            {
                var start = end - 1;
                if (start > 0 && char.IsLowSurrogate(word[start]) && char.IsHighSurrogate(word[start - 1]) &&
                    !double.IsNegativeInfinity(best[start - 1])) start--;
                if (!double.IsNegativeInfinity(best[start]))
                {
                    best[end] = best[start] + _unkScore;
                    from[end] = start;
                    pieceAt[end] = UnkId;
                }
            }
        }
        var result = new List<int>();
        if (double.IsNegativeInfinity(best[n])) { result.Add(UnkId); return result; }
        for (var pos = n; pos > 0; pos = from[pos]) result.Add(pieceAt[pos]);
        result.Reverse();
        // Fuse consecutive <unk> like the Hugging Face implementation (fuse_unk).
        var fused = new List<int>(result.Count);
        foreach (var id in result)
            if (!(id == UnkId && fused.Count > 0 && fused[fused.Count - 1] == UnkId)) fused.Add(id);
        return fused;
    }
}
