using System.Diagnostics;
using System.Text.Json;
using CerebraStill.Data;
using CerebraStill.Models;
using CerebraStill.Services.Llm.Abstractions;

namespace CerebraStill.Services.Llm;

/// <inheritdoc/>
public sealed class LlmSettingsStore : ILlmSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _path;

    /// <param name="path">Settings file location. Null → the runtime-computed workspace path (tests pass a temp file).</param>
    public LlmSettingsStore(string? path = null) => _path = path ?? CerebraStillWorkspace.SettingsPath;

    /// <summary>
    /// Merges the saved values back onto the live settings. Invalid or missing values keep the
    /// DI-registered defaults, so a partial or hand-edited file can never produce a broken configuration.
    /// </summary>
    public async Task LoadAsync(LlmSettings target, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
            return;

        try
        {
            await using var stream = File.OpenRead(_path);
            var saved = await JsonSerializer.DeserializeAsync<LlmSettings>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            if (saved is null)
                return;

            if (!string.IsNullOrWhiteSpace(saved.Endpoint))
                target.Endpoint = saved.Endpoint;
            target.ApiKey = saved.ApiKey;
            if (!string.IsNullOrWhiteSpace(saved.Model))
                target.Model = saved.Model;
            if (saved.Temperature > 0)
                target.Temperature = saved.Temperature;
            if (saved.MaxTokens > 0)
                target.MaxTokens = saved.MaxTokens;
            if (saved.Timeout > TimeSpan.Zero)
                target.Timeout = saved.Timeout;
            if (saved.ReadingWordsPerMinute > 0)
                target.ReadingWordsPerMinute = saved.ReadingWordsPerMinute;
            if (saved.SpeakingWordsPerMinute > 0)
                target.SpeakingWordsPerMinute = saved.SpeakingWordsPerMinute;
            target.EnableFigureVision = saved.EnableFigureVision; // a bool has no invalid value to guard.
        }
        catch (Exception ex)
        {
            // A corrupt settings file must not break startup — keep the defaults and log.
            Debug.WriteLine($"LLM settings could not be loaded from '{_path}': {ex}");
        }
    }

    public async Task SaveAsync(LlmSettings settings, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var stream = File.Create(_path);
        await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken).ConfigureAwait(false);
    }
}