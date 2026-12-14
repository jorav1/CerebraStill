namespace CerebraStill.Models;

/// <summary>
/// Typed shape of a graph document's Graph JSON blob (persistence.md: GraphDocument.Graph, JSONB).
/// Holds the complete serialized graph — never split across relational tables.
/// The persisted document shape is exactly the graph shape: GraphData is a <see cref="KnowledgeGraph"/>,
/// kept as its own type so the EF converter names the storage contract (this refinement was reserved
/// here for the Graph Construction ticket and required no database migration — the column is one JSON blob).
/// </summary>
public sealed class GraphData : KnowledgeGraph
{
}
