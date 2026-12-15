using Cohesive.Relations.Execution;

namespace Cohesive.Storage.Materialization;

/// <summary>A generation-aware whole-value target. Replacing a key and repeating a successful
/// promotion must be idempotent. Promotion rejects an unexpected active generation.</summary>
public interface IPerInputIndexTarget<TInput, TResult>
{
    /// <summary>Stable exclusive destination namespace.</summary>
    MaterializationTargetId Id { get; }
    /// <summary>Ensure an isolated destination exists before any writes, including for an empty baseline.</summary>
    Task EnsureGenerationAsync(MaterializationGenerationId generation, CancellationToken ct);
    /// <summary>Replace the complete result at this input in this generation.</summary>
    Task ReplaceAsync(MaterializationGenerationId generation, TInput input, TResult result, CancellationToken ct);
    /// <summary>Atomically publish next from the expected previous generation; acknowledge an already applied cutover.</summary>
    Task PromoteAsync(MaterializationGenerationId? previous, MaterializationGenerationId next, CancellationToken ct);
}

/// <summary>Fields of an inner equality from a changed row to a parent carrying the page key.</summary>
public sealed record PerInputJoinKey(string ForeignKey, string ParentKey, string PageKey);

/// <summary>The executable per-input definition and the exact physical target it populates.</summary>
public sealed class PerInputIndexBinding<TInput, TResult> where TInput : notnull
{
    readonly Dictionary<QualifiedShapeId, FieldPath> keys;
    readonly Dictionary<(QualifiedShapeId, QualifiedShapeId), PerInputJoinKey> joins;
    readonly HashSet<QualifiedShapeId> sources;

    internal PerInputIndexBinding(MaterializationId id, string fingerprint, IRelationQueryReader<TInput, TResult> reader,
        Func<CancellationToken, IAsyncEnumerable<TInput>> inputs, IPerInputIndexTarget<TInput, TResult> target,
        Dictionary<QualifiedShapeId, FieldPath> keys, HashSet<QualifiedShapeId> sources,
        Dictionary<(QualifiedShapeId, QualifiedShapeId), PerInputJoinKey> joins) =>
        (Id, Fingerprint, Reader, Inputs, Target, this.keys, this.sources, this.joins) = (id, fingerprint, reader, inputs, target, keys, sources, joins);

    /// <summary>Logical declaration identity.</summary>
    public MaterializationId Id { get; }
    /// <summary>Fingerprint of the canonical query definition.</summary>
    public string Fingerprint { get; }
    /// <summary>Reader for the exact declared query.</summary>
    public IRelationQueryReader<TInput, TResult> Reader { get; }
    /// <summary>Enumerates the unique and complete baseline keys.</summary>
    public Func<CancellationToken, IAsyncEnumerable<TInput>> Inputs { get; }
    /// <summary>External generation target.</summary>
    public IPerInputIndexTarget<TInput, TResult> Target { get; }
    /// <summary>Number of distinct source shapes requiring a change policy.</summary>
    public int SourceCount => sources.Count;

    /// <summary>Validate a typed source and resolve its declared shape.</summary>
    public QualifiedShapeId Source<T>() where T : class =>
        sources.Contains(PublicationSource<T>.Shape) ? PublicationSource<T>.Shape :
            throw new ArgumentException($"Unknown index source '{typeof(T)}'.");

    /// <summary>Require a single proven inner join to a filtered, input-keyed parent.</summary>
    public PerInputJoinKey JoinKey<TSource, TParent>() where TSource : class where TParent : class =>
        joins.TryGetValue((Source<TSource>(), Source<TParent>()), out var join) ? join :
            throw new NotSupportedException($"No proven page-key join from '{typeof(TSource)}' to '{typeof(TParent)}'.");

    /// <summary>Resolve a stored key for transaction-time before/after capture. Lookup routes require a cut-aware feed.</summary>
    public string DirectKey<T>() where T : class =>
        keys.TryGetValue(Source<T>(), out var path) && path.TryGetDirectFieldName(out var field) ? field :
            throw new NotSupportedException($"Source '{typeof(T)}' has no direct stored input key.");
}
