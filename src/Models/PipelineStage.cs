namespace CerebraStill.Models;

/// <summary>
/// The stages of the deterministic pipeline, in execution order (see README "How it works").
/// Members mirror the README flow diagram. Values are persisted as plain integers on stage rows — do not reorder without a migration decision.
/// </summary>
public enum PipelineStage
{
    DocumentParsing = 0,
    SemanticChunking = 1,
    KnowledgeExtraction = 2,
    KnowledgeGraphConstruction = 3,
    GraphAnalysis = 4,
    ProgressiveDistillation = 5,
    NarrativePlanning = 6,
    OutputGeneration = 7,
}
