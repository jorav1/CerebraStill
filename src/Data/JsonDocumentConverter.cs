using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CerebraStill.Data;

/// <summary>
/// The single place JSON documents are serialized: converts a typed document to one TEXT column and back.
/// This keeps JSONB/TEXT storage detail inside the persistence layer — the rest of the app only deals with typed objects.
/// shortcut: EF compares converted string values for change tracking — reassign the whole document to mark it changed; upgrade to owned-JSON mapping only if in-place document mutation is ever required.
/// </summary>
public sealed class JsonDocumentConverter<TSource> : ValueConverter<TSource?, string?>
    where TSource : class
{
    public JsonDocumentConverter()
        : base(
            value => value == null ? null : JsonSerializer.Serialize(value),
            json => json == null ? null : JsonSerializer.Deserialize<TSource?>(json))
    {
    }
}