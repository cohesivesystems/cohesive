namespace Cohesive.Api.Execution.Services;

/// <summary>Committed progress and the last requested per-worker rate.</summary>
/// <param name="BatchId">Stable batch identity.</param>
/// <param name="State">Running, Paused or Completed.</param>
/// <param name="Imported">Committed rows.</param>
/// <param name="Total">Rows in the immutable batch.</param>
/// <param name="RowsPerSecond">Configured ceiling for this worker.</param>
public sealed record StagedImportStatus(string BatchId, string State, int Imported, int Total, int RowsPerSecond);

/// <summary>Control one staged import per input type. The application authorizes access to the batch.</summary>
/// <typeparam name="T">Command input selecting the import.</typeparam>
public interface IStagedImport<T>
{
    /// <summary>Maximum allowed rows per second.</summary>
    int MaximumRate { get; }

    /// <summary>Read committed progress.</summary>
    /// <param name="batch">Batch key.</param>
    /// <param name="ct">Request cancellation.</param>
    /// <returns>Current status, or null for an unknown job.</returns>
    Task<StagedImportStatus?> StatusAsync(string batch, CancellationToken ct = default);

    /// <summary>Start an import or change its rate without resuming a pause.</summary>
    /// <param name="batch">Batch key.</param>
    /// <param name="rate">Rows per second.</param>
    /// <param name="ct">Request cancellation.</param>
    /// <returns>Committed status, or null for a missing batch.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Rate outside 1 through MaximumRate.</exception>
    Task<StagedImportStatus?> StartOrUpdateAsync(string batch, int rate, CancellationToken ct = default);

    /// <summary>Pause or resume an existing import.</summary>
    /// <param name="batch">Batch key.</param>
    /// <param name="paused">True to pause.</param>
    /// <param name="ct">Request cancellation.</param>
    /// <returns>Committed status, or null for an unknown job.</returns>
    Task<StagedImportStatus?> SetPausedAsync(string batch, bool paused, CancellationToken ct = default);
}
