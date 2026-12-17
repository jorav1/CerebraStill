using CerebraStill.Models;
using Xunit;
using CerebraStill.Services.Llm;

namespace CerebraStill.Tests;

/// <summary>
/// LLM settings store tests: save/load round-trip plus the "missing or corrupt file keeps defaults" contract.
/// Each test gets its own temp file — no shared state.
/// </summary>
public sealed class LlmSettingsStoreTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public LlmSettingsStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "cerebrastill-llm-settings-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "llm-settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch (IOException) { /* best-effort cleanup */ }
    }

    private LlmSettingsStore CreateStore() => new(_path);

    [Fact]
    public async Task Save_ThenLoad_RoundTripsEndpointAndApiKey()
    {
        var store = CreateStore();
        var saved = new LlmSettings
        {
            Endpoint = "http://my-server:1234/v1",
            ApiKey = "secret-token",
            Model = "qwen4",
            Temperature = 0.7,
            MaxTokens = 4096,
            Timeout = TimeSpan.FromMinutes(5),
            ReadingWordsPerMinute = 180,
            SpeakingWordsPerMinute = 140,
        };

        await store.SaveAsync(saved);
        var loaded = new LlmSettings(); // fresh instance with DI defaults
        await store.LoadAsync(loaded);

        Assert.Equal("http://my-server:1234/v1", loaded.Endpoint);
        Assert.Equal("secret-token", loaded.ApiKey);
        Assert.Equal("qwen4", loaded.Model);
        Assert.Equal(0.7, loaded.Temperature);
        Assert.Equal(4096, loaded.MaxTokens);
        Assert.Equal(TimeSpan.FromMinutes(5), loaded.Timeout);
        Assert.Equal(180, loaded.ReadingWordsPerMinute);
        Assert.Equal(140, loaded.SpeakingWordsPerMinute);
    }

    [Fact]
    public async Task Load_PartialFile_KeepsDefaultsForMissingFields()
    {
        // A hand-edited file with only the endpoint: every other value must stay at its DI default.
        await File.WriteAllTextAsync(_path, """{ "Endpoint": "http://partial/v1" }""");

        var target = new LlmSettings();
        await CreateStore().LoadAsync(target);

        Assert.Equal("http://partial/v1", target.Endpoint);
        Assert.Equal("local-model", target.Model);
        Assert.Equal(0.2, target.Temperature);
        Assert.Equal(2048, target.MaxTokens);
        Assert.Equal(TimeSpan.FromSeconds(120), target.Timeout);
        Assert.Equal(200, target.ReadingWordsPerMinute);
        Assert.Equal(130, target.SpeakingWordsPerMinute);
    }

    [Fact]
    public async Task Load_MissingFile_KeepsDefaults()
    {
        var target = new LlmSettings();

        await CreateStore().LoadAsync(target);

        Assert.Equal("http://localhost:1234/v1", target.Endpoint);
        Assert.Null(target.ApiKey);
    }

    [Fact]
    public async Task Load_CorruptFile_KeepsDefaults()
    {
        await File.WriteAllTextAsync(_path, "{ not json");

        var target = new LlmSettings();
        await CreateStore().LoadAsync(target);

        Assert.Equal("http://localhost:1234/v1", target.Endpoint);
        Assert.Null(target.ApiKey);
    }

    [Fact]
    public async Task Save_CreatesMissingDirectories()
    {
        var nestedPath = Path.Combine(_tempDir, "nested", "dir", "llm-settings.json");

        await new LlmSettingsStore(nestedPath).SaveAsync(new LlmSettings { Endpoint = "http://x/v1" });

        Assert.True(File.Exists(nestedPath));
    }
}