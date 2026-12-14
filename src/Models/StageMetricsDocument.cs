using System.Text.Json.Serialization;

namespace CerebraStill.Models;

/// <summary>
/// Typed shape of a stage execution's Metrics JSON document (persistence.md: StageExecution.Metrics, JSONB).
/// Known counters are typed numbers; everything else ("execution statistics") stays open so metrics can evolve without migrations.
/// The column is mapped as one JSON blob by the persistence layer only — adding keys here must not require a database migration.
/// </summary>
public sealed class StageMetricsDocument
{
    [JsonPropertyName("tokens")]
    public long? Tokens { get; set; }

    [JsonPropertyName("concepts")]
    public int? Concepts { get; set; }

    [JsonPropertyName("relationships")]
    public int? Relationships { get; set; }

    [JsonPropertyName("nodes")]
    public int? Nodes { get; set; }

    [JsonPropertyName("edges")]
    public int? Edges { get; set; }

    /// <summary>true when the stage was resumed from a previously persisted artifact (input-hash match) instead of re-executing.</summary>
    [JsonPropertyName("resumed")]
    public bool? Resumed { get; set; }
}
