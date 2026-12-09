using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TeklaMcp.Semantic;

/// <summary>Process-wide switch, model and per-corpus indexes.</summary>
public static class SemanticSearch
{
    public const string EnableVariable = "TEKLA_MCP_SEMANTIC";
    public const string ModelVariable = "TEKLA_MCP_EMBEDDING_MODEL";

    private static readonly object Gate = new object();
    private static readonly ConcurrentDictionary<string, HybridIndex> Indexes = new ConcurrentDictionary<string, HybridIndex>(StringComparer.OrdinalIgnoreCase);
    private static Lazy<OnnxEmbedder>? _embedder;

    public static bool Enabled
    {
        get
        {
            var v = Environment.GetEnvironmentVariable(EnableVariable)?.Trim();
            return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "on", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static string DataRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeklaMcp");

    public static string ModelFolder
    {
        get
        {
            var v = Environment.GetEnvironmentVariable(ModelVariable)?.Trim();
            return string.IsNullOrEmpty(v) ? Path.Combine(DataRoot, "models", "multilingual-e5-small") : v!;
        }
    }

    public static string CacheFolder => Path.Combine(DataRoot, "semantic");

    /// <summary>Model state for diagnostics: disabled, missing (with reason), loading/ready, failed.</summary>
    public static string ModelStatus(out bool usable)
    {
        usable = false;
        if (!Enabled) return "disabled — set " + EnableVariable + "=1 to enable semantic search";
        var model = OnnxEmbedder.FindModel(ModelFolder, out _, out var reason);
        if (model == null) return "model missing — " + reason + " (see docs/semantic-search.md)";
        var lazy = _embedder;
        if (lazy != null && lazy.IsValueCreated) { usable = true; return "ready (" + model + ")"; }
        usable = true;
        return "available (" + model + ")";
    }

    private static OnnxEmbedder Embedder()
    {
        lock (Gate)
        {
            if (_embedder == null)
            {
                var model = OnnxEmbedder.FindModel(ModelFolder, out var tokenizer, out var reason)
                            ?? throw new FileNotFoundException(reason);
                _embedder = new Lazy<OnnxEmbedder>(() => OnnxEmbedder.Load(model, tokenizer!));
            }
            return _embedder.Value;
        }
    }

    /// <summary>
    /// Get (or build) the index of a corpus; <paramref name="key"/> names the source (e.g. the Tekla
    /// version) so a different install gets its own index. Starts background embedding when enabled.
    /// </summary>
    public static HybridIndex GetIndex(string name, string key, Func<List<SearchDocument>> load)
    {
        var index = Indexes.GetOrAdd(name + "|" + key, _ => new HybridIndex(name, load()));
        if (Enabled && index.Documents.Count > 0 && index.State != "ready" && index.State != "building" &&
            OnnxEmbedder.FindModel(ModelFolder, out _, out _) != null &&
            index.State != "failed")
            index.StartEmbedding(Embedder, CacheFolder);
        return index;
    }

    /// <summary>Forget a corpus (e.g. after the attribute files changed).</summary>
    public static void Invalidate(string name) 
    {
        foreach (var k in Indexes.Keys.Where(k => k.StartsWith(name + "|", StringComparison.OrdinalIgnoreCase)).ToList())
            Indexes.TryRemove(k, out _);
    }

    /// <summary>Search; uses vectors when the index is ready, otherwise BM25. Returns the mode used.</summary>
    public static List<SearchHit> Search(HybridIndex index, string query, int limit, Func<SearchDocument, bool>? filter, out string mode)
    {
        float[]? vector = null;
        if (index.VectorsReady)
        {
            try { vector = Embedder().Embed(new[] { query }, isQuery: true)[0]; }
            catch (Exception ex) { Console.Error.WriteLine("[semantic] query embedding failed: " + ex.Message); }
        }
        mode = vector != null ? "hybrid" : "keyword";
        return index.Search(query, vector, limit, filter);
    }

    public static string Describe(HybridIndex index)
    {
        switch (index.State)
        {
            case "ready": return "hybrid (BM25 + vectors), " + index.Documents.Count + " documents";
            case "building": return "keyword now; vectors building " + index.Embedded + "/" + index.Documents.Count + " (call again later)";
            case "failed": return "keyword only; vector build failed: " + index.Error;
            default: return "keyword only (BM25); " + ModelStatus(out _);
        }
    }
}
