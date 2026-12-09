using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using ModelContextProtocol.Server;
using TeklaMcp.Core;
using TeklaMcp.Core.Models;
using TeklaMcp.Scripting;
using TeklaMcp.Semantic;

namespace TeklaMcp.Server.Tools;

/// <summary>
/// Retrieval over local Tekla knowledge: the Open API reference and the attribute definitions.
/// BM25 always; with TEKLA_MCP_SEMANTIC=1 and the e5 model present, hybrid BM25 + embeddings.
/// </summary>
[McpServerToolType]
[Toolset(ToolExposure.Core)]
public static class SemanticSearchTools
{
    public const string AttributeFilesVariable = "TEKLA_MCP_ATTRIBUTE_FILES";

    [McpServerTool(Name = "tekla_search_attributes", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Find Tekla attribute NAMES by meaning, in any language: report/template attributes (the names " +
        "GetReportProperty and report/drawing templates use, from the installed contentattributes*.lst files) and the " +
        "UDA definitions of the open environment (with their labels). Ask e.g. 'masa zestawu', 'assembly weight', " +
        "'data wydania rysunku', 'fire protection'. Then read values with tekla_get_properties / tekla_get_object_udas " +
        "or export them (tekla_export_parts_file fields 'attr:NAME' / 'uda:NAME'). kind: all (default), attribute, uda. " +
        "Hybrid semantic search when TEKLA_MCP_SEMANTIC=1 and the model is installed, otherwise BM25 keywords. " +
        "Best results: translate the user's question into English Tekla terms first (e.g. 'masa zestawu' → " +
        "'assembly weight'); Tekla's attribute names are English.")]
    public static AttributeNameSearchResult SearchAttributes(
        ITeklaModelService model,
        [Description("What you are looking for, in words (any language).")] string query,
        [Description("all, attribute or uda.")] string kind = "all",
        [Description("Max hits (default 15, max 50).")] int limit = 15)
    {
        var result = new AttributeNameSearchResult { Query = query ?? "" };
        var (index, sources) = AttributeIndex(model);
        result.Documents = index.Documents.Count;
        result.Sources = sources;
        result.SemanticStatus = SemanticSearch.Describe(index);
        if (index.Documents.Count == 0)
        {
            result.Guidance = "No attribute definitions found. Point " + AttributeFilesVariable + " at contentattributes_global.lst " +
                              "(…\\TplEd\\settings) or open a model so the UDA definitions can be read.";
            return result;
        }
        var k = (kind ?? "all").Trim().ToLowerInvariant();
        Func<SearchDocument, bool>? filter = k == "attribute" ? d => d.Kind == "attribute" : k == "uda" ? d => d.Kind == "uda" : null;
        var hits = SemanticSearch.Search(index, query ?? "", Math.Max(1, Math.Min(50, limit)), filter, out var mode);
        result.Mode = mode == "hybrid" ? "hybrid" : "bm25";
        foreach (var h in hits)
        {
            var d = h.Document;
            d.Meta.TryGetValue("label", out var label);
            d.Meta.TryGetValue("valueType", out var valueType);
            d.Meta.TryGetValue("objectTypes", out var objectTypes);
            d.Meta.TryGetValue("source", out var source);
            result.Hits.Add(new AttributeNameHit
            {
                Name = d.Title, Kind = d.Kind, Label = Empty(label), ValueType = Empty(valueType),
                ObjectTypes = Empty(objectTypes), Source = Empty(source), Score = Math.Round(h.Score, 4),
            });
        }
        result.Guidance = result.Hits.Count == 0
            ? "No match. Rephrase, or try kind=all."
            : "Report attributes: read with tekla_get_properties (names) or export 'attr:NAME'; UDAs: tekla_get_object_udas or 'uda:NAME'.";
        return result;
    }

    /// <summary>Semantic variant of tekla_search_api: members ranked by meaning, grouped by type.</summary>
    internal static ApiSearchResult SearchApi(ITeklaModelService model, string query, int limit)
    {
        var source = model.GetApiReferenceSource();
        var dir = ApiReference.FindDirectory(source);
        if (dir == null)
        {
            // Not generated yet: the keyword search starts the generation and returns the guidance.
            var pending = ApiReference.Search(query, limit, source);
            pending.SemanticStatus = "API reference not available yet — semantic index is built after it.";
            return pending;
        }
        var index = SemanticSearch.GetIndex("api", dir, () => Corpora.LoadApiReference(dir));
        var hits = SemanticSearch.Search(index, query, 200, null, out var mode);
        var result = new ApiSearchResult
        {
            Query = query, ReferenceAvailable = true, ReferenceDir = dir,
            Mode = mode == "hybrid" ? "hybrid" : "bm25", SemanticStatus = SemanticSearch.Describe(index),
        };
        var byType = new Dictionary<string, ApiSearchHit>(StringComparer.Ordinal);
        foreach (var h in hits)
        {
            h.Document.Meta.TryGetValue("type", out var type);
            type ??= h.Document.Title;
            if (!byType.TryGetValue(type, out var hit))
            {
                if (byType.Count >= limit) continue;
                byType[type] = hit = new ApiSearchHit { Type = type };
                result.Hits.Add(hit);
            }
            if (h.Document.Kind == "api_member" && hit.MatchingMembers.Count < 8 &&
                h.Document.Meta.TryGetValue("line", out var line))
                hit.MatchingMembers.Add(line);
        }
        result.TotalMatches = hits.Count;
        result.Guidance = result.Hits.Count == 0
            ? "No matches. Describe what you want to do in other words, or use mode=keyword with a type/member fragment."
            : "Ranked by meaning. Confirm signatures with tekla_get_api_doc before scripting.";
        return result;
    }

    private static (HybridIndex Index, List<string> Sources) AttributeIndex(ITeklaModelService model)
    {
        var files = FindAttributeFiles(model);
        var udas = ReadUdaDefinitions(model);
        var key = string.Join("|", files.Select(f => f + "@" + SafeStamp(f))) + "|udas:" + udas.Count + ":" +
                  string.Join(",", udas.Take(50).Select(u => u.Title));
        var index = SemanticSearch.GetIndex("attributes", key, () =>
        {
            var docs = Corpora.LoadAttributeFiles(files);
            var names = new HashSet<string>(docs.Select(d => d.Title), StringComparer.OrdinalIgnoreCase);
            docs.AddRange(udas.Where(u => !names.Contains(u.Title)));
            return docs;
        });
        var sources = files.Select(Path.GetFileName).Where(n => n != null).Select(n => n!).ToList();
        if (udas.Count > 0) sources.Add("UDA definitions (" + udas.Count + ")");
        return (index, sources);
    }

    private static List<string> FindAttributeFiles(ITeklaModelService model)
    {
        var explicitFiles = (Environment.GetEnvironmentVariable(AttributeFilesVariable) ?? "")
            .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).ToList();
        var files = explicitFiles.Where(File.Exists).ToList();
        var folders = explicitFiles.Where(Directory.Exists).ToList();

        try
        {
            var bin = model.GetApiReferenceSource()?.AssemblyPaths.Select(Path.GetDirectoryName).FirstOrDefault(d => d != null);
            if (bin != null)
            {
                var root = Path.GetDirectoryName(bin.TrimEnd('\\', '/'));
                foreach (var candidate in new[] { bin, root })
                {
                    if (string.IsNullOrEmpty(candidate)) continue;
                    folders.Add(Path.Combine(candidate!, "TplEd", "settings"));
                    // Tekla 2022: <install>\bin\applications\Tekla\Tools\TplEd\settings (verified).
                    folders.Add(Path.Combine(candidate!, "applications", "Tekla", "Tools", "TplEd", "settings"));
                    folders.Add(Path.Combine(candidate!, "nt", "TplEd", "settings"));
                }
            }
        }
        catch { /* no Tekla */ }

        var deep = new List<string>();
        try
        {
            var options = model.GetAdvancedOptions(new[] { "XS_SYSTEM", "XS_FIRM", "XS_PROJECT", "XS_TEMPLATE_DIRECTORY", "XS_TEMPLATE_DIRECTORY_SYSTEM" }, true);
            foreach (var o in options.Where(o => o.Found))
                deep.AddRange(o.Paths ?? (o.Value ?? "").Split(';').ToList());
        }
        catch { /* no connection */ }

        files.AddRange(Corpora.FindAttributeFiles(folders, maxDepth: 0));
        files.AddRange(Corpora.FindAttributeFiles(deep, maxDepth: 1));
        return files.Where(f => Path.GetFileName(f).IndexOf("lang", StringComparison.OrdinalIgnoreCase) < 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<SearchDocument> ReadUdaDefinitions(ITeklaModelService model)
    {
        var docs = new List<SearchDocument>();
        try
        {
            string? cursor = null;
            for (var page = 0; page < 20; page++)
            {
                var r = model.ListCatalog(new CatalogQuery { Kind = "uda_definitions", Details = true, Limit = 1000, Cursor = cursor });
                foreach (var item in r.Items)
                {
                    if (string.IsNullOrWhiteSpace(item.Name)) continue;
                    item.Properties.TryGetValue("label", out var label);
                    item.Properties.TryGetValue("objectTypes", out var objectTypes);
                    var doc = new SearchDocument
                    {
                        Id = "uda:" + item.Name,
                        Kind = "uda",
                        Title = item.Name,
                        Text = item.Name + " (" + string.Join(" ", TextAnalysis.SplitIdentifier(item.Name)).ToLowerInvariant() + ")" +
                               (string.IsNullOrWhiteSpace(label) ? "" : ": " + label) +
                               (string.IsNullOrWhiteSpace(item.Type) ? "" : " [" + item.Type + "]") +
                               (string.IsNullOrWhiteSpace(objectTypes) ? "" : " on " + objectTypes) + " — user-defined attribute (UDA)",
                    };
                    doc.Meta["label"] = label ?? "";
                    doc.Meta["valueType"] = item.Type ?? "";
                    doc.Meta["objectTypes"] = objectTypes ?? "";
                    doc.Meta["source"] = "uda_definitions";
                    docs.Add(doc);
                }
                if (!r.Truncated || string.IsNullOrEmpty(r.NextCursor)) break;
                cursor = r.NextCursor;
            }
        }
        catch { /* no connection: attribute files only */ }
        return docs;
    }

    private static string SafeStamp(string file)
    {
        try { var i = new FileInfo(file); return i.Length + ":" + i.LastWriteTimeUtc.Ticks; } catch { return "?"; }
    }

    private static string? Empty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
