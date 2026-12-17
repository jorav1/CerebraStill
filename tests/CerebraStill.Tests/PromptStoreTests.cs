using Xunit;
using CerebraStill.Services.Output;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Project;
using CerebraStill.Services.Project.Abstractions;

namespace CerebraStill.Tests;

/// <summary>
/// Prompt override store tests: defaults, persistence round-trip, reset semantics and corrupt-file
/// resilience. Repo convention: one temp directory per test, deleted afterwards.
/// </summary>
public sealed class PromptStoreTests : IDisposable
{
    private readonly string _tempDir;

    public PromptStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-prompt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private string PathFor(string name = "prompts.json") => Path.Combine(_tempDir, name);

    [Fact]
    public async Task MissingFile_DefaultsApply()
    {
        var store = new PromptStore(PathFor());

        await store.LoadAsync();

        Assert.False(store.IsOverridden(PromptKind.KnowledgeExtraction));
        Assert.Equal(KnowledgeExtractionPrompt.SystemPrompt, store.GetSystemPrompt(PromptKind.KnowledgeExtraction));
        Assert.Equal(KnowledgeExtractionPrompt.PromptVersion, store.GetPromptVersion(PromptKind.KnowledgeExtraction));
    }

    [Fact]
    public async Task SavedOverrides_RoundTrip_ThroughTheFile()
    {
        var path = PathFor();
        await new PromptStore(path).SaveOverridesAsync(new Dictionary<PromptKind, string?>
        {
            [PromptKind.KnowledgeExtraction] = "Custom extraction rules.",
            [PromptKind.OutputGeneration] = null, // reset — must not be persisted
        });

        var reloaded = new PromptStore(path);
        await reloaded.LoadAsync();

        Assert.True(reloaded.IsOverridden(PromptKind.KnowledgeExtraction));
        Assert.Equal("Custom extraction rules.", reloaded.GetSystemPrompt(PromptKind.KnowledgeExtraction));
        Assert.Equal(KnowledgeExtractionPrompt.PromptVersion + "-user-edit", reloaded.GetPromptVersion(PromptKind.KnowledgeExtraction));
        Assert.False(reloaded.IsOverridden(PromptKind.OutputGeneration)); // a null reset persisted nothing
        Assert.Equal(OutputGenerationPrompt.SystemPrompt, reloaded.GetSystemPrompt(PromptKind.OutputGeneration));
    }

    [Fact]
    public async Task CorruptFile_KeepsDefaults()
    {
        await File.WriteAllTextAsync(PathFor(), "{ not json at all");

        var store = new PromptStore(PathFor());
        await store.LoadAsync();

        Assert.False(store.IsOverridden(PromptKind.KnowledgeExtraction));
        Assert.Equal(KnowledgeExtractionPrompt.SystemPrompt, store.GetSystemPrompt(PromptKind.KnowledgeExtraction));
    }

    [Fact]
    public async Task UnknownPromptKey_InFile_FallsBackToDefaults()
    {
        await File.WriteAllTextAsync(PathFor(), """{"NotAPrompt": "x"}""");

        var store = new PromptStore(PathFor());
        await store.LoadAsync(); // an unknown enum key fails deserialization → defaults; startup never breaks

        Assert.Equal(KnowledgeExtractionPrompt.SystemPrompt, store.GetSystemPrompt(PromptKind.KnowledgeExtraction));
    }

    [Fact]
    public async Task Save_RejectsUnknownPromptKind()
    {
        var store = new PromptStore(PathFor());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.SaveOverridesAsync(new Dictionary<PromptKind, string?> { [(PromptKind)99] = "x" }));
    }
}