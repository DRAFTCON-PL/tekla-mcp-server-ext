using System;
using System.IO;
using System.Linq;
using TeklaMcp.Semantic;
using Xunit;

namespace TeklaMcp.Tests;

public class SemanticSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tekla-mcp-sem-" + Guid.NewGuid().ToString("N"));

    public SemanticSearchTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void Tokenizer_splits_identifiers_and_folds_diacritics()
    {
        var t = TextAnalysis.Tokenize("GetReportProperty ASSEMBLY_POS Łączenie");
        Assert.Contains("report", t);
        Assert.Contains("property", t);
        Assert.Contains("assembly", t);
        Assert.Contains("pos", t);
        Assert.Contains("laczenie", t);
    }

    [Fact]
    public void Bm25_ranks_the_relevant_document_first()
    {
        var docs = new[]
        {
            new SearchDocument { Id = "1", Title = "Beam.Insert", Text = "Tekla.Structures.Model.Beam method: bool Insert() — Inserts the beam into the model." },
            new SearchDocument { Id = "2", Title = "BoltArray.AddBoltDistX", Text = "Tekla.Structures.Model.BoltArray method: void AddBoltDistX(double) — Adds a bolt distance in X." },
            new SearchDocument { Id = "3", Title = "Model.CommitChanges", Text = "Tekla.Structures.Model.Model method: bool CommitChanges() — Commits the changes." },
        };
        var index = new Bm25Index(docs);
        Assert.Equal(1, index.Search("bolt distance", 3)[0].Doc);
        var hybrid = new HybridIndex("t", docs);
        var hits = hybrid.Search("commit changes", null, 2);
        Assert.Equal("3", hits[0].Document.Id);
    }

    [Fact]
    public void Internal_types_and_language_weight()
    {
        Assert.True(Corpora.IsInternalType("Tekla.Structures.ModelInternal.dotGrCloud_t"));
        Assert.True(Corpora.IsInternalType("Tekla.Structures.Model.dotGrLine_t"));
        Assert.False(Corpora.IsInternalType("Tekla.Structures.Model.BoltArray"));
        Assert.Equal(3.0, HybridIndex.VectorWeight("wstawić śruby"));
        Assert.Equal(1.0, HybridIndex.VectorWeight("select objects in model"));
    }

    [Fact]
    public void Unigram_tokenizer_segments_with_viterbi()
    {
        var path = Path.Combine(_dir, "tokenizer.json");
        File.WriteAllText(path,
            "{\"model\":{\"type\":\"Unigram\",\"unk_id\":3,\"vocab\":[" +
            "[\"<s>\",0],[\"<pad>\",0],[\"</s>\",0],[\"<unk>\",0]," +
            "[\"▁be\",-2],[\"am\",-2],[\"▁beam\",-1],[\"▁\",-3],[\"b\",-5],[\"e\",-5],[\"a\",-5],[\"m\",-5]]}}");
        var tok = UnigramTokenizer.Load(path);
        var ids = tok.Encode("beam  beamx", 32);
        Assert.Equal(0, ids[0]);
        Assert.Equal(2, ids[ids.Count - 1]);
        Assert.Equal(6, ids[1]);             // "▁beam" beats "▁be"+"am"
        Assert.Equal(6, ids[2]);
        Assert.Equal(3, ids[3]);             // "x" → <unk>
    }

    [Fact]
    public void Corpora_parse_api_pages_and_attribute_files()
    {
        File.WriteAllText(Path.Combine(_dir, "Tekla.Structures.Model.Beam.md"),
            "# Tekla.Structures.Model.Beam  *(class)*\n\nThe Beam class represents a beam.\n\n## Methods\n\n- `bool Insert()` — Inserts the beam.\n");
        var api = Corpora.LoadApiReference(_dir);
        Assert.Contains(api, d => d.Kind == "api_type" && d.Text.Contains("represents a beam"));
        Assert.Contains(api, d => d.Kind == "api_member" && d.Title == "Beam.Insert");

        var lst = Path.Combine(_dir, "contentattributes_global.lst");
        File.WriteAllText(lst, "// comment\nASSEMBLY_POS  CHARACTER  \"albl_Assembly_position\"  12 0 CENTERED\nWEIGHT FLOAT \"albl_Weight\" 10 2\n");
        var attrs = Corpora.LoadAttributeFiles(Corpora.FindAttributeFiles(new[] { _dir }, 0));
        var pos = attrs.Single(a => a.Title == "ASSEMBLY_POS");
        Assert.Equal("Assembly position", pos.Meta["label"]);
        Assert.Equal("CHARACTER", pos.Meta["valueType"]);
        Assert.Equal(2, attrs.Count);
    }
}
