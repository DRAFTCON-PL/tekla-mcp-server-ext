using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TeklaMcp.Semantic;

/// <summary>
/// One corpus: BM25 immediately, dense vectors computed in the background (and cached on disk),
/// then hybrid retrieval by reciprocal-rank fusion of the keyword and the vector ranking.
/// </summary>
public sealed class HybridIndex
{
    private const int Rrf = 60;
    private const int BatchSize = 32;
    private readonly object _gate = new object();
    private float[]? _vectors;           // documents × dimension, L2-normalized
    private int _dimension;
    private int _embedded;

    public string Name { get; }
    public string CorpusKey { get; }
    public IReadOnlyList<SearchDocument> Documents { get; }
    public Bm25Index Keyword { get; }
    public string State { get; private set; } = "keyword_only";
    public string? Error { get; private set; }
    public int Embedded => _embedded;
    public bool VectorsReady => _vectors != null && State == "ready";

    public HybridIndex(string name, IReadOnlyList<SearchDocument> documents)
    {
        Name = name;
        Documents = documents;
        Keyword = new Bm25Index(documents);
        CorpusKey = Hash(string.Join("\n", documents.Select(d => d.Id + "\t" + d.Text)));
    }

    /// <summary>Start (once) computing the vectors with <paramref name="embedder"/>; uses the disk cache when it matches.</summary>
    public void StartEmbedding(Func<OnnxEmbedder> embedder, string cacheFolder)
    {
        lock (_gate)
        {
            if (State == "building" || State == "ready") return;
            State = "building";
            Error = null;
        }
        Task.Run(() =>
        {
            try
            {
                var e = embedder();
                var cache = Path.Combine(cacheFolder, Name + "-" + Hash(CorpusKey + "|" + e.ModelId).Substring(0, 16) + ".vec");
                if (TryReadCache(cache, Documents.Count, out var cached, out var dim))
                {
                    Publish(cached, dim);
                    return;
                }
                var vectors = new float[Documents.Count * e.Dimension];
                for (var start = 0; start < Documents.Count; start += BatchSize)
                {
                    var batch = Documents.Skip(start).Take(BatchSize).Select(d => d.Text).ToList();
                    var embedded = e.Embed(batch, isQuery: false);
                    for (var i = 0; i < embedded.Length; i++)
                        Array.Copy(embedded[i], 0, vectors, (start + i) * e.Dimension, e.Dimension);
                    Interlocked.Exchange(ref _embedded, Math.Min(Documents.Count, start + batch.Count));
                }
                WriteCache(cache, vectors, Documents.Count, e.Dimension);
                Publish(vectors, e.Dimension);
            }
            catch (Exception ex)
            {
                lock (_gate) { State = "failed"; Error = ex.GetType().Name + ": " + ex.Message; }
                Console.Error.WriteLine("[semantic] " + Name + " embedding failed: " + ex);
            }
        });
    }

    private void Publish(float[] vectors, int dimension)
    {
        lock (_gate)
        {
            _vectors = vectors;
            _dimension = dimension;
            _embedded = Documents.Count;
            State = "ready";
        }
        Console.Error.WriteLine($"[semantic] {Name}: {Documents.Count} documents embedded ({dimension} dims)");
    }

    /// <summary>Hybrid search when vectors are ready and <paramref name="queryVector"/> is given, else BM25.</summary>
    public List<SearchHit> Search(string query, float[]? queryVector, int limit, Func<SearchDocument, bool>? filter = null)
    {
        const int depth = 200;
        var keyword = Keyword.Search(query, depth, filter);
        var hits = new Dictionary<int, SearchHit>();
        for (var r = 0; r < keyword.Count; r++)
            hits[keyword[r].Doc] = new SearchHit { Document = Documents[keyword[r].Doc], Score = 1.0 / (Rrf + r + 1), KeywordRank = r + 1 };

        float[]? vectors;
        int dim;
        lock (_gate) { vectors = State == "ready" ? _vectors : null; dim = _dimension; }
        if (vectors != null && queryVector != null && queryVector.Length == dim)
        {
            var scored = new List<(int Doc, float Score)>(Documents.Count);
            for (var d = 0; d < Documents.Count; d++)
            {
                if (filter != null && !filter(Documents[d])) continue;
                float dot = 0;
                var offset = d * dim;
                for (var k = 0; k < dim; k++) dot += vectors[offset + k] * queryVector[k];
                scored.Add((d, dot));
            }
            var top = scored.OrderByDescending(s => s.Score).Take(depth).ToList();
            for (var r = 0; r < top.Count; r++)
            {
                if (!hits.TryGetValue(top[r].Doc, out var hit))
                    hits[top[r].Doc] = hit = new SearchHit { Document = Documents[top[r].Doc] };
                hit.Score += VectorWeight(query) / (Rrf + r + 1);
                hit.SemanticRank = r + 1;
            }
        }
        else
        {
            // Keyword only: report the BM25 score itself, more telling than 1/(60+rank).
            foreach (var (doc, score) in keyword) hits[doc].Score = score;
        }
        return hits.Values.OrderByDescending(h => h.Score).Take(Math.Max(1, limit)).ToList();
    }

    /// <summary>
    /// Keywords match English identifiers; for a question in another language (Polish diacritics or
    /// common Polish function words) the vector ranking is trusted three times more.
    /// </summary>
    public static double VectorWeight(string query)
    {
        var q = (query ?? "").ToLowerInvariant();
        if (q.Any(c => c > 127 && char.IsLetter(c))) return 3.0;
        var words = q.Split(new[] { ' ', ',', '?', '.' }, StringSplitOptions.RemoveEmptyEntries);
        var polish = new HashSet<string> { "jak", "jest", "sie", "oraz", "dla", "ktory", "ktora", "obiekty", "obiektu", "modelu", "zestawu", "zespolu", "na", "do", "w", "z" };
        return words.Count(w => polish.Contains(w)) >= 1 ? 3.0 : 1.0;
    }

    private static string Hash(string text)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
    }

    private const int Magic = 0x564D4354; // "TCMV"

    private static bool TryReadCache(string path, int count, out float[] vectors, out int dimension)
    {
        vectors = Array.Empty<float>();
        dimension = 0;
        try
        {
            if (!File.Exists(path)) return false;
            using var reader = new BinaryReader(File.OpenRead(path));
            if (reader.ReadInt32() != Magic || reader.ReadInt32() != count) return false;
            dimension = reader.ReadInt32();
            if (dimension <= 0 || dimension > 4096) return false;
            var bytes = reader.ReadBytes(count * dimension * 4);
            if (bytes.Length != count * dimension * 4) return false;
            vectors = new float[count * dimension];
            Buffer.BlockCopy(bytes, 0, vectors, 0, bytes.Length);
            return true;
        }
        catch { return false; }
    }

    private static void WriteCache(string path, float[] vectors, int count, int dimension)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            using (var writer = new BinaryWriter(File.Create(temp)))
            {
                writer.Write(Magic);
                writer.Write(count);
                writer.Write(dimension);
                var bytes = new byte[vectors.Length * 4];
                Buffer.BlockCopy(vectors, 0, bytes, 0, bytes.Length);
                writer.Write(bytes);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }
        catch (Exception ex) { Console.Error.WriteLine("[semantic] cache write failed: " + ex.Message); }
    }
}
