using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using CerebraStill.Data;
using CerebraStill.Services.Project.Abstractions;
using CerebraStill.Services.Output;
using CerebraStill.Services.Knowledge;
using CerebraStill.Services.Figures;
using CerebraStill.Services.Distillation;

namespace CerebraStill.Services.Project;

/// <inheritdoc/>
public sealed class PromptStore : IPromptStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }, // readable keys in the file: "KnowledgeExtraction": "..."
    };

    private readonly string _path;
    private readonly Dictionary<PromptKind, string> _defaults;
    private readonly Dictionary<PromptKind, string> _overrides = new();
    private readonly object _gate = new();

    /// <param name="path">Override file location. Null → the runtime-computed workspace path (tests pass a temp file).</param>
    public PromptStore(string? path = null)
    {
        _path = path ?? CerebraStillWorkspace.PromptsPath;
        _defaults = new()
        {
            [PromptKind.KnowledgeExtraction] = KnowledgeExtractionPrompt.SystemPrompt,
            [PromptKind.NarrativePlanning] = NarrativePlanningPrompt.SystemPrompt,
            [PromptKind.OutputGeneration] = OutputGenerationPrompt.SystemPrompt,
            [PromptKind.FigureDescription] = FigureDescriptionPrompt.SystemPrompt,
        };
    }

    /// <inheritdoc/>
    public string GetSystemPrompt(PromptKind kind)
    {
        lock (_gate)
            return _overrides.TryGetValue(kind, out var saved) ? saved : _defaults[kind];
    }

    /// <inheritdoc/>
    public string GetDefaultSystemPrompt(PromptKind kind) => _defaults[kind];

    /// <inheritdoc/>
    public string GetPromptVersion(PromptKind kind) =>
        IsOverridden(kind) ? TemplateVersion(kind) + "-user-edit" : TemplateVersion(kind);

    /// <inheritdoc/>
    public bool IsOverridden(PromptKind kind)
    {
        lock (_gate)
            return _overrides.ContainsKey(kind);
    }

    /// <inheritdoc/>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path))
            return;

        try
        {
            await using var stream = File.OpenRead(_path);
            var saved = await JsonSerializer.DeserializeAsync<Dictionary<PromptKind, string>>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            if (saved is null)
                return;

            lock (_gate)
            {
                _overrides.Clear();
                foreach (var (kind, text) in saved)
                    if (_defaults.ContainsKey(kind) && !string.IsNullOrWhiteSpace(text))
                        _overrides[kind] = text;
            }
        }
        catch (Exception ex)
        {
            // A corrupt override file must not break startup — keep the defaults and log.
            Debug.WriteLine($"Prompt overrides could not be loaded from '{_path}': {ex}");
        }
    }

    /// <inheritdoc/>
    public async Task SaveOverridesAsync(IReadOnlyDictionary<PromptKind, string?> overrides, CancellationToken cancellationToken = default)
    {
        var toPersist = new Dictionary<PromptKind, string>();
        foreach (var (kind, text) in overrides)
        {
            if (!_defaults.ContainsKey(kind))
                throw new ArgumentOutOfRangeException(nameof(overrides), kind, "Unknown prompt kind.");
            if (!string.IsNullOrWhiteSpace(text))
                toPersist[kind] = text; // null/whitespace = reset to default — never persist a blank system prompt
        }

        lock (_gate)
        {
            _overrides.Clear();
            foreach (var (kind, text) in toPersist)
                _overrides[kind] = text;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var stream = File.Create(_path);
        await JsonSerializer.SerializeAsync(stream, toPersist, JsonOptions, cancellationToken).ConfigureAwait(false);
    }

    private static string TemplateVersion(PromptKind kind) => kind switch
    {
        PromptKind.KnowledgeExtraction => KnowledgeExtractionPrompt.PromptVersion,
        PromptKind.NarrativePlanning => NarrativePlanningPrompt.PromptVersion,
        PromptKind.OutputGeneration => OutputGenerationPrompt.PromptVersion,
        PromptKind.FigureDescription => FigureDescriptionPrompt.PromptVersion,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}