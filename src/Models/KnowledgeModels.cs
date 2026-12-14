using System.Text.Json;
using System.Text.Json.Serialization;

namespace CerebraStill.Models;

/// <summary>
/// Canonical edge types for extracted relationships (docs/knowledge-graph.md: Edge Types).
/// Serializes as its name, case-insensitively on read — LLM casing is not guaranteed. Unknown values
/// normalize to <see cref="RelatedTo"/> (see <see cref="RelationshipTypeConverter"/>).
/// </summary>
[JsonConverter(typeof(RelationshipTypeConverter))]
public enum RelationshipType
{
    Contains,
    DependsOn,
    Supports,
    Contradicts,
    Illustrates,
    Defines,
    Generalizes,
    Specializes,
    Causes,
    RelatedTo,
    References,
    Precedes,
    Explains,
}

/// <summary>
/// Reads <see cref="RelationshipType"/> case-insensitively. Unknown values normalize to
/// <see cref="RelationshipType.RelatedTo"/> instead of failing the chunk: a local model inventing one
/// non-canonical edge type (observed live: "OperatesAlong") must not abort a whole book run, and
/// RelatedTo is the canonical catch-all that keeps the edge. Non-string tokens still throw.
/// </summary>
public sealed class RelationshipTypeConverter : JsonConverter<RelationshipType>
{
    public override RelationshipType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected a string for {typeToConvert.Name}.");

        var value = reader.GetString()!;
        if (Enum.TryParse<RelationshipType>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            return parsed;

        return RelationshipType.RelatedTo;
    }

    public override void Write(Utf8JsonWriter writer, RelationshipType value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>Enum converter that accepts any casing of the defined names and rejects everything else.</summary>
public sealed class CaseInsensitiveStringEnumConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException($"Expected a string for {typeToConvert.Name}.");

        var value = reader.GetString()!;
        if (Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed))
            return parsed;

        throw new JsonException($"'{value}' is not a defined {typeToConvert.Name} value.");
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

/// <summary>A concept named or described in a chunk. Duplicates across chunks are expected raw observations (knowledge-graph.md: Knowledge Fragments) — resolution happens later.</summary>
public sealed class Concept
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }
}

/// <summary>An idea actually stated or strongly implied by the chunk — never a summary sentence.</summary>
public sealed class Claim
{
    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }
}

/// <summary>A definition the chunk gives for a term.</summary>
public sealed class Definition
{
    [JsonPropertyName("term")]
    public string? Term { get; set; }

    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }
}

/// <summary>An example the chunk itself provides.</summary>
public sealed class Example
{
    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }
}

/// <summary>A directed relationship between two extracted items, grounded in the chunk.</summary>
public sealed class Relationship
{
    [JsonPropertyName("source")]
    public string? Source { get; set; }

    [JsonPropertyName("target")]
    public string? Target { get; set; }

    [JsonPropertyName("type")]
    public RelationshipType Type { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }

    /// <summary>The chunk text that supports this relationship.</summary>
    [JsonPropertyName("evidence")]
    public string? Evidence { get; set; }
}

/// <summary>A theme that organizes concepts (knowledge-graph.md: Themes).</summary>
public sealed class Theme
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }
}

/// <summary>A named thing (person, place, organization, object…) mentioned in the chunk.</summary>
public sealed class Entity
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }
}

/// <summary>A question the chunk raises or leaves open — uncertainty is preserved, not resolved.</summary>
public sealed class Question
{
    [JsonPropertyName("text")]
    public string? Text { get; set; }

    [JsonPropertyName("confidence")]
    public double? Confidence { get; set; }
}

/// <summary>
/// The per-chunk extraction document (issue: Implement LLM Knowledge Extraction; knowledge-graph.md: Knowledge Fragments):
/// raw, immutable observations of one chunk, stored as the ChunkKnowledge.Knowledge JSON column.
/// Source information is carried by the owning ChunkKnowledgeEntity.ChunkId foreign key, not duplicated inside the document.
/// All lists are nullable — a chunk may legitimately contain no items of a given kind.
/// </summary>
public sealed class KnowledgeFragment
{
    [JsonPropertyName("concepts")]
    public List<Concept>? Concepts { get; set; }

    [JsonPropertyName("claims")]
    public List<Claim>? Claims { get; set; }

    [JsonPropertyName("definitions")]
    public List<Definition>? Definitions { get; set; }

    [JsonPropertyName("examples")]
    public List<Example>? Examples { get; set; }

    [JsonPropertyName("relationships")]
    public List<Relationship>? Relationships { get; set; }

    [JsonPropertyName("themes")]
    public List<Theme>? Themes { get; set; }

    [JsonPropertyName("entities")]
    public List<Entity>? Entities { get; set; }

    [JsonPropertyName("questions")]
    public List<Question>? Questions { get; set; }
}