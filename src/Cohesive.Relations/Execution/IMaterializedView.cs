namespace Cohesive.Relations.Execution;

/// <summary>A materialized document relation with string root keys. The caller owns the backing sessions.</summary>
public interface IMaterializedView<TDocument> where TDocument : class
{
    /// <summary>Prepare the view store before use.</summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>Build or resume a generation and return the number of roots processed.</summary>
    Task<long> BackfillAsync(CancellationToken ct = default);

    /// <summary>Read a published document, returning null for a missing root.</summary>
    Task<TDocument?> GetAsync(string root, CancellationToken ct = default);

    /// <summary>Deliver a committed change using its physical input type. Return zero without
    /// accessing storage for an unrelated type, otherwise return the affected root count.</summary>
    Task<long> ApplyAsync<T>(T? before, T? after, CancellationToken ct = default) where T : class;
}
