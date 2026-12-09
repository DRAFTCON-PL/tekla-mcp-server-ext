using System.Collections.Generic;

namespace TeklaMcp.Semantic;

/// <summary>One retrievable chunk: an API member/type, a report attribute or a UDA definition.</summary>
public sealed class SearchDocument
{
    /// <summary>Stable id inside its corpus, e.g. "Tekla.Structures.Model.Beam#Insert()".</summary>
    public string Id { get; set; } = "";

    /// <summary>api_type, api_member, attribute, uda.</summary>
    public string Kind { get; set; } = "";

    /// <summary>Short title shown to the agent (type name, attribute name).</summary>
    public string Title { get; set; } = "";

    /// <summary>The text that is indexed and embedded.</summary>
    public string Text { get; set; } = "";

    /// <summary>Kind-specific extras (type, valueType, label, source file …).</summary>
    public Dictionary<string, string> Meta { get; set; } = new Dictionary<string, string>();
}

public sealed class SearchHit
{
    public SearchDocument Document { get; set; } = new SearchDocument();
    public double Score { get; set; }
    public int? KeywordRank { get; set; }
    public int? SemanticRank { get; set; }
}
