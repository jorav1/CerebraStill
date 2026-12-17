using System.Text;
using System.Text.Json;

namespace CerebraStill.Services.Llm;

/// <summary>
/// Parses LLM-produced JSON with progressive repair. Local models produce "almost OK" JSON often
/// enough — a markdown fence around valid JSON, prose before or after it, a trailing comma, a
/// comment, a raw control character inside a string — that one malformed response should not have
/// to burn a corrective retry or abort a run.
///
/// Order matters: content that parses strictly is returned untouched, so well-behaved models pay
/// nothing and nothing is ever "repaired" that did not need it. Only on failure does the input
/// widen: first with the serializer's own leniency (comments, trailing commas) plus escaping of
/// raw control characters inside strings (STJ has no built-in leniency for those), then by
/// extracting the outermost balanced JSON span, which also strips fences
/// and surrounding prose.
///
/// Deliberately out of scope: single-quoted strings and unquoted keys would need a real tokenizer
/// rewrite and risk corrupting legitimate content (apostrophes in prose); the corrective-retry
/// layer (<see cref="StructuredLlmRetry"/>) covers those.
/// Each intermediate rejection is recorded through the optional run logger, so a run that appears
/// stalled is still diagnosable from its log file.
/// </summary>
public static class StructuredJsonParser
{
    private static readonly JsonSerializerOptions LenientOptions = new()
    {
        PropertyNameCaseInsensitive = true, // matches the strict options callers pass in — LLM casing is not guaranteed.
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static T Parse<T>(string content, JsonSerializerOptions strictOptions)
    {
        JsonException lastError;
        try
        {
            return Deserialize<T>(content, strictOptions);
        }
        catch (JsonException ex)
        {
            lastError = ex;
        }

        try
        {
            return Deserialize<T>(EscapeControlCharacters(content), LenientOptions);
        }
        catch (JsonException ex)
        {
            lastError = ex;
        }

        var span = ExtractJsonSpan(content);
        if (span is not null)
        {
            try
            {
                return Deserialize<T>(EscapeControlCharacters(span), LenientOptions);
            }
            catch (JsonException ex)
            {
                lastError = ex;
            }
        }

        throw lastError;
    }

    private static T Deserialize<T>(string json, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<T>(json, options)!;

    /// <summary>
    /// Returns the outermost balanced {...} or [...] span in <paramref name="content"/>, ignoring
    /// brackets inside JSON strings — this strips markdown fences and surrounding prose. Null when
    /// no opener exists or the span never balances (an unrepairable fragment stays unrepairable).
    /// </summary>
    private static string? ExtractJsonSpan(string content)
    {
        var start = content.IndexOfAny(['{', '[']);
        if (start < 0)
            return null;

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < content.Length; i++)
        {
            var c = content[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                case '[':
                    depth++;
                    break;
                case '}':
                case ']':
                    depth--;
                    if (depth == 0)
                        return content[start..(i + 1)];
                    break;
            }
        }

        return null;
    }
    /// <summary>
    /// Escapes raw control characters (below 0x20) inside JSON strings as \u sequences —
    /// System.Text.Json has no built-in leniency for them, and reasoning models sometimes emit
    /// multi-line string values. Whitespace outside strings is untouched; the input is returned
    /// unchanged when there is nothing to escape.
    /// </summary>
    private static string EscapeControlCharacters(string content)
    {
        var inString = false;
        var escaped = false;
        var changed = false;
        var sb = new StringBuilder(content.Length);

        for (var i = 0; i < content.Length; i++)
        {
            var c = content[i];
            if (!inString)
            {
                if (c == '"') inString = true;
                sb.Append(c);
                continue;
            }

            if (escaped) { escaped = false; sb.Append(c); continue; }
            if (c == '\\') { escaped = true; sb.Append(c); continue; }
            if (c == '"') { inString = false; sb.Append(c); continue; }
            if (c >= 0x20) { sb.Append(c); continue; }

            changed = true;
            sb.Append(c switch
            {
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => $"\\u{(int)c:x4}",
            });
        }

        return changed ? sb.ToString() : content;
    }
}