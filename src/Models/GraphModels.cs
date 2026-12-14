using System.Text.Json.Serialization;

namespace CerebraStill.Models;

/// <summary>
/// Node types of a knowledge graph (docs/knowledge-graph.md: Node Types).
/// NarrativeStep is the explanation-order node produced by the narrative planning ticket.
/// Serializes as its name, case-insensitively on read — same contract as <see cref="RelationshipType"/>.
/// </summary>
[JsonConverter(typeof(CaseInsensitiveStringEnumConverter<GraphNodeType>))]
public enum GraphNodeType
{
    Book,
    Chapter,
    Section,
    Chunk,
    Concept,
    Definition,
    Claim,
    Example,
    Entity,
    Theme,
    Question,
    NarrativeStep,
}

/// <summary>A graph node (docs/knowledge-graph.md: JSON Representation). SourceReferences make every node traceable back to its chunks.</summary>
public sealed class GraphNode
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("type")]
    public GraphNodeType Type { get; set; }

    /// <summary>Open, typed-as-string payload (name, text, confidence, …). Never used for identity.</summary>
    [JsonPropertyName("properties")]
    public Dictionary<string, string>? Properties { get; set; }

    /// <summary>Deterministic references (chunk ids, book id) proving where this node came from. Must never be empty.</summary>
    [JsonPropertyName("sourceReferences")]
    public List<string>? SourceReferences { get; set; }
}

/// <summary>A directed graph edge. Edge types are the canonical <see cref="RelationshipType"/> members — there is no second edge-type enum.</summary>
public sealed class GraphEdge
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>Id of the source node — must reference an existing node.</summary>
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    /// <summary>Id of the target node — must reference an existing node.</summary>
    [JsonPropertyName("target")]
    public string Target { get; set; } = "";

    [JsonPropertyName("type")]
    public RelationshipType Type { get; set; }

    /// <summary>Edge strength; mirrors the relationship confidence when one exists, otherwise 1.0.</summary>
    [JsonPropertyName("weight")]
    public double Weight { get; set; }

    /// <value>null when the edge carries no confidence of its own (structural/reference edges).</value>
    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }

    /// <summary>Deterministic references proving where this edge came from. Must never be empty.</summary>
    [JsonPropertyName("sourceReferences")]
    public List<string>? SourceReferences { get; set; }
}

/// <summary>
/// A knowledge graph: nodes, edges and metadata — the {nodes, edges, metadata} JSON shape
/// (docs/knowledge-graph.md: JSON Representation). Produced deterministically by the graph builder;
/// the LLM never constructs graphs directly.
/// </summary>
public class KnowledgeGraph
{
    [JsonPropertyName("nodes")]
    public List<GraphNode>? Nodes { get; set; }

    [JsonPropertyName("edges")]
    public List<GraphEdge>? Edges { get; set; }

    [JsonPropertyName("metadata")]
    public Dictionary<string, string>? Metadata { get; set; }
}

/// <summary>Thrown when a graph fails the validation rules of docs/knowledge-graph.md (Validation).</summary>
public sealed class GraphValidationException : Exception
{
    public GraphValidationException(string message) : base(message) { }
}

/// <summary>
/// Deterministic identifier generation. The same input always yields the same id — no GUIDs, no time values —
/// so graphs and concept ids are reproducible across runs (knowledge-graph.md: Rules for Contributors).
/// </summary>
public static class StableId
{
    /// <summary>Returns "prefix-" plus the first 16 lowercase hex characters of SHA-256(input, UTF-8).</summary>
    public static string For(string prefix, string input)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return $"{prefix}-{Convert.ToHexString(hash)[..16].ToLowerInvariant()}";
    }
}