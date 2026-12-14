namespace CerebraStill.Models;

/// <summary>
/// Kind of knowledge graph stored in a GraphDocument row (persistence.md, GraphDocuments.GraphType).
/// </summary>
public enum GraphType
{
    Structural = 0,
    Concept = 1,
    Theme = 2,
    Distillation = 3,
    Narrative = 4,
}
