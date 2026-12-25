using Npgsql;
using Cohesive.Storage;
using Cohesive.Model;
using Cohesive.Transitions.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;
using Cohesive.Relations.Execution;
using Cohesive.Relations.Realization;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Adapters.Postgres;

/// <summary>Native PostgreSQL entity attachments shared by repositories and queries on one explicitly bound database.</summary>
/// <remarks>Bind an offline mapping snapshot at host composition, then retain its repositories and prepared query readers.
/// Query prepares once per call; no invocation result cache is introduced.
/// No connections are opened during preparation. No provider-neutral facade or global cache is introduced.</remarks>
public sealed partial class PostgresPersistenceRegistration
{
    readonly PostgresNpgsqlRuntimeBinding runtime;
    readonly PostgresPersistenceBindings bindings;
    internal PostgresNpgsqlRuntimeBinding Runtime => runtime;
    Dictionary<QualifiedShapeId, (EntityDefinition Entity, PostgresEntityRepositoryMapping Mapping)> tables => bindings.Tables;

    internal PostgresPersistenceRegistration(PostgresNpgsqlRuntimeBinding runtime, PostgresPersistenceBindings bindings)
    { this.runtime = runtime; this.bindings = bindings; }

    /// <summary>Exact immutable mappings from which this native runtime was bound.</summary>
    public PostgresPersistenceBindings Bindings => bindings;

    /// <summary>Check entity mappings on the bound database without creating tables or running preparation callbacks.</summary>
    /// <remarks>Explicit product schemas retain their full admission rules. Plain repository mappings own
    /// their mapped columns, observation version and unique key only. Other app or worker columns may coexist.
    /// Separately validate read tables and optional attachments.</remarks>
    /// <exception cref="InvalidOperationException">No entity mappings were registered.</exception>
    /// <exception cref="PostgresSchemaValidationException">The first incompatible table, column or key.</exception>
    /// <exception cref="Npgsql.NpgsqlException">Catalog access failed.</exception>
    public Task ValidateMappingsAsync(CancellationToken cancellationToken = default)
    {
        if (tables.Count == 0)
            throw new InvalidOperationException("Register at least one entity to validate its mapping.");
        return bindings.ProductSchema is { } owned
            ? owned.ValidateAsync(runtime.DataSource, cancellationToken)
            : new PostgresEntitySchema(tables, null).ValidateMappingsAsync(runtime.DataSource, cancellationToken);
    }

    /// <summary>Creates a repository from the same entity attachment used by query preparation.</summary>
    /// <typeparam name="T">Canonical entity state type.</typeparam>
    /// <param name="entity">Exact entity handle registered on this persistence binding.</param>
    /// <param name="selectEntityId">Optional explicit typed-write identity selector; otherwise compiled from the registered canonical identity field at setup.</param>
    /// <param name="selectVersion">Optional typed-write semantic version selector; otherwise existing Version/zero conventions apply.</param>
    /// <param name="transitionReceipts">Optional schema-validated receipt storage bound to this same native data source.</param>
    /// <param name="stateHistory">Optional schema-validated authority and history attachment on this data source.</param>
    /// <returns>A repository using the registered mapping and caller-owned native data source.</returns>
    /// <exception cref="ArgumentNullException">Entity is null.</exception>
    /// <exception cref="InvalidOperationException">The exact entity definition has not been registered, or its identity cannot be mapped to one readable property.</exception>
    public IEntityRepository<T> Repository<T>(DomainEntity<T> entity,
        Func<T, string>? selectEntityId = null, Func<T, long>? selectVersion = null,
        PostgresTransitionReceiptStorage? transitionReceipts = null, PostgresEntityHistoryStorage? stateHistory = null) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!tables.TryGetValue(entity.Definition.StateShape.QualifiedId, out var attachment)
            || !ReferenceEquals(attachment.Entity, entity.Definition))
            throw new InvalidOperationException("Register this exact entity before creating its repository.");
        return new TypedEntityRepository<T>(new PostgresEntityRepository(attachment.Entity, runtime, attachment.Mapping, transitionReceipts, HistoryFor(attachment.Entity.StateShape.QualifiedId, stateHistory)),
            selectEntityId, selectVersion);
    }

    /// <summary>Resolves an untyped repository from an exact entity observation contract in these mappings.</summary>
    /// <param name="observation">Required canonical entity observation.</param>
    /// <param name="transitionReceipts">Optional schema-validated receipt storage on this data source.</param>
    /// <param name="stateHistory">Optional schema-validated authority and history attachment on this data source.</param>
    /// <returns>A repository retaining the registered entity authority and native mapping.</returns>
    /// <exception cref="InvalidOperationException">No unique exact mapping exists.</exception>
    public IEntityRepository Repository(ValueContract observation, PostgresTransitionReceiptStorage? transitionReceipts = null, PostgresEntityHistoryStorage? stateHistory = null)
        => ResolveRepository(observation, transitionReceipts, stateHistory);

    PostgresEntityRepository ResolveRepository(ValueContract observation, PostgresTransitionReceiptStorage? transitionReceipts = null,
        PostgresEntityHistoryStorage? stateHistory = null)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var matches = tables.Values.Where(item => ValueContract.FromShape(item.Entity.Shape) == observation).ToArray();
        if (matches.Length != 1)
            throw new InvalidOperationException("Exactly one registered entity mapping must match the observation contract.");
        var attachment = matches[0];
        return new PostgresEntityRepository(attachment.Entity, runtime, attachment.Mapping, transitionReceipts, HistoryFor(attachment.Entity.StateShape.QualifiedId, stateHistory));
    }

    /// <summary>Prepare a direct array ending in Take, using its canonical limit as the result row budget.</summary>
    /// <exception cref="ArgumentException">The query has no terminal page. Supply an explicit maximumRows instead.</exception>
    public PostgresQueryReader<TInput, TRow[]> Query<TInput, TRow>(RelationQuery<TInput, TRow[]> query,
        long maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!query.IsDirectRowArray ||
            query.CompilationRequest.DefinitionDocument.Definition is not QueryDefinition
                { Results: [RowsQueryResultDefinition result] } definition ||
            definition.Body.Nodes.Single(node => node.Id == result.Input) is not PageQueryNode page)
            throw new ArgumentException("End the direct array query with Take or specify maximumRows.", nameof(query));
        return Query(query, page.Page.Limit, maximumBytes);
    }

    /// <summary>Validates and prepares a typed query using the existing static, placement and native compilers.</summary>
    /// <typeparam name="TInput">Invocation type.</typeparam>
    /// <typeparam name="TResult">Application result type.</typeparam>
    /// <param name="query">Backend-independent query and local presentation projection.</param>
    /// <param name="maximumRows">Complete-result row bound.</param>
    /// <param name="maximumBytes">Decoded scalar byte bound.</param>
    /// <returns>A reusable typed reader with an inspectable native artifact.</returns>
    /// <exception cref="ArgumentNullException">Query is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A result bound is invalid.</exception>
    /// <exception cref="NotSupportedException">The artifact requires unsupported temporal execution.</exception>
    /// <exception cref="RelationQueryPreparationException">Semantic compilation fails.</exception>
    /// <exception cref="PostgresQueryPreparationException">Native compilation fails; original results are retained.</exception>
    /// <exception cref="InvalidOperationException">An input shape has no registered native mapping.</exception>
    /// <exception cref="RelationQueryArtifactAuthoringException">Placement or binding is invalid.</exception>
    public PostgresQueryReader<TInput, TResult> Query<TInput, TResult>(RelationQuery<TInput, TResult> query,
        int maximumRows, long maximumBytes)
    {
        return Query(query, maximumRows, maximumBytes, PostgresNpgsqlTemporalSemantics.Unsupported);
    }

    /// <summary>Prepare typed PostgreSQL rows whose time values follow the explicitly declared provider semantics.</summary>
    public PostgresQueryReader<TInput, TResult> Query<TInput, TResult>(RelationQuery<TInput, TResult> query,
        int maximumRows, long maximumBytes, PostgresNpgsqlTemporalSemantics temporalSemantics)
    {
        ArgumentNullException.ThrowIfNull(query);
        var rows = new PostgresQueryRowsReader(bindings.Prepare(query.CompilationRequest), runtime, maximumRows, maximumBytes,
            temporalSemantics, query.ClassifiesMatches);
        return new(this, query, rows);
    }

    /// <summary>Allow the reader to construct child DTOs during bounded PostgreSQL decoding.</summary>
    /// <remarks>Child constructors must be pure, preserve all supplied property values and tolerate
    /// construction in provider order, including duplicates and results later rejected by a limit.
    /// Unsupported shapes use the ordinary buffered projection. No partial result escapes.</remarks>
    /// <param name="query">Canonical nested query with value-preserving child DTOs.</param>
    /// <param name="maximumRows">Complete-result row bound.</param>
    /// <param name="maximumBytes">Decoded scalar byte bound including presence flags.</param>
    /// <returns>A reusable reader reporting its selected strategy through UsesStreamingProjection.</returns>
    public PostgresQueryReader<TInput, TResult> QueryWithStreamingProjection<TInput, TResult>(
        RelationQuery<TInput, TResult> query, int maximumRows, long maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(query);
        var rows = new PostgresQueryRowsReader(bindings.Prepare(query.CompilationRequest), runtime, maximumRows, maximumBytes);
        return new(this, query, rows, stream: true);
    }

    /// <summary>Prepares a canonical row query, including a derived subplan, using native PostgreSQL compilation.</summary>
    /// <param name="request">Exact query and semantic snapshots.</param>
    /// <param name="maximumRows">Complete-result row limit; overflow fails.</param>
    /// <param name="maximumBytes">Complete decoded scalar-value byte limit.</param>
    /// <returns>A plan-affine reader retaining its native artifact.</returns>
    /// <exception cref="RelationQueryPreparationException">Semantic compilation fails.</exception>
    /// <exception cref="PostgresQueryPreparationException">Native compilation fails.</exception>
    /// <exception cref="ArgumentNullException">Request is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A result bound is invalid.</exception>
    /// <exception cref="NotSupportedException">The artifact requires unsupported temporal execution.</exception>
    /// <exception cref="InvalidOperationException">An input shape has no registered mapping.</exception>
    /// <exception cref="RelationQueryArtifactAuthoringException">Placement or storage binding is invalid.</exception>
    /// <exception cref="ArgumentException">Runtime affinity is invalid.</exception>
    public PostgresQueryRowsReader Prepare(RelationQueryCompilationRequest request, int maximumRows, long maximumBytes)
    {
        return new PostgresQueryRowsReader(bindings.Prepare(request), runtime, maximumRows, maximumBytes);
    }
}

/// <summary>A typed execution binding to one prepared native query; safe for concurrent reads.</summary>
/// <typeparam name="TInput">Invocation parameter type.</typeparam>
/// <typeparam name="TResult">Application result type.</typeparam>
public sealed class PostgresQueryReader<TInput, TResult> : IRelationQueryReader<TInput, TResult>
{
    /// <inheritdoc />
    public RelationQueryConsistency Consistency => RelationQueryConsistency.SingleSnapshot;
    sealed record Prepared(PostgresPersistenceRegistration Registration, RelationQuery<TInput, TResult> Definition,
        PostgresQueryRowsReader Rows, PostgresNestedProjection<TResult>? Projection,
        PostgresArrayProjection<TResult>? ArrayProjection);

    internal PostgresPersistenceRegistration Registration => prepared.Registration;
    readonly Prepared prepared;
    readonly bool requireCompiled;
    PostgresQueryRowsReader rows => prepared.Rows;
    PostgresNestedProjection<TResult>? projection => prepared.Projection;

    internal PostgresArrayProjection<TResult>? ArrayProjection => prepared.ArrayProjection;

    /// <summary>Whether preparation bound a nested or direct-array DTO factory. Unsupported rows retain canonical assembly.</summary>
    public bool HasCompiledProjection => projection is not null || ArrayProjection is not null;

    /// <summary>True when admitted children can be constructed directly into the final list.</summary>
    public bool UsesStreamingProjection => projection?.CanStream == true;

    /// <inheritdoc />
    public RelationQuery<TInput, TResult> Definition => prepared.Definition;
    /// <summary>Retains the exact definition and execution artifacts produced together by registration.</summary>
    /// <param name="registration">Registration owning the prepared query and its transaction scopes.</param>
    /// <param name="query">Canonical query authority and local result projection.</param>
    /// <param name="rows">Complete-row execution binding prepared for the artifact.</param>
    /// <param name="stream">Permit early value-preserving child construction.</param>
    internal PostgresQueryReader(PostgresPersistenceRegistration registration, RelationQuery<TInput, TResult> query,
        PostgresQueryRowsReader rows, bool stream = false)
        : this(new Prepared(registration, query, rows, rows.PrepareProjection(query, stream),
            PostgresArrayProjection<TResult>.Prepare(query, rows.Artifact)), false)
    {
        if (!HasCompiledProjection) PostgresProjectionEvents.Log.Declined("CompiledProjectionUnavailable");
        else if (stream && !UsesStreamingProjection) PostgresProjectionEvents.Log.Declined("StreamingUnavailable");
    }

    PostgresQueryReader(Prepared prepared, bool requireCompiled)
    {
        this.prepared = prepared;
        this.requireCompiled = requireCompiled;
    }

    /// <summary>Return a reader that never delegates rejected results to canonical assembly.</summary>
    /// <remarks>The original reader and its delegates remain unchanged. The requirement applies
    /// to ordinary reads, transactions and JSON delegates prepared from the returned reader.
    /// It does not require a particular SQL or decoding optimization.</remarks>
    /// <returns>A reader sharing this reader's prepared plan and result budgets.</returns>
    /// <exception cref="NotSupportedException">No compiled projection was prepared.</exception>
    /// <exception cref="PostgresProjectionRejectedException">A subsequent read requires canonical assembly.</exception>
    public PostgresQueryReader<TInput, TResult> RequireCompiledProjection()
    {
        if (!HasCompiledProjection) throw new NotSupportedException("This query has no compiled projection.");
        return requireCompiled ? this : new(prepared, requireCompiled: true);
    }

    // All DTO and Web JSON paths share the same policy at the sole canonical handoff.
    internal TResult AssembleFallback(PostgresNpgsqlCommandResult raw, PostgresProjectionRejection reason)
    {
        if (HasCompiledProjection) PostgresProjectionEvents.Log.Rejected(reason);
        if (requireCompiled) throw new PostgresProjectionRejectedException(reason);
        return Definition.AssembleResult(rows.Observe(raw));
    }

    /// <summary>Prepared artifact, retained for inspection and provenance.</summary>
    public PostgresRelationQueryCompiledArtifact Artifact => rows.Artifact;
    /// <summary>Execute the same bounded typed query inside the registration's current local transaction.</summary>
    public Task<TResult> ReadAsync(PostgresLocalTransaction scope, TInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return ReadAsync(scope.Borrow(prepared.Registration), input, cancellationToken);
    }

    /// <summary>Read using the snapshot of an active caller-owned transaction on the mapped database.</summary>
    /// <remarks>The caller selects the database and owns transaction lifetime, commit and rollback.</remarks>
    public async Task<TResult> ReadAsync(NpgsqlTransaction transaction, TInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return await rows.ReadTypedAsync(this, projection, input, transaction, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lease one connection for a bounded sequence of independent typed reads.</summary>
    /// <param name="cancellationToken">Cancels acquisition from the registration's pool.</param>
    /// <returns>An exclusive session. Await each read before the next and dispose promptly.</returns>
    /// <remarks>Each invocation binds fresh inputs and enforces the reader's limits and projection
    /// policy. This does not open a transaction or pin a snapshot. Session state persists across
    /// calls, so use only within one trust boundary and leave pool capacity for other callers.</remarks>
    /// <exception cref="InvalidOperationException">An ambient transaction is present.</exception>
    public async Task<PostgresQuerySession<TInput, TResult>> OpenReadSessionAsync(CancellationToken cancellationToken = default)
    {
        var command = await rows.OpenReadCommandAsync(null, cancellationToken).ConfigureAwait(false);
        return new(new([command]), (slot, input, token) =>
            rows.ReadTypedAsync(this, projection, input, null, token, slot));
    }

    /// <summary>Prepares a Web-default JSON reader that skips constructing child DTOs.</summary>
    /// <remarks>Opt in only for transparent DTOs whose constructors preserve the mapped values
    /// without side effects. The delegate returns null for a missing parent. Bytes are buffered
    /// until the complete result has passed identity, presence and provider budget checks.</remarks>
    /// <returns>A concurrent reader accepting an input and cancellation token.</returns>
    /// <exception cref="NotSupportedException">The streaming projection cannot be represented by this writer.</exception>
    public Func<TInput, CancellationToken, Task<PostgresWebJson?>> PrepareWebJson() => PrepareWebJson(false);

    /// <summary>Prepares the streaming JSON writer with optional parent factoring.</summary>
    /// <param name="factorParent">Group equal parent fields and transfer aligned child arrays.
    /// Finite provider byte budgets retain the sequential decoder.</param>
    /// <returns>The same complete JSON contract as PrepareWebJson().</returns>
    public Func<TInput, CancellationToken, Task<PostgresWebJson?>> PrepareWebJson(bool factorParent)
    {
        var factor = factorParent && projection is not null ? rows.PrepareFactoring(projection.ParentSlots()) : null;
        if (factorParent && factor is null) PostgresProjectionEvents.Log.Declined("FactoringUnavailable");
        var writer = projection?.PrepareJson(factor is not null) ?? throw new NotSupportedException(
            "Web JSON requires a streaming single-parent projection with one collection of up to seven scalar fields.");
        return (input, token) => rows.ReadJsonAsync(this, writer, input, token, factor);
    }

    /// <summary>Stream the parent once when the query fixes its entire mapped primary key.</summary>
    /// <remarks>Requires the mapped partition and identity key to be enforced in PostgreSQL.
    /// Unproven queries and finite byte budgets retain the ordinary Web JSON reader.</remarks>
    /// <param name="omitRepeatedFields">Emit parent values only on the first wire row.
    /// When false, keep the original SQL and decode the parent just once.</param>
    /// <returns>A reusable reader with the same contract as PrepareWebJson().</returns>
    public Func<TInput, CancellationToken, Task<PostgresWebJson?>> PrepareKeyedWebJson(bool omitRepeatedFields = true) =>
        PrepareKeyedWebJson(omitRepeatedFields, inferPresence: false);

    /// <summary>Prepare a keyed reader with optional elimination of redundant outer join markers.</summary>
    /// <param name="omitRepeatedFields">Send the parent values only on the first row.</param>
    /// <param name="inferPresence">Use direct NOT NULL fields to infer presence when every marker
    /// has a witness in the mapped product schema. Requires enforced database constraints.
    /// Eligible repeated-parent queries also inline the joins. Use the three-argument overload to opt out.</param>
    /// <returns>A reusable reader with the same contract as PrepareWebJson().</returns>
    public Func<TInput, CancellationToken, Task<PostgresWebJson?>> PrepareKeyedWebJson(bool omitRepeatedFields, bool inferPresence) =>
        PrepareKeyedWebJson(omitRepeatedFields, inferPresence, InlineByDefault(omitRepeatedFields, inferPresence));

    static bool InlineByDefault(bool omitRepeatedFields, bool inferPresence) => inferPresence && !omitRepeatedFields;

    /// <summary>Prepare a keyed reader with optional direct projection over a chain of joins.</summary>
    /// <param name="omitRepeatedFields">Send parent fields only on the first row.</param>
    /// <param name="inferPresence">Infer join presence from enforced non-nullable fields when possible.</param>
    /// <param name="flattenJoins">Inline eligible projections when presence is inferred and parent fields repeat.</param>
    /// <returns>A reusable reader. Unsupported shapes retain their existing SQL.</returns>
    public Func<TInput, CancellationToken, Task<PostgresWebJson?>> PrepareKeyedWebJson(
        bool omitRepeatedFields, bool inferPresence, bool flattenJoins)
    {
        var (writer, singleton) = PrepareKeyed(omitRepeatedFields, inferPresence, flattenJoins);
        return (input, token) => rows.ReadJsonAsync(this, writer, input, token, null, singleton);
    }

    /// <summary>Lease one connection for a bounded sequence of independent keyed JSON reads.</summary>
    /// <param name="omitRepeatedFields">Send parent fields only on the first row.</param>
    /// <param name="inferPresence">Allow inferred presence and eligible join inlining on an enforced schema.</param>
    /// <param name="cancellationToken">Cancels pool acquisition.</param>
    /// <returns>An exclusively owned session. Dispose it before the data source.</returns>
    /// <remarks>One statement snapshot per call. There is no transaction, retry or result cache.
    /// Only use within one trust boundary. Server session state persists until disposal.</remarks>
    public Task<PostgresWebJsonSession<TInput>> OpenKeyedWebJsonSessionAsync(
        bool omitRepeatedFields = true, bool inferPresence = false, CancellationToken cancellationToken = default) =>
        OpenParallelKeyedWebJsonSessionAsync(1, omitRepeatedFields, inferPresence, cancellationToken);

    /// <summary>Reserve one connection per concurrent keyed read for a bounded operation.</summary>
    /// <param name="concurrency">Positive number of slots. Leave pool capacity for other operations.</param>
    /// <param name="omitRepeatedFields">Send parent fields only on the first row.</param>
    /// <param name="inferPresence">Allow inferred presence and join inlining on an enforced schema.</param>
    /// <param name="cancellationToken">Cancels acquisition, returning any partial lease.</param>
    /// <returns>A session that rejects excess calls immediately. Dispose after all reads finish.</returns>
    /// <remarks>Only use within one trust boundary. Each call executes a fresh statement. Session
    /// state persists until disposal. Reserve capacity before starting work and avoid competing group
    /// acquisitions on a small pool. Acquisition can time out if other operations hold connections.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">Invalid concurrency or larger than the pool.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is present.</exception>
    public Task<PostgresWebJsonSession<TInput>> OpenParallelKeyedWebJsonSessionAsync(
        int concurrency, bool omitRepeatedFields = true, bool inferPresence = false, CancellationToken cancellationToken = default) =>
        OpenQueuedKeyedWebJsonSessionAsync(concurrency, 0, omitRepeatedFields, inferPresence, cancellationToken);

    /// <summary>Limit concurrent database reads and let a bounded number of callers wait for a slot.</summary>
    /// <param name="concurrency">Positive number of connections held until session disposal.</param>
    /// <param name="maxQueuedReads">Maximum extra calls admitted. Zero retains immediate rejection.</param>
    /// <param name="omitRepeatedFields">Send parent fields only on the first row.</param>
    /// <param name="inferPresence">Allow inferred presence on an enforced schema.</param>
    /// <param name="cancellationToken">Cancels connection acquisition, returning any partial lease.</param>
    /// <returns>A session with independent statement snapshots taken after admission to a slot.</returns>
    /// <remarks>Use within a single trust boundary. Session state persists until disposal. Waiting adds
    /// latency and can reduce throughput. Pass each caller's deadline to ReadAsync to bound the wait.
    /// A call above the combined limit fails immediately. Finish all calls before disposing.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">Invalid concurrency or negative queue bound.</exception>
    /// <exception cref="InvalidOperationException">An ambient transaction is present.</exception>
    public async Task<PostgresWebJsonSession<TInput>> OpenQueuedKeyedWebJsonSessionAsync(
        int concurrency, int maxQueuedReads, bool omitRepeatedFields = true, bool inferPresence = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxQueuedReads);
        rows.ValidateReadConcurrency(concurrency);
        var (writer, singleton) = PrepareKeyed(omitRepeatedFields, inferPresence, InlineByDefault(omitRepeatedFields, inferPresence));
        var commands = new Stack<NpgsqlCommand>();
        try
        {
            while (commands.Count < concurrency)
            {
                var command = await rows.OpenReadCommandAsync(singleton, cancellationToken).ConfigureAwait(false);
                commands.Push(command);
            }
            return new(commands, (command, input, token) =>
                rows.ReadJsonAsync(this, writer, input, token, null, singleton, command), maxQueuedReads);
        }
        catch
        {
            await PostgresQuerySession<TInput, PostgresWebJson?>.ReleaseAsync(commands).ConfigureAwait(false);
            throw;
        }
    }

    (PostgresNestedProjection<TResult>.JsonPlan Writer, PostgresSingletonProjection? Singleton)
        PrepareKeyed(bool omitRepeatedFields, bool inferPresence, bool flattenJoins)
    {
        PostgresSingletonProjection? singleton = null;
        if (projection is not { CanStream: true, HasUnconditionalParent: true })
            PostgresProjectionEvents.Log.Declined("KeyedParentUnavailable");
        else
        {
            singleton = rows.PrepareSingleton(prepared.Registration.Bindings, Definition.CompilationRequest.DefinitionDocument.Definition.Body,
                projection.ParentSlots(), projection.ParentIdentity, omitRepeatedFields, inferPresence, flattenJoins);
            if (singleton is null) PostgresProjectionEvents.Log.Declined("KeyedLookupUnavailable");
            else
            {
                if (inferPresence && singleton.PresenceSources.Length == 0) PostgresProjectionEvents.Log.Declined("PresenceInferenceUnavailable");
                if (flattenJoins && !singleton.Flattened) PostgresProjectionEvents.Log.Declined("FlatteningUnavailable");
            }
        }
        var writer = projection?.PrepareJson(singleton: singleton)
            ?? throw new NotSupportedException("Web JSON requires a streaming single-parent projection with one collection of up to seven scalar fields.");
        return (writer, singleton);
    }

    /// <summary>Executes the bounded native query and materializes its declared result.</summary>
    /// <param name="input">Value for the declared canonical parameter.</param>
    /// <param name="cancellationToken">Cancellation for native IO.</param>
    /// <returns>The query's typed result, including its declared empty-result policy.</returns>
    /// <remarks>No compilation or retry occurs here. Provider, validation and result-projection failures propagate.</remarks>
    public Task<TResult> ReadAsync(TInput input, CancellationToken cancellationToken = default) =>
        ReadOnceAsync(input, cancellationToken).AsTask();

    /// <summary>Execute the prepared query for a caller that awaits the result exactly once.</summary>
    /// <param name="input">Value for the declared canonical parameter.</param>
    /// <param name="cancellationToken">Cancels native I/O.</param>
    /// <returns>The same bounded result as <see cref="ReadAsync(TInput, CancellationToken)"/>.</returns>
    /// <remarks>Await the returned value directly and only once. Its backing state may be
    /// pooled. Use <see cref="ReadAsync(TInput, CancellationToken)"/> to store, share or
    /// await the same operation multiple times. Each call starts an independent read.</remarks>
    public ValueTask<TResult> ReadOnceAsync(TInput input, CancellationToken cancellationToken = default) =>
        rows.ReadTypedAsync(this, projection, input, null, cancellationToken);
}

/// <summary>A strict reader could not admit a complete result through its compiled projection.</summary>
public sealed class PostgresProjectionRejectedException : InvalidOperationException
{
    internal PostgresProjectionRejectedException(PostgresProjectionRejection reason)
        : base($"Compiled PostgreSQL projection rejected the result ({reason}). Canonical fallback is disabled.") => Reason = reason;

    /// <summary>Admission failure without provider values or user data.</summary>
    public PostgresProjectionRejection Reason { get; }
}

/// <summary>Registration failed to prepare a query, retaining exact compiler diagnostics.</summary>
public sealed class PostgresQueryPreparationException : PreparationException
{
    internal PostgresQueryPreparationException(RelationQueryCompilationResult compilation, PostgresRelationQueryCompilationResult? native)
        : base(native is null ? "semantic" : "native", native is null ? "postgres.preparation.semantic" : "postgres.preparation.native", "PostgreSQL query preparation failed: " + string.Join("; ", native is null
            ? compilation.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")
            : native.Diagnostics.Select(diagnostic => $"{diagnostic.Code}: {diagnostic.Message}")))
    {
        Compilation = compilation;
        NativeCompilation = native;
    }
    /// <summary>Static compilation evidence and structured diagnostics.</summary>
    public RelationQueryCompilationResult Compilation { get; }
    /// <summary>Native compilation evidence when that phase was reached.</summary>
    public PostgresRelationQueryCompilationResult? NativeCompilation { get; }
}
