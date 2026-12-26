using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.IR;
using Cohesive.Transitions.Machines;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceRegistration
{
    /// <summary>Prepare an existing-row state transition for application inside a local PostgreSQL transaction.</summary>
    /// <typeparam name="TEntity">Mapped state.</typeparam>
    /// <typeparam name="TInput">Command input.</typeparam>
    /// <typeparam name="TOutcome">Business outcome.</typeparam>
    /// <param name="entity">Existing entity on this registration.</param>
    /// <param name="transition">State-only change or one derived fact registered with Record.
    /// The latter is retained in the private stream only. External publication requires an outbox.</param>
    /// <returns>A prepared change scoped to this registration.</returns>
    /// <exception cref="ArgumentNullException">Either argument is null.</exception>
    /// <exception cref="ArgumentException">Invalid transition, entity or creation operation.</exception>
    /// <exception cref="NotSupportedException">An incompatible attachment or emission requires durable execution.</exception>
    public PostgresLocalTransition<TEntity, TInput, TOutcome> PrepareTransition<TEntity, TInput, TOutcome>(
        DomainEntity<TEntity> entity, Transition<TEntity, TInput, TOutcome> transition) where TEntity : notnull =>
        PrepareExisting(entity, transition, allowReceiptRegistration: false);

    /// <summary>Prepare a local change that neither writes nor replays a receipt, even when other
    /// commands on this registration use receipts. History and outbox bindings remain unsupported.</summary>
    /// <remarks>The caller must provide idempotency when needed. Returning a rejection from the
    /// transaction callback commits earlier writes. Throw to roll them back.</remarks>
    /// <typeparam name="TEntity">Mapped state.</typeparam>
    /// <typeparam name="TInput">Command input.</typeparam>
    /// <typeparam name="TOutcome">Business outcome.</typeparam>
    /// <param name="entity">Existing entity on this registration.</param>
    /// <param name="transition">State-only change with no emitted interactions.</param>
    /// <returns>A prepared change scoped to this registration.</returns>
    /// <exception cref="ArgumentNullException">Either argument is null.</exception>
    /// <exception cref="ArgumentException">Invalid transition, entity or creation operation.</exception>
    /// <exception cref="NotSupportedException">An incompatible attachment or emission requires durable execution.</exception>
    public PostgresLocalTransition<TEntity, TInput, TOutcome> PrepareStateOnlyTransition<TEntity, TInput, TOutcome>(
        DomainEntity<TEntity> entity, Transition<TEntity, TInput, TOutcome> transition) where TEntity : notnull =>
        PrepareExisting(entity, transition, allowReceiptRegistration: true);

    PostgresLocalTransition<TEntity, TInput, TOutcome> PrepareExisting<TEntity, TInput, TOutcome>(
        DomainEntity<TEntity> entity, Transition<TEntity, TInput, TOutcome> transition, bool allowReceiptRegistration) where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(transition);
        if (!tables.TryGetValue(entity.Definition.StateShape.QualifiedId, out var attachment)
            || !ReferenceEquals(attachment.Entity, entity.Definition))
            throw new ArgumentException("The entity must belong to this persistence registration.", nameof(entity));
        if (PublicationFor(transition) is not null)
            throw new NotSupportedException("Execute this publishing transition through its atomic Process.");
        var history = HistoryFor(entity.Definition.StateShape.QualifiedId);
        var plan = PrepareLocalPlan(entity.Definition, transition, allowReceiptRegistration,
            recorded: allowReceiptRegistration ? null : history as PostgresEntityEvents);
        if (plan.Definition.SubjectCreation is not null)
            throw new ArgumentException("PrepareTransition requires an existing entity. Bind creation through an atomic Process.", nameof(transition));
        return new(this, new(entity.Definition, runtime, attachment.Mapping, stateHistory: history), plan);
    }

    CompiledTransitionPlan PrepareLocalPlan<TEntity, TInput, TOutcome>(
        Cohesive.Transitions.Model.EntityDefinition entity, Transition<TEntity, TInput, TOutcome> transition, bool allowReceiptRegistration = false,
        PostgresEntityEvents? recorded = null)
        where TEntity : notnull
    {
        if (bindings.HistoryConfiguration is not null)
            throw new NotSupportedException("Local state changes cannot maintain history. Use a history-enabled repository.");
        if (bindings.OutboxOptions is not null)
            throw new NotSupportedException("Local state changes cannot maintain an outbox. Use an outbox-enabled execution binding.");
        if (bindings.ReceiptOptions is not null && !allowReceiptRegistration)
            throw new NotSupportedException("This registration declares transition receipts. For an existing-row command " +
                "that needs no receipt or replay, use PrepareStateOnlyTransition(entity, transition). " +
                "Keep receipt-backed commands on the repository. See postgres-transactions.md.");
        var compiled = transition.Compile();
        if (!compiled.IsSuccessful) throw new ArgumentException(string.Join("; ", compiled.Validation.Diagnostics), nameof(transition));
        var plan = compiled.Plan!;
        if (plan.Definition.Observation != ValueContract.FromShape(entity.Shape))
            throw new ArgumentException("Expected a transition on this mapped entity.", nameof(transition));
        // A private stream can consume exactly one registered fact. Never drop another interaction.
        if (plan.Analysis.Requirements.OfType<TransitionEmissionRequirement>().Any(e =>
            e.Occurrences.Length != 1 || recorded?.Records(transition.Reference, e.Contract) != true))
            throw new NotSupportedException("Use an outbox-enabled execution binding for transitions that emit interactions.");
        EntityMachineBinding.RequireSame(entity, plan.Definition.MachineBinding);
        return plan;
    }

    /// <summary>Execute sequential local operations on a single connection. Commit only after the callback succeeds.</summary>
    /// <remarks>The host owns authorization. Exceptions and cancellation propagate. Callbacks are never retried.</remarks>
    public Task<TResult> InTransactionAsync<TResult>(Func<PostgresLocalTransaction, Task<TResult>> action,
        CancellationToken cancellationToken = default) =>
        InTransactionAsync(System.Data.IsolationLevel.Unspecified, action, cancellationToken);

    /// <summary>Execute prepared reads or transitions with an explicit PostgreSQL transaction isolation level.</summary>
    public async Task<TResult> InTransactionAsync<TResult>(System.Data.IsolationLevel isolationLevel,
        Func<PostgresLocalTransaction, Task<TResult>> action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        await using var connection = await runtime.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(isolationLevel,cancellationToken).ConfigureAwait(false);
        var scope = new PostgresLocalTransaction(this, transaction);
        try
        {
            var result = await action(scope).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        finally { scope.Close(); }
    }
}

/// <summary>A callback-scoped local transaction shared by prepared operations of one persistence registration.</summary>
public sealed class PostgresLocalTransaction
{
    readonly PostgresPersistenceRegistration owner;
    NpgsqlTransaction? transaction;
    internal PostgresLocalTransaction(PostgresPersistenceRegistration owner, NpgsqlTransaction transaction)
    { this.owner = owner; this.transaction = transaction; }
    internal void Close() => transaction = null;
    internal NpgsqlTransaction Borrow(PostgresPersistenceRegistration registration)
    {
        if (!ReferenceEquals(owner, registration)) throw new ArgumentException("The operation belongs to a different persistence registration.");
        return transaction ?? throw new InvalidOperationException("The local transaction scope has ended.");
    }
}

/// <summary>Typed decision and projected state, provisional until the enclosing callback commits.</summary>
public sealed record PostgresTransitionResult<TEntity, TOutcome>(TEntity State, TOutcome Outcome, TransitionDecisionKind Kind);

/// <summary>Exact row addressed by a prepared local transition. The caller authorizes the partition.</summary>
/// <param name="Partition">Trusted partition key for the mapped row.</param>
/// <param name="Id">Entity identity within that partition.</param>
/// <exception cref="ArgumentNullException"><paramref name="Partition"/> is null.</exception>
/// <exception cref="ArgumentException">The partition is blank or the entity identity is uninitialized.</exception>
public readonly record struct PostgresRowAddress(string Partition, EntityId Id)
{
    /// <summary>Authorized, nonblank partition key.</summary>
    public string Partition
    {
        get;
        init => field = Guard.RequireNotNullOrWhiteSpace(value, nameof(Partition));
    } = Guard.RequireNotNullOrWhiteSpace(Partition);

    /// <summary>Initialized entity identity within the partition.</summary>
    public EntityId Id
    {
        get;
        init => field = RequireId(value);
    } = RequireId(Id);

    static EntityId RequireId(EntityId id) => id == default
        ? throw new ArgumentException("An initialized entity identity is required.", nameof(Id))
        : id;
}

/// <summary>Executes the compiled transition against the latest mapped row under a PostgreSQL row lock.</summary>
public sealed class PostgresLocalTransition<TEntity, TInput, TOutcome> where TEntity : notnull
{
    readonly PostgresPersistenceRegistration registration;
    readonly PostgresEntityRepository repository;
    readonly CompiledTransitionPlan plan;
    internal PostgresLocalTransition(PostgresPersistenceRegistration registration, PostgresEntityRepository repository,
        CompiledTransitionPlan plan)
    { this.registration = registration; this.repository = repository; this.plan = plan; }

    /// <summary>Apply a change to a typed row address inside the caller's transaction.</summary>
    /// <param name="scope">Active transaction from the same registration.</param>
    /// <param name="context">Operation context for this invocation.</param>
    /// <param name="address">Authorized partition and typed entity ID. Only this exact pair is looked up.</param>
    /// <param name="input">Transition argument.</param>
    /// <param name="invocation">Identity of this transition attempt.</param>
    /// <returns>The provisional decision and state, or null when the addressed row is absent.</returns>
    /// <exception cref="ArgumentNullException">The scope or context is null.</exception>
    /// <exception cref="ArgumentException">An address component is blank or the registration differs.</exception>
    /// <exception cref="InvalidOperationException">The transaction has ended.</exception>
    public Task<PostgresTransitionResult<TEntity, TOutcome>?> ApplyAsync(PostgresLocalTransaction scope,
        OperationContext context, PostgresRowAddress address, TInput input, ActivationId invocation) =>
        ApplyAsync(scope, context, partition: address.Partition, id: address.Id.Value, input, invocation);

    /// <summary>Lock a scoped row, decide with the canonical interpreter and persist an applied change.
    /// Returns null when the row is absent. Rejections preserve the row and its observation version.
    /// Name both string arguments or use <see cref="PostgresRowAddress"/> to distinguish the keys.</summary>
    /// <param name="scope">Active transaction from the same registration.</param>
    /// <param name="context">Operation context for this invocation.</param>
    /// <param name="partition">Trusted partition key, first in the string pair.</param>
    /// <param name="id">Entity ID within that partition, second in the string pair.</param>
    /// <param name="input">Transition argument.</param>
    /// <param name="invocation">Identity of this transition attempt.</param>
    /// <returns>The provisional decision and state, or null when the addressed row is absent.</returns>
    public Task<PostgresTransitionResult<TEntity, TOutcome>?> ApplyAsync(PostgresLocalTransaction scope,
        OperationContext context, string partition, string id, TInput input, ActivationId invocation) =>
        ApplyIfCurrentAsync(scope, context, partition, id, input, invocation, null);

    internal async Task<PostgresTransitionResult<TEntity, TOutcome>?> ApplyIfCurrentAsync(PostgresLocalTransaction scope,
        OperationContext context, string partition, string id, TInput input, ActivationId invocation,
        EntityConcurrencyToken? expected)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var tx = scope.Borrow(registration);
        var applied = await repository.PrepareLocalAsync(tx, context, partition, id,
            plan, PortableValue.Concrete(plan.Definition.Input, ObservationValue.FromObject(input)), invocation, expected: expected).ConfigureAwait(false);
        if (applied is not { } result) return null;
        if (result.Write is { } write)
            await repository.WriteLocalRow(context, tx, write).ConfigureAwait(false);
        var state = result.State.Deserialize<TEntity>(bytesEncoding: ObservationBytesJsonEncoding.Base64String)!;
        var outcome = TransitionDecision.DecodeOutcome<TOutcome>(
            result.Decision.Outcome?.Value ?? throw new InvalidOperationException("Missing transition outcome."),
            bytesEncoding: ObservationBytesJsonEncoding.Base64String)!;
        return new(state, outcome, result.Decision.Kind);
    }
}

public sealed partial class PostgresEntityRepository
{
    // Each internal operation is awaited exactly once by its immediate caller.
    // Pool only suspended continuations. Public transaction APIs still expose reusable Tasks.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<(TransitionDecision Decision, ObservationValue State, EntityWriteRequest? Write)?> PrepareLocalAsync(
        NpgsqlTransaction transaction, OperationContext context, string partition, string id,
        CompiledTransitionPlan plan, PortableValue input, ActivationId invocation,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>>? authorize = null, EntityConcurrencyToken? expected = null,
        EntitySnapshot? locked = null)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        var before = locked ?? await LockLocalRow(transaction, partition, id, context.CancellationToken).ConfigureAwait(false);
        // Compare under the same row lock as the transition. A later claim or business write supersedes this reply.
        if (before is null || (expected.HasValue && before.ConcurrencyToken != expected.Value)) return null;
        if (authorize is not null && !await authorize(context, before).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Access to the locked entity was denied.");
        var decision = TransitionReferenceInterpreter.DecideFullState(plan, invocation, input,
            PortableValue.Concrete(plan.Definition.Observation, before.Entity.Observation.Value));
        if (!decision.Emissions.IsEmpty &&
            (decision.Emissions.Length != 1 || history is not PostgresEntityEvents stream ||
             !stream.Records(decision.Evidence.Definition, decision.Emissions[0].Contract)))
            throw new NotSupportedException("Local state transitions cannot dispatch emitted interactions.");
        var projected = TransitionStateProjector.ApplyToEntity(EntityDefinition, id, decision, before.Entity);
        EntityWriteRequest? write = null;
        if (decision.GuaranteeDemands.CommitRequired)
        {
            write = new(projected.Snapshot, before.ConcurrencyToken) { Decision = decision, CommandInput = input };
            ValidateLocalWrite(partition, write);
        }
        return (decision, projected.Snapshot.Observation.Value, write);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<EntitySnapshot?> LockLocalRow(NpgsqlTransaction transaction, string partition, string id, CancellationToken token)
    {
        if (history is PostgresEntityEvents)
        {
            var context = OperationContext.Create(cancellationToken: token);
            await LockHistorySubject(context, transaction.Connection!, transaction, partition, id).ConfigureAwait(false);
            var head = await Reconstitute(context, transaction.Connection!, transaction, partition, id).ConfigureAwait(false);
            return head is null ? null : new(head.State, partition, StreamToken(head.Position));
        }
        return await LockProjection(transaction, partition, id, token).ConfigureAwait(false);
    }

    async ValueTask<EntitySnapshot?> LockProjection(NpgsqlTransaction transaction, string partition, string id, CancellationToken token)
    {
        var command = lockByPartition.Take();
        EntitySnapshot? snapshot;
        try
        {
            command.Connection = transaction.Connection;
            command.Transaction = transaction;
            BindReadParameters(command, lockByPartition.Template, id, partition);
            await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
            snapshot = await reader.ReadAsync(token).ConfigureAwait(false) ? ReadSnapshot(reader, null) : null;
        }
        catch
        {
            command.Dispose();
            throw;
        }
        lockByPartition.Return(command);
        return snapshot;
    }

    // One fixed pair of repository templates. Separate statements retain the
    // normal PostgreSQL snapshot and row-lock semantics of consecutive transitions.
    internal sealed class UpdateAndLock(PostgresEntityRepository repository)
    {
        readonly PostgresIdlePool<NpgsqlBatch> idle = new();

        internal NpgsqlBatch Rent(NpgsqlTransaction tx, EntityWriteRequest write, string partition, string id)
        {
            var batch = idle.Take() ?? new NpgsqlBatch
            {
                BatchCommands =
                {
                    new NpgsqlBatchCommand(repository.replace.Template.Text),
                    new NpgsqlBatchCommand(repository.lockByPartition.Template.Text)
                }
            };
            try
            {
                batch.Connection = tx.Connection;
                batch.Transaction = tx;
                repository.BindLocalReplace(batch.BatchCommands[0].Parameters, write);
                BindReadParameters(batch.BatchCommands[1].Parameters, repository.lockByPartition.Template, id, partition);
                return batch;
            }
            catch
            {
                batch.Dispose();
                throw;
            }
        }

        internal void Return(NpgsqlBatch batch)
        {
            batch.Transaction = null;
            batch.Connection = null;
            for (var i = 0; i < batch.BatchCommands.Count; i++)
            {
                var command = batch.BatchCommands[i];
                for (var j = 0; j < command.Parameters.Count; j++)
                    command.Parameters[j].Value = null;
                command.CommandText = i == 0 ? repository.replace.Template.Text : repository.lockByPartition.Template.Text;
            }
            idle.Return(batch);
        }
    }

    internal LocalCreation PrepareLocalCreation()
    {
        CreationCapabilities.Require(EntityCreationPolicy.IfAbsent);
        return new(this);
    }

    // The atomic binding consumes only the decision. Keep the count-only command
    // on that binding, separate from repository creates that must return xmin.
    internal sealed class LocalCreation(PostgresEntityRepository repository)
    {
        readonly PostgresEntityCommand insert = new(PostgresEntityRepositorySql.CreateLocalInsert(repository.mapping));

        internal PostgresEntityRepositoryMapping Mapping => repository.mapping;

        // Pure input-only work. No authorization, database access or publication.
        internal (TransitionDecision Decision, EntityObservationSnapshot? Candidate) Evaluate(
            string partition, string id, CompiledTransitionPlan plan, PortableValue input, ActivationId invocation)
        {
            var decision = TransitionReferenceInterpreter.DecideCreation(plan, invocation, input);
            if (!decision.Emissions.IsEmpty)
                throw new NotSupportedException("Local creation cannot dispatch emitted interactions.");
            if (decision.Kind != TransitionDecisionKind.Applied)
                return (decision, null);

            var candidate = TransitionStateProjector.ApplyToEntity(repository.EntityDefinition, id, decision).Snapshot;
            // ApplyToEntity creates absent subjects at version zero. Never discard
            // a different version if that contract changes.
            if (candidate.Version != 0)
                throw new InvalidOperationException("Local creation requires an initial observation version of zero.");
            repository.ValidateLocalWrite(partition, new(candidate));
            return (decision, candidate);
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<(TransitionDecision Decision, EntityObservationSnapshot? Candidate)> PrepareAsync(
            OperationContext context, string partition, string id, CompiledTransitionPlan plan, PortableValue input,
            ActivationId invocation, Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize,
            (TransitionDecision Decision, EntityObservationSnapshot? Candidate)? prepared = null)
        {
            var (decision, candidate) = prepared ?? Evaluate(partition, id, plan, input, invocation);
            if (candidate is null) return (decision, null);
            // Authorization sees the complete candidate before any SQL. Only a persisted
            // row has a PostgreSQL concurrency token.
            if (!await authorize(context, new(candidate, partition, default)).ConfigureAwait(false))
                throw new UnauthorizedAccessException("Access to the proposed entity was denied.");

            return (decision, candidate);
        }

        internal void Bind(NpgsqlParameterCollection parameters, int offset, EntityObservationSnapshot candidate)
        {
            // Both paths use positional fields in mapping order and a literal initial version.
            var fields = Mapping.Fields;
            for (var i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                BindField(parameters, offset + i, candidate.Observation.GetField(field.FieldName), field);
            }
        }

        // A null decision means another creation won the identity fence. There is no
        // operation receipt in this binding, so identical input alone cannot prove replay.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<TransitionDecision?> ExecuteAsync(
            NpgsqlTransaction transaction, OperationContext context, string partition, string id,
            CompiledTransitionPlan plan, PortableValue input, ActivationId invocation,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize)
        {
            var (decision, candidate) = await PrepareAsync(context, partition, id, plan, input, invocation, authorize)
                .ConfigureAwait(false);
            if (candidate is null) return decision;
            if (repository.history is PostgresEntityEvents)
            {
                try
                {
                    await repository.UpsertCore(context, transaction.Connection!, transaction, new(candidate), createOnly: true)
                        .ConfigureAwait(false);
                    return decision;
                }
                catch (ObservationConcurrencyConflictException) { return null; }
            }
            var command = insert.Take();
            int affected;
            try
            {
                command.Connection = transaction.Connection;
                command.Transaction = transaction;
                Bind(command.Parameters, 0, candidate);
                affected = await command.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false);
            }
            catch
            {
                command.Dispose();
                throw;
            }
            insert.Return(command);
            return affected switch
            {
                1 => decision,
                0 => null,
                _ => throw new InvalidOperationException($"Unexpected local insert count {affected}.")
            };
        }
    }

    internal ValueTask<EntitySnapshot> WriteLocalRow(OperationContext context, NpgsqlTransaction transaction, EntityWriteRequest write) =>
        UpsertCore(context, transaction.Connection!, transaction, write);

    internal string LocalLockSql => lockByPartition.Template.Text;

    internal void BindLocalLock(NpgsqlParameterCollection parameters, string id, string partition) =>
        BindReadParameters(parameters, lockByPartition.Template, id, partition);

    internal PostgresEntityRepositoryMapping LocalMapping => mapping;
    internal Cohesive.Adapters.Sql.SqlCommandTemplate LocalReplace => replace.Template;
    internal void BindLocalReplace(NpgsqlParameterCollection parameters, EntityWriteRequest write) =>
        BindWriteParameters(parameters, replace.Template, write);

    void ValidateLocalWrite(string partition, EntityWriteRequest write)
    {
        ValidateWrite(write);
        if (!StringComparer.Ordinal.Equals(GetPartitionKey(write.Entity), partition))
            throw new InvalidOperationException("A local transition must preserve the locked partition.");
    }
}

internal sealed partial class PostgresEntityEvents
{
    internal bool Records(ExecutionDefinitionReference command, ExecutionDefinitionReference contract) =>
        policy.RecordsEmission(command, contract);
}
