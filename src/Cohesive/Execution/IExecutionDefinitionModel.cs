namespace Cohesive.Execution;

/// <summary>A declaration contributing one canonical document to an application's exact-reference catalog.</summary>
public interface IExecutionDefinitionModel
{
    /// <summary>The authoritative document; preparation is cached by the model.</summary>
    ExecutionDefinitionDocument Document { get; }
}

/// <summary>A group of authored execution documents available to offline composition and export.</summary>
/// <remarks>Read only from a completed declaration. Implementations may freeze authoring on first access.</remarks>
public interface IExecutionDocumentSource
{
    /// <summary>Returns the canonical declarations without preparing a storage or transport binding.</summary>
    IReadOnlyList<ExecutionDefinitionDocument> ExecutionDocuments { get; }
}
