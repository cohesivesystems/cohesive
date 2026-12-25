namespace Cohesive.Storage;

/// <summary>Private, offline repair from committed replacements. Never invokes commands or publishes effects.</summary>
/// <remarks>Stop writers before repair. The complete stream, policy and schema must survive.</remarks>
public interface IEntityRecovery
{
    /// <summary>Validate all requested streams and recreate missing current records atomically.</summary>
    /// <param name="partition">Exact storage partition.</param>
    /// <param name="ids">Distinct subject identifiers in that partition, within the placement batch limit.</param>
    /// <param name="cancellationToken">Cancellation before commit.</param>
    /// <returns>Number of recreated records. Matching current records are never rewritten.</returns>
    /// <exception cref="ArgumentException">The request is empty, invalid or too large.</exception>
    /// <exception cref="InvalidOperationException">History is missing, inconsistent or disagrees with current state.</exception>
    Task<int> RestoreAsync(string partition, IReadOnlyList<string> ids, CancellationToken cancellationToken = default);
}
