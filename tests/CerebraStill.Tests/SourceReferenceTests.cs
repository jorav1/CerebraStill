using System.Text.Json;
using CerebraStill.Models;
using Xunit;

namespace CerebraStill.Tests;

/// <summary>
/// Source-reference model tests (issue: Source References in Generated Output): page-range labels
/// and JSON round-trip of the reference shape that travels through planning and generation.
/// </summary>
public sealed class SourceReferenceTests
{
    [Fact]
    public void SinglePageReference_LabelsAsOnePage()
    {
        var reference = new SourceReference { BookId = "book-1", StartPage = 82, EndPage = 82, ChunkId = "chunk-1", NodeId = "concept-1" };

        Assert.True(reference.HasPages);
        Assert.Equal("Page 82", reference.PageLabel);
    }

    [Fact]
    public void MultiPageReference_LabelsAsPageRange()
    {
        var reference = new SourceReference { StartPage = 82, EndPage = 86 };

        Assert.Equal("Pages 82–86", reference.PageLabel);
    }

    [Fact]
    public void ReversedEndpoints_LabelsInDocumentOrder()
    {
        var reference = new SourceReference { StartPage = 86, EndPage = 82 };

        Assert.Equal("Pages 82–86", reference.PageLabel);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(82, null)]
    [InlineData(null, 86)]
    public void MissingPages_AreUnavailable_NotFabricated(int? startPage, int? endPage)
    {
        var reference = new SourceReference { StartPage = startPage, EndPage = endPage };

        Assert.False(reference.HasPages);
        Assert.Null(reference.PageLabel);
    }

    [Fact]
    public void Serialization_RoundTripsAllFields()
    {
        var reference = new SourceReference { BookId = "book-1", StartPage = 82, EndPage = 86, ChunkId = "chunk-1", NodeId = "concept-1" };

        var json = JsonSerializer.Serialize(reference);
        var restored = JsonSerializer.Deserialize<SourceReference>(json);

        Assert.Equal(reference, restored);
        Assert.Contains("\"bookId\":\"book-1\"", json);
        Assert.Contains("\"startPage\":82", json);
        Assert.Contains("\"endPage\":86", json);
        Assert.Contains("\"chunkId\":\"chunk-1\"", json);
        Assert.Contains("\"nodeId\":\"concept-1\"", json);
    }

    [Fact]
    public void Serialization_NullPages_SurviveRoundTrip()
    {
        var reference = new SourceReference { BookId = "book-1", ChunkId = "chunk-1" };

        var restored = JsonSerializer.Deserialize<SourceReference>(JsonSerializer.Serialize(reference));

        Assert.Equal(reference, restored);
        Assert.False(restored!.HasPages);
    }
}