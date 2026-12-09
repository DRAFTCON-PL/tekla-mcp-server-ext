using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TeklaMcp.Core;
using TeklaMcp.Core.FileExchange;
using TeklaMcp.Core.Models;
using TeklaMcp.Mock;
using Xunit;

namespace TeklaMcp.Tests;

public class CatalogValidationTests
{
    private static readonly string[] Library = { "HEA300", "IPE300", "HEB200", "RHS100*5" };
    private static readonly string[] Prefixes = { "PL", "D", "PD", "RHS" };
    private static readonly string[] Materials = { "S235JR", "S355J2", "C30/37" };

    [Fact]
    public void Exact_case_parametric_and_unknown()
    {
        var r = CatalogValidation.Check(new[] { "HEA300", "hea300", "PL10*200", "HEA310" }, new[] { "S355J2", "S355" },
            Library, Prefixes, Materials);
        Assert.False(r.AllFound);
        Assert.True(r.Items[0].Found);
        Assert.True(r.Items[1].Found);
        Assert.Equal("HEA300", r.Items[1].CatalogName);
        Assert.True(r.Items[2].Found);
        Assert.False(r.Items[3].Found);
        Assert.Contains("HEA300", r.Items[3].Suggestions);
        Assert.True(r.Items[4].Found);
        Assert.False(r.Items[5].Found);
        Assert.Contains("S355J2", r.Items[5].Suggestions);
    }

    [Fact]
    public void Parametric_prefix_needs_a_dimension()
    {
        var longestFirst = Prefixes.OrderByDescending(p => p.Length).ToList();
        Assert.Equal("PL", CatalogValidation.ParametricPrefixOf("PL10*200", longestFirst));
        Assert.Null(CatalogValidation.ParametricPrefixOf("PLATE", longestFirst));
        Assert.Equal(1, CatalogValidation.Levenshtein("HEA300", "HEA310"));
    }
}

public class ObjectComparisonTests
{
    [Fact]
    public void Reports_only_differences()
    {
        var a = new ObjectSignature { Guid = "a", Found = true, Type = "Beam" };
        a.Properties["PROFILE"] = "HEA300"; a.Properties["LENGTH"] = "6000"; a.Properties["GUID"] = "a";
        a.Details.Add("cut"); a.Udas["COMMENT"] = "x";
        var b = new ObjectSignature { Guid = "b", Found = true, Type = "Beam" };
        b.Properties["PROFILE"] = "HEA300"; b.Properties["LENGTH"] = "6010"; b.Properties["GUID"] = "b";
        b.Udas["COMMENT"] = "x";
        var r = ObjectComparison.Compare(new[] { a, b });
        Assert.False(r.Identical);
        Assert.Contains(r.Differences, d => d.Name == "LENGTH");
        Assert.DoesNotContain(r.Differences, d => d.Name == "PROFILE" || d.Name == "GUID" || d.Name == "COMMENT");
    }
}

public class SnapshotAnalysisTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "tekla-mcp-snap-" + Guid.NewGuid().ToString("N"));

    public SnapshotAnalysisTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private string Csv(string name, params string[] lines)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllLines(path, lines);
        return path;
    }

    [Fact]
    public void Summary_query_and_distinct()
    {
        var t = SnapshotAnalysis.Load(Csv("a.csv",
            "guid,profile,material,lengthMm,weightKg",
            "g1,HEA300,S355J2,6000,528",
            "g2,HEA300,S355J2,5000,440",
            "g3,IPE300,S235JR,4000,169"));
        var s = SnapshotAnalysis.Summarize(t);
        Assert.Equal(3, s.RowCount);
        Assert.Equal(1137, s.TotalWeightKg!.Value, 3);
        var q = SnapshotAnalysis.Query(t, new[] { "profile ~ HEA", "lengthMm > 5500" }, new[] { "guid" }, null, 0, 10);
        Assert.Equal(1, q.MatchedRows);
        Assert.Equal("g1", q.Rows[0]["guid"]);
        var d = SnapshotAnalysis.Query(t, new string[0], new string[0], "material", 0, 10);
        Assert.Equal(2, d.Distinct.Count);
    }

    [Fact]
    public void Diff_by_guid()
    {
        var older = SnapshotAnalysis.Load(Csv("o.csv", "guid,profile,lengthMm", "g1,HEA300,6000", "g2,IPE300,4000"));
        var newer = SnapshotAnalysis.Load(Csv("n.csv", "guid,profile,lengthMm", "g1,HEA300,6000.2", "g3,IPE300,4000", "g2,IPE330,4000"));
        var r = SnapshotAnalysis.Diff(older, newer, new string[0], 0.5, 100);
        Assert.Equal(1, r.AddedCount);
        Assert.Equal(0, r.RemovedCount);
        Assert.Equal(1, r.ChangedCount);
        Assert.Equal("g2", r.Changed[0].Guid);
    }

    [Fact]
    public void Nearby_and_numbering_and_reference_match()
    {
        var parts = SnapshotAnalysis.Load(Csv("p.csv",
            "guid,partPos,profile,lengthMm,minX,minY,minZ,maxX,maxY,maxZ",
            "g1,P1,HEA300,6000,0,0,0,6000,300,300",
            "g2,P1,HEA300,6100,0,1000,0,6100,1300,300",
            "g3,P2,IPE300,6000,6050,0,0,7000,300,300"));
        var near = SnapshotAnalysis.Nearby(parts, "g1", 100, 10);
        Assert.Contains(near.Hits, h => h.Guid == "g3");
        Assert.DoesNotContain(near.Hits, h => h.Guid == "g2");

        var conflicts = SnapshotAnalysis.NumberingConflicts(parts, new[] { "partPos" }, new[] { "profile", "lengthMm" }, 1, 10);
        Assert.Single(conflicts.Conflicts);
        Assert.Equal("P1", conflicts.Conflicts[0].Mark);

        var refs = SnapshotAnalysis.Load(Csv("r.csv",
            "guid,Mark,minX,minY,minZ,maxX,maxY,maxZ",
            "r1,B-101,0,0,0,6000,300,300"));
        var (result, matches) = SnapshotAnalysis.MatchReferences(parts, refs, new[] { "Mark>USER_FIELD_1" }, "guid", 0.5, 5);
        Assert.Equal(1, result.Matched);
        var output = Path.Combine(_dir, "out.jsonl");
        Assert.Equal(1, SnapshotAnalysis.WriteMatches(output, matches));
        var line = File.ReadAllText(output);
        Assert.Contains("\"guid\":\"g1\"", line);
        Assert.Contains("\"USER_FIELD_1\":\"B-101\"", line);
    }
}

public class MockOperationsTests
{
    [Fact]
    public void Preview_does_not_change_phases()
    {
        var mock = new MockTeklaModelService();
        var before = mock.GetPhases().Phases.Count;
        var preview = mock.CreatePhase(99, "Test", null, apply: false);
        Assert.Equal(before, mock.GetPhases().Phases.Count);
        mock.CreatePhase(99, "Test", null, apply: true);
        Assert.Equal(before + 1, mock.GetPhases().Phases.Count);
    }

    [Fact]
    public void Catalog_check_and_filters_round_trip()
    {
        var mock = new MockTeklaModelService();
        var check = mock.ValidateCatalogNames(new[] { "NOPE123" }, new string[0]);
        Assert.False(check.AllFound);
        var spec = new FilterSpec { Name = "mcp_test", Kind = "selection" };
        spec.Rules.Add(new FilterRule { Property = "part.profile", Operator = "starts_with", Value = "HEA" });
        mock.CreateFilter(spec, apply: true);
        Assert.Contains(mock.ListFilters().Filters, f => f.Name == "mcp_test");
    }
}
