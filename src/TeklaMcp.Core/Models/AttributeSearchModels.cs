using System.Collections.Generic;

namespace TeklaMcp.Core.Models;

/// <summary>Result of tekla_search_attributes (report/template attributes and UDA definitions).</summary>
public sealed class AttributeNameSearchResult
{
    public string Query { get; set; } = "";
    /// <summary>bm25 or hybrid.</summary>
    public string Mode { get; set; } = "bm25";
    public string? SemanticStatus { get; set; }
    public int Documents { get; set; }
    public List<string> Sources { get; set; } = new List<string>();
    public List<AttributeNameHit> Hits { get; set; } = new List<AttributeNameHit>();
    public string? Guidance { get; set; }
}

public sealed class AttributeNameHit
{
    public string Name { get; set; } = "";
    /// <summary>attribute (report/template property, read with GetReportProperty) or uda (user-defined attribute).</summary>
    public string Kind { get; set; } = "";
    public string? Label { get; set; }
    public string? ValueType { get; set; }
    public string? ObjectTypes { get; set; }
    public string? Source { get; set; }
    public double Score { get; set; }
}
