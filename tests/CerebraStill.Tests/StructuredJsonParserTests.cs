using System.Text.Json;
using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Llm;

namespace CerebraStill.Tests;

public class StructuredJsonParserTests
{
    private static readonly JsonSerializerOptions StrictOptions = new() { PropertyNameCaseInsensitive = true };

    private const string ValidFragmentJson = """
        {"concepts":[{"name":"Habit","description":"A repeated behavior.","confidence":0.9}]}
        """;

    [Fact]
    public void StrictlyValidJson_ParsesUntouched()
    {
        var fragment = StructuredJsonParser.Parse<KnowledgeFragment>(ValidFragmentJson, StrictOptions);
        Assert.Equal("Habit", fragment.Concepts![0].Name);
    }

    [Fact]
    public void TrailingComma_IsRepaired()
    {
        var json = """
            {"concepts":[{"name":"Habit","confidence":0.9,}],}
            """;
        var fragment = StructuredJsonParser.Parse<KnowledgeFragment>(json, StrictOptions);
        Assert.Equal("Habit", fragment.Concepts![0].Name);
    }

    [Fact]
    public void Comment_IsSkipped()
    {
        var json = """
            {
              "concepts": [{"name": "Habit", "confidence": 0.9}],
              // the model annotated its own output
              "relationships": []
            }
            """;
        var fragment = StructuredJsonParser.Parse<KnowledgeFragment>(json, StrictOptions);
        Assert.Empty(fragment.Relationships!);
    }

    [Fact]
    public void RawNewlineInsideString_IsAccepted()
    {
        // Reasoning models sometimes emit multi-line string values with literal control characters.
        var json = "{\"concepts\": [{\"name\": \"Habit\", \"description\": \"line one\nline two\", \"confidence\": 0.9}]}";
        var fragment = StructuredJsonParser.Parse<KnowledgeFragment>(json, StrictOptions);
        Assert.Contains("line two", fragment.Concepts![0].Description);
    }

    [Fact]
    public void SurroundingProse_ExtractsTheJsonObject()
    {
        var json = "Here is the extraction you asked for:\n" + ValidFragmentJson + "\nLet me know if you need anything else!";
        var fragment = StructuredJsonParser.Parse<KnowledgeFragment>(json, StrictOptions);
        Assert.Equal("Habit", fragment.Concepts![0].Name);
    }

    [Fact]
    public void MarkdownFence_IsStrippedBySpanExtraction()
    {
        var json = "```json\n" + ValidFragmentJson + "\n```";
        var fragment = StructuredJsonParser.Parse<KnowledgeFragment>(json, StrictOptions);
        Assert.Equal("Habit", fragment.Concepts![0].Name);
    }

    [Fact]
    public void TopLevelArray_IsSupported()
    {
        var json = "Sure:\n[{\"name\":\"Habit\",\"confidence\":0.9}]\nDone.";
        var concepts = StructuredJsonParser.Parse<List<Concept>>(json, StrictOptions);
        Assert.Single(concepts);
        Assert.Equal("Habit", concepts[0].Name);
    }

    [Fact]
    public void UnrepairableContent_ThrowsJsonException()
    {
        // The LLM service wraps JsonException into LlmInvalidResponseException; the retry layer then takes over.
        Assert.Throws<JsonException>(() => StructuredJsonParser.Parse<KnowledgeFragment>("{ concepts: nope", StrictOptions));
    }
}