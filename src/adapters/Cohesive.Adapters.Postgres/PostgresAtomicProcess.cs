using System.Data;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.IR;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.Model;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Policy for local commands on a registration shared with receipt-backed operations.</summary>
public enum AtomicReceiptPolicy
{
    /// <summary>Reject receipt-enabled registrations.</summary>
    Reject,
    /// <summary>Existing-row state changes only. This process neither records nor replays receipts.</summary>
    StateOnly
}

/// <summary>Physical transaction ending for a successfully completed PostgreSQL process.</summary>
public enum PostgresAtomicCompletionMode
{
    /// <summary>Commit every completed process, including observations without changes.</summary>
    Commit,
    /// <summary>Release locks with rollback when only side-effect-free point reads and
    /// transition evaluations without writes ran. Requires Read Committed isolation.</summary>
    RollbackIfUnwritten
}

/// <summary>How an atomic session sends independent changes to PostgreSQL.</summary>
public enum PostgresAtomicWriteMode
{
    /// <summary>Send one command per transition.</summary>
    Sequential,
    /// <summary>Combine consecutive independent creations with ordered identity fences.</summary>
    IndependentCreations,
    /// <summary>Also allow a locked update to supply the first fence of an independent creation batch.</summary>
    LockedUpdateAndCreations,
    /// <summary>Use ordinary inserts for combined batches with verified primary keys. Requires
    /// stable, qualified tables with no other unique indexes or user triggers. Independent
    /// input-field creations may target the same table with ordered identity fences.
    /// Rebind after DDL.</summary>
    LockedUpdateAndPrimaryKeyCreations,
    /// <summary>Also send a locked update and the next locking read of the same transition
    /// in one ordered provider batch. Requires the primary-key mode guarantees and permits
    /// the next lock to be requested before the client verifies the update result.
    /// A pending read may overlap pure evaluation of the next input-only creation batch.
    /// A rejected predecessor pauses this speculation until a later successful
    /// predecessor. Authorization and writes still follow the reducer.</summary>
    PipelinedLockedUpdates,
    /// <summary>Also send projected primary-key creations as ordered statements after a
    /// staged update. Requires independent statements to be safe under the configured
    /// transaction isolation, including separate snapshots under Read Committed.</summary>
    PipelinedPrimaryKeyWrites,
    /// <summary>Also group consecutive updates to independent, distinct rows by input key.
    /// Requires the primary-key pipeline guarantees, pure repeatable authorization, and
    /// permission to lock later rows in transition order before an earlier decision.
    /// Updates must not affect other rows or depend on intermediate database state.</summary>
    BatchedIndependentUpdates
}

public sealed partial class PostgresPersistenceRegistration
{
    /// <summary>Prepare an atomic Process over mapped entities in one trusted tenant partition.</summary>
    /// <remarks>Bounded ProcessQuery reads require a separate explicit grant for the whole projection.
    /// A query observes the transaction without locking its rows. It must enforce partition filtering
    /// in its declaration. Resource checks on point reads do not authorize projected query results. No connection is opened
    /// during preparation. Authorization runs against each locked snapshot before use and each validated
    /// creation candidate before insert (with a default concurrency token). Creation requires absence.</remarks>
    /// <param name="process">Compiled authoring declaration with atomic isolation.</param>
    /// <param name="scope">Trusted authority and tenant.</param>
    /// <param name="dependencies">Exact typed attachments.</param>
    /// <param name="authorizeResource">Checks each locked or created entity.</param>
    /// <param name="shapeGraph">Optional shape definitions for compilation.</param>
    /// <param name="validateResource">Optional mapping validation for attached entities.</param>
    /// <param name="authorizeQuery">Grant access to the complete result for an exact query and input before acquisition.
    /// Omission rejects native query dependencies at binding.</param>
    /// <param name="receipts">Explicit policy when sharing a receipt-enabled registration.</param>
    /// <param name="batchIndependentCreations">Allow adjacent creates on distinct tables with the same
    /// input and subject to share one statement snapshot. Requires independent tables without cross-write
    /// visibility, statement triggers or ordering-sensitive constraints. Authorization must be pure and
    /// repeatable. It may preflight candidates beyond a conflict. Other shapes run sequentially.</param>
    /// <returns>A prepared binding that borrows one transaction per execution.</returns>
    /// <exception cref="ArgumentException">A participant or scope is invalid or lacks required authorization.</exception>
    /// <exception cref="PostgresAtomicProcessException">The process cannot be compiled.</exception>
    public IAtomicProcessBinding BindAtomic<TInput, TResult>(Process<TInput, TResult> process,
        InteractionAuthorityScope scope, IEnumerable<ProcessDependency> dependencies,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource, ShapeGraph? shapeGraph = null,
        Action<EntityDefinition>? validateResource = null,
        Func<OperationContext, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery = null,
        AtomicReceiptPolicy receipts = AtomicReceiptPolicy.Reject, bool batchIndependentCreations = false) =>
        BindAtomicCore(process, scope, dependencies, authorizeResource, shapeGraph, validateResource,
            admit: null, authorizeQuery, receipts, batchIndependentCreations
                ? PostgresAtomicWriteMode.IndependentCreations : PostgresAtomicWriteMode.Sequential);

    /// <summary>Bind a Process with an explicit PostgreSQL write policy.</summary>
    /// <remarks>Combined writes require pure, repeatable authorization and independent tables
    /// that may share a statement snapshot without trigger or constraint dependencies.
    /// LockedUpdateAndCreations retains the row lock and concurrency fence while the
    /// canonical reducer chooses whether to enter a creation chain.</remarks>
    public IAtomicProcessBinding BindAtomic<TInput, TResult>(Process<TInput, TResult> process,
        InteractionAuthorityScope scope, IEnumerable<ProcessDependency> dependencies,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource, PostgresAtomicWriteMode writeMode,
        ShapeGraph? shapeGraph = null, Action<EntityDefinition>? validateResource = null,
        Func<OperationContext, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery = null,
        AtomicReceiptPolicy receipts = AtomicReceiptPolicy.Reject) =>
        BindAtomicCore(process, scope, dependencies, authorizeResource, shapeGraph, validateResource,
            admit: null, authorizeQuery, receipts, writeMode);

    /// <summary>Bind a process with an explicit policy for ending unwritten transactions.</summary>
    /// <remarks>RollbackIfUnwritten requires Read Committed and a guarantee from the caller
    /// that locked entity reads (including database policies and functions) have no effects
    /// requiring commit. A query, creation or write requires commit for the rest of the
    /// session. The process still completes with its full result and evidence.</remarks>
    public IAtomicProcessBinding BindAtomic<TInput, TResult>(Process<TInput, TResult> process,
        InteractionAuthorityScope scope, IEnumerable<ProcessDependency> dependencies,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource, PostgresAtomicCompletionMode completionMode,
        PostgresAtomicWriteMode writeMode = PostgresAtomicWriteMode.Sequential,
        ShapeGraph? shapeGraph = null, Action<EntityDefinition>? validateResource = null,
        Func<OperationContext, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery = null,
        AtomicReceiptPolicy receipts = AtomicReceiptPolicy.Reject) =>
        BindAtomicCore(process, scope, dependencies, authorizeResource, shapeGraph, validateResource,
            admit: null, authorizeQuery, receipts, writeMode, completionMode);

    internal ICreateValidation BindAtomicCore<TInput, TResult>(Process<TInput, TResult> process,
        InteractionAuthorityScope scope, IEnumerable<ProcessDependency> dependencies,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource, ShapeGraph? shapeGraph,
        Action<EntityDefinition>? validateResource, Func<OperationContext, NpgsqlTransaction, ValueTask>? admit,
        Func<OperationContext, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery = null,
        AtomicReceiptPolicy receipts = AtomicReceiptPolicy.Reject,
        PostgresAtomicWriteMode writeMode = PostgresAtomicWriteMode.Sequential,
        PostgresAtomicCompletionMode completionMode = PostgresAtomicCompletionMode.Commit,
        ExecutionDefinitionReference? guarded = null,
        Func<OperationContext, NpgsqlTransaction, EntitySnapshot, ValueTask>? check = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(authorizeResource);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Tenant);
        if (process.Definition.AtomicIsolation is null)
            throw new ArgumentException("Require atomicity on the Process before binding.", nameof(process));
        if (!Enum.IsDefined(receipts)) throw new ArgumentOutOfRangeException(nameof(receipts));
        if (!Enum.IsDefined(writeMode)) throw new ArgumentOutOfRangeException(nameof(writeMode));
        if (!Enum.IsDefined(completionMode)) throw new ArgumentOutOfRangeException(nameof(completionMode));
        if (completionMode == PostgresAtomicCompletionMode.RollbackIfUnwritten &&
            (process.Definition.AtomicIsolation != ProcessIsolation.ReadCommitted || admit is not null))
            throw new ArgumentException("RollbackIfUnwritten requires Read Committed and no transaction admission callback.", nameof(completionMode));
        if (streams?.Count > 0 && writeMode != PostgresAtomicWriteMode.Sequential)
            throw new NotSupportedException("Event-owned entities require sequential atomic writes.");
        var operations = new Participants(this, scope, authorizeResource, validateResource, authorizeQuery, receipts, writeMode, guarded, check);
        var participants = new HashSet<ExecutionDefinitionReference>();
        foreach (var dependency in dependencies)
        {
            ArgumentNullException.ThrowIfNull(dependency);
            if (!participants.Add(dependency.Reference))
                throw new ArgumentException($"Duplicate participant '{dependency.Reference.DefinitionId}'.", nameof(dependencies));
            dependency.Contribute(operations);
        }
        if ((guarded is null) != (check is null) || guarded is not null && !operations.Writes.ContainsKey(guarded))
            throw new ArgumentException("The guarded transition must be bound to this atomic Process.", nameof(guarded));
        var compilation = process.Compile(new(operations.Links, shapeGraph: shapeGraph,
            nonEmittingOperations: participants));
        if (!compilation.IsSuccessful)
            throw new PostgresAtomicProcessException(compilation.Validation);
        if (writeMode != PostgresAtomicWriteMode.Sequential)
            operations.PrepareBatches(compilation.Plan!);
        var binding = new AtomicBinding(runtime.DataSource, scope, operations, compilation.Plan!, admit, completionMode);
        // Fail at registration, even for consumers that defer constructing their executor.
        _ = EphemeralProcessExecutor.BindAtomic(binding);
        return binding;
    }

    /// <summary>Failure code for an unhandled transition refusal in an atomic attempt.</summary>
    public const string TransitionRejectedCode = ProcessExecutionDiagnosticCodes.AtomicTransitionRejected;

    // A rejection retaining effects cannot be acknowledged as a non-writing outcome.
    internal static ProcessOperationResult ProjectAtomicTransition(TransitionDecision decision, bool creates,
        bool returnRejection, string node)
    {
        return decision.Kind switch
        {
            TransitionDecisionKind.NoChange when !creates => Completed(),
            TransitionDecisionKind.Applied => Completed(),
            TransitionDecisionKind.AdmissionRejected or TransitionDecisionKind.DomainRejected when returnRejection =>
                decision.GuaranteeDemands.CommitRequired
                    ? Failure("processes.atomic.rejectionRequiresCommit", "TryTransition cannot return a rejection that requires a commit.")
                    : Completed(),
            TransitionDecisionKind.AdmissionRejected or TransitionDecisionKind.DomainRejected =>
                Failure(TransitionRejectedCode, "The transition rejected the command."),
            TransitionDecisionKind.Conflict => Failure("processes.atomic.conflict", "The observation is stale."),
            _ => throw new InvalidOperationException($"Invalid transition decision {decision.Kind}.")
        };

        ProcessOperationResult Completed() =>
            ProcessOperationResult.Completed(decision.Outcome ?? throw new InvalidOperationException("Missing transition outcome."));

        ProcessOperationResult Failure(string code, string message) =>
            ProcessOperationResult.Failed(new(code, DiagnosticSeverity.Error, message, node));
    }

    sealed partial class Participants(PostgresPersistenceRegistration storage, InteractionAuthorityScope scope,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize, Action<EntityDefinition>? validateResource,
        Func<OperationContext, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery,
        AtomicReceiptPolicy receipts, PostgresAtomicWriteMode writeMode,
        ExecutionDefinitionReference? guarded, Func<OperationContext, NpgsqlTransaction, EntitySnapshot, ValueTask>? check)
        : IProcessDependencyReceiver
    {
        internal readonly Dictionary<QualifiedShapeId, PostgresCatalogSchema.Table> Creates = [];
        readonly string partition = scope.Tenant!;

        // The reducer consumes each participant result once. Forward its ValueTask
        // through the session so suspended operations can reuse their state machines.
        internal readonly List<ProcessDefinitionLink> Links = [];
        internal readonly Dictionary<ExecutionDefinitionReference,
            Func<Session, OperationContext, ProcessTransitionInvocation, ValueTask<ProcessOperationResult>>> Writes = [];
        internal readonly Dictionary<ExecutionDefinitionReference,
            Func<Session, OperationContext, ProcessRelationEvaluation, ValueTask<ProcessOperationResult>>> Reads = [];

        bool StageUpdate(ExecutionNodeId node, bool reusedLock)
        {
            if (pipelinedEdges.ContainsKey(node)) return true;
            if (!ValidateCreationKeys && writeMode != PostgresAtomicWriteMode.LockedUpdateAndCreations) return false;
            return batches.Count != 0 && (reusedLock || beforeProjectedBatch.ContainsKey(node));
        }

        public void Transition<TEntity, TInput, TResult>(Transition<TEntity, TInput, TResult> transition) where TEntity : notnull
        {
            var repository = storage.ResolveRepository(transition.Definition.Observation);
            var publication = storage.PublicationFor(transition);
            if (publication is not null)
            {
                if (publication.Any(p => scope != p.Scope || !ReferenceEquals(repository.EntityDefinition, p.Rule.Entity)))
                    throw new ArgumentException("Publication requires the exact entity, authority and partition.", nameof(transition));
                if (writeMode != PostgresAtomicWriteMode.Sequential)
                    throw new NotSupportedException("Change publication requires sequential atomic writes.");
            }
            var plan = storage.PrepareLocalPlan(repository.EntityDefinition, transition,
                allowReceiptRegistration: receipts == AtomicReceiptPolicy.StateOnly);
            if (receipts == AtomicReceiptPolicy.StateOnly && plan.Definition.SubjectCreation is not null)
                throw new NotSupportedException("State-only atomic commands require existing subjects.");
            validateResource?.Invoke(repository.EntityDefinition);
            if (plan.Definition.SubjectCreation is not null && guarded == transition.Reference)
                throw new ArgumentException("A participant must come from existing locked state.", nameof(guarded));
            var creation = plan.Definition.SubjectCreation is null ? null : repository.PrepareLocalCreation();
            var pipeline = PipelineUpdates && creation is null
                ? new PostgresEntityRepository.UpdateAndLock(repository) : null;
            if (creation is not null)
            {
                creations.Add(transition.Reference, new(creation, plan));
                var shape = repository.EntityDefinition.StateShape.QualifiedId;
                if (!Creates.ContainsKey(shape))
                {
                    var (entity, mapping) = storage.tables[shape];
                    Creates.Add(shape, new(mapping.Table.ToSql(PostgresSqlDialect.Instance),
                        [.. mapping.Fields.Select(field => PostgresEntitySchema.MappedColumn(entity, mapping, field.FieldName)),
                            new(mapping.VersionColumn.Value, "bigint", true)],
                        [new([.. mapping.ConflictColumns])]));
                }
            }
            Links.Add(new(transition.Reference, ProcessDefinitionLinkKind.Transition, plan.Definition.Input, plan.Definition.Outcome));
            Writes.Add(transition.Reference, Apply);

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<ProcessOperationResult> Apply(Session session, OperationContext context, ProcessTransitionInvocation invocation)
            {
                using var operation = session.Enter();
                var prior = session.TakeLock();
                var id = invocation.Subject.Value?.GetRequiredString();
                ArgumentException.ThrowIfNullOrWhiteSpace(id);
                if (session.DeferredFault is { } fault && fault.Node == invocation.Node)
                {
                    await session.FlushUpdate(context).ConfigureAwait(false);
                    fault.Error.Throw();
                }
                if (session.Pending is { } pending)
                    return pending.Take(session, invocation, id);
                TransitionDecision? decision;
                if (creation is not null)
                {
                    if (session.DeferredFault is null && batches.TryGetValue(invocation.Node, out var batch)
                        && batch.Steps[0].Node.Transition == invocation.Definition
                        && await batch.ForUpdate(session.Update).ExecuteAsync(session, context, partition, id, invocation, authorize)
                            .ConfigureAwait(false) is { } results)
                    {
                        session.Pending = results;
                        return results.Take(session, invocation, id);
                    }
                    await session.FlushUpdate(context).ConfigureAwait(false);
                    decision = await creation.ExecuteAsync(session.RequireCommit(), context, partition, id, plan,
                        invocation.Input, invocation.Activation, authorize).ConfigureAwait(false);
                    if (decision is null)
                        return CreationConflict(invocation.Node);
                }
                else
                {
                    async ValueTask<bool> AuthorizeParticipant(OperationContext ctx, EntitySnapshot row)
                    {
                        if (!await authorize(ctx, row).ConfigureAwait(false)) return false;
                        await check!(ctx, session.LockedReadTransaction, row).ConfigureAwait(false);
                        return true;
                    }
                    var locked = prior.Match(repository.EntityDefinition, partition, id);
                    CreationBatch? upcoming = null;
                    if (pipeline is not null && session.Update is { } pendingUpdate
                        && pipelinedEdges.TryGetValue(pendingUpdate.Node, out var target) && target == invocation.Node
                        && ReferenceEquals(repository, pendingUpdate.Repository))
                    {
                        if (groups is not null && session.DeferredFault is null
                            && groups.TryGetValue(pendingUpdate.Node, out var group)
                            && group.Project(session.Input, plan, invocation, id) is { } arguments)
                        {
                            var rows = await group.LockAsync(session, pendingUpdate, partition, arguments,
                                context.CancellationToken).ConfigureAwait(false);
                            if (await group.PrepareAsync(session, context, invocation, arguments, rows,
                                repository, plan, partition, authorize).ConfigureAwait(false) is { } prepared)
                            {
                                session.Pending = prepared;
                                return prepared.Take(session, invocation, id);
                            }
                            // Resume ordinary reduction under the first lock, without repeating
                            // the predecessor's already confirmed write.
                            locked = rows[0];
                        }
                        else
                        {
                            beforeProjectedBatch.TryGetValue(invocation.Node, out upcoming);
                            locked = await session.UpdateThenLock(pipeline, pendingUpdate, partition, id,
                                upcoming, invocation.Activation, context.CancellationToken).ConfigureAwait(false);
                        }
                        if (locked is null)
                            return Missing();
                    }
                    else
                        await session.FlushUpdate(context).ConfigureAwait(false);
                    if (publication is not null && locked is null)
                    {
                        locked = await repository.LockLocalRow(session.LockedReadTransaction, partition, id,
                            context.CancellationToken).ConfigureAwait(false);
                        if (locked is null) return Missing();
                    }
                    var applied = await repository.PrepareLocalAsync(session.LockedReadTransaction, context, partition,
                        id, plan, invocation.Input, invocation.Activation,
                        guarded == transition.Reference ? AuthorizeParticipant : authorize, locked: locked).ConfigureAwait(false);
                    if (applied is not { } result)
                        return Missing();
                    decision = result.Decision;
                    // Use the actual second decision even when no preview ran. A
                    // handled rejection can continue into the creation batch.
                    if (upcoming is not null && !invocation.ReturnRejection)
                        upcoming.DeferPreview = decision.Kind is TransitionDecisionKind.DomainRejected
                            or TransitionDecisionKind.AdmissionRejected;
                    if (result.Write is { } write)
                    {
                        var tx = session.RequireCommit();
                        if (decision.Kind == TransitionDecisionKind.Applied && StageUpdate(invocation.Node, locked is not null))
                            session.Update = new(invocation.Node, repository, write);
                        else
                        {
                            var saved = await repository.WriteLocalRow(context, tx, write).ConfigureAwait(false);
                            if (publication is not null && decision.Kind == TransitionDecisionKind.Applied &&
                                !await session.StageAsync(publication, repository, decision, locked!, saved,
                                    plan.Document.Metadata.Provenance, context.CancellationToken).ConfigureAwait(false))
                                return ProcessOperationResult.Failed(new(ProcessExecutionDiagnosticCodes.AtomicAdmissionRejected,
                                    DiagnosticSeverity.Error, "Required publication admission was denied.", invocation.Node.Value));
                        }
                    }
                }
                return ProjectAtomicTransition(decision, creation is not null, invocation.ReturnRejection, invocation.Node.Value);

                ProcessOperationResult Missing() =>
                    ProcessOperationResult.Failed(new(ProcessExecutionDiagnosticCodes.AtomicSubjectMissing, DiagnosticSeverity.Error,
                        "The subject does not exist in the admitted partition.", invocation.Node.Value));
            }
        }

        public void Query<TInput, TResult>(ProcessQuery<TInput, TResult> query)
            where TInput : notnull where TResult : notnull
        {
            if (authorizeQuery is null)
                throw new ArgumentException("An atomic relation query requires explicit projection authorization.", nameof(authorizeQuery));
            var reader = storage.Query(query.Query, query.MaximumRows, query.MaximumBytes);
            Links.Add(query.Contract.CreateProcessDefinitionLink());
            Reads.Add(query.Reference, async (session, context, evaluation) =>
            {
                using var operation = session.Enter();
                await session.FlushUpdate(context).ConfigureAwait(false);
                session.RequireDrained();
                if (!await authorizeQuery(context, query.Reference, evaluation.Input).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("Access to the atomic relation query was denied.");
                var value = evaluation.Input.Value ?? throw new InvalidOperationException("Missing query input.");
                var input = value.Deserialize<TInput>() ?? throw new InvalidOperationException("Null query input.");
                TResult result;
                try
                {
                    result = await reader.ReadAsync(session.RequireCommit(), input, context.CancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (query.Query.RequiresExactlyOne &&
                    error is Cohesive.Relations.Authoring.QueryCardinalityException or PostgresNpgsqlResultRowLimitExceededException)
                {
                    return ProcessOperationResult.Failed(new(ProcessExecutionDiagnosticCodes.AtomicCardinalityMismatch,
                        DiagnosticSeverity.Error, "The query requires exactly one matching row.", evaluation.Node.Value));
                }
                return ProcessOperationResult.Completed(PortableValue.Concrete(query.Contract.ResultContract,
                    ObservationValue.FromObject(result)));
            });
        }

        public void PointRead<TEntity, TInput, TResult>(EntityPointRead<TEntity, TInput, TResult> read)
            where TEntity : class where TInput : notnull where TResult : notnull
        {
            if (!storage.tables.TryGetValue(read.Entity.Definition.StateShape.QualifiedId, out var mapping)
                || !ReferenceEquals(mapping.Entity, read.Entity.Definition))
                throw new ArgumentException("An atomic point read requires its exact registered entity.", nameof(read));
            validateResource?.Invoke(mapping.Entity);
            var repository = new PostgresEntityRepository(mapping.Entity, storage.runtime, mapping.Mapping,
                stateHistory: storage.HistoryFor(mapping.Entity.StateShape.QualifiedId));
            Links.Add(read.Query.CreateProcessDefinitionLink());
            Reads.Add(read.Reference, Read);

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<ProcessOperationResult> Read(Session session, OperationContext context, ProcessRelationEvaluation evaluation)
            {
                using var operation = session.Enter();
                await session.FlushUpdate(context).ConfigureAwait(false);
                session.RequireDrained();
                var value = evaluation.Input.Value ?? throw new InvalidOperationException("Missing point-read input.");
                var input = value.Deserialize<TInput>()!;
                var key = read.Key(input);
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                var row = await repository.LockLocalRow(session.LockedReadTransaction, partition, key, context.CancellationToken).ConfigureAwait(false);
                if (row is not null && !await authorize(context, row).ConfigureAwait(false))
                    throw new UnauthorizedAccessException("Access to the locked entity was denied.");
                var projected = read.Result(row?.Entity.Observation.Value.Deserialize<TEntity>());
                var result = ProcessOperationResult.Completed(PortableValue.Concrete(read.Query.ResultContract,
                    ObservationValue.FromObject(projected)));
                session.Remember(mapping.Entity, key, row);
                return result;
            }
        }
    }

    internal interface ICreateValidation : IAtomicProcessBinding
    {
        Task ValidateCreateMappingsAsync(CancellationToken token);
    }

    sealed class AtomicBinding(NpgsqlDataSource source, InteractionAuthorityScope scope, Participants operations,
        CompiledProcessPlan plan, Func<OperationContext, NpgsqlTransaction, ValueTask>? admit,
        PostgresAtomicCompletionMode completionMode) : ICreateValidation
    {
        public Task ValidateCreateMappingsAsync(CancellationToken token) =>
            new PostgresCatalogSchema([.. operations.Creates.Values]).ValidateCreatesAsync(source, token);

        public CompiledProcessPlan Plan => plan;
        public InteractionAuthorityScope Scope => scope;
        public ProcessIsolation Isolation => plan.Definition.AtomicIsolation!.Value;

        readonly IsolationLevel isolation = plan.Definition.AtomicIsolation switch
        {
            ProcessIsolation.ReadCommitted => IsolationLevel.ReadCommitted,
            ProcessIsolation.Snapshot => IsolationLevel.RepeatableRead,
            ProcessIsolation.Serializable => IsolationLevel.Serializable,
            _ => throw new NotSupportedException("Unsupported PostgreSQL isolation demand.")
        };

        public ProcessInterpreterCapabilityProfile Capabilities { get; } = new(
            new($"postgres/atomic/{plan.Definition.AtomicIsolation}/v1"), new("postgres/atomic"),
            [.. EphemeralProcessExecutor.CapabilityProfile.Evidence,
                new(new("postgres/typed-rejection"), ProcessInterpreterGuarantees.TypedTransitionRejection,
                    CapabilityRealizationKind.Native),
                new(new("postgres/one-transaction"), ProcessInterpreterGuarantees.WholeDefinitionAtomicity,
                    CapabilityRealizationKind.Constrained, operatingBoundaries:
                    [new("postgres/single-registration"), new("postgres/tenant-partition"),
                     new($"postgres/isolation/{plan.Definition.AtomicIsolation}")])]);

        public ValueTask<IAtomicProcessSession> BeginAsync(OperationContext context, ProcessActivationContext activation) =>
            BeginAsync(context, activation, null);

        public async ValueTask<IAtomicProcessSession> BeginAsync(OperationContext context,
            ProcessActivationContext activation, PortableValue? input)
        {
            if (activation.AuthorityScope != scope)
                throw new UnauthorizedAccessException("The invocation is outside the bound authority or tenant.");
            var connection = await source.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
            try
            {
                var tx = await connection.BeginTransactionAsync(isolation, context.CancellationToken).ConfigureAwait(false);
                if (admit is not null)
                    await admit(context, tx).ConfigureAwait(false);
                return new Session(connection, tx, operations, input, completionMode == PostgresAtomicCompletionMode.RollbackIfUnwritten);
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    // Only one registration participates in a session. Definition identity selects its exact table.
    readonly record struct LockedRow(EntityDefinition? Definition, EntitySnapshot? Row)
    {
        internal EntitySnapshot? Match(EntityDefinition definition, string partition, string id) =>
            ReferenceEquals(Definition, definition) && Row is { } row
            && row.PartitionKey == partition && row.Entity.EntityId.Value == id ? row : null;
    }

    sealed record LockedUpdate(ExecutionNodeId Node, PostgresEntityRepository Repository, EntityWriteRequest Write);

    sealed partial class Session(NpgsqlConnection connection, NpgsqlTransaction transaction, Participants operations,
        PortableValue? input, bool mayRollback) : IStagedAtomicProcessSession
    {
        internal PortableValue? Input => input;
        internal LockedUpdate? Update;
        internal Preview? Upcoming;
        public ExecutionNodeId? UnconfirmedWrite => Update?.Node;

        public async ValueTask FlushAsync(OperationContext context)
        {
            using var operation = Enter();
            await FlushUpdate(context).ConfigureAwait(false);
        }

        // Callers already own the session operation. Clear only after PostgreSQL
        // confirms the fenced update, so interruptions retain the correct node.
        internal async ValueTask FlushUpdate(OperationContext context)
        {
            if (Update is not { } update) return;
            await update.Repository.WriteLocalRow(context, transaction, update.Write).ConfigureAwait(false);
            Update = null;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<EntitySnapshot?> UpdateThenLock(PostgresEntityRepository.UpdateAndLock pipeline,
            LockedUpdate update, string partition, string id, CreationBatch? upcoming, ActivationId activation, CancellationToken token)
        {
            var batch = pipeline.Rent(transaction, update.Write, partition, id);
            EntitySnapshot? snapshot;
            try
            {
                var read = batch.ExecuteReaderAsync(token);
                // Overlap only immutable input projections with the pending lock.
                // The reader stays single-owner and is always consumed before authorization.
                if (upcoming is { DeferPreview: false } && !read.IsCompleted)
                    Upcoming = upcoming.TryPreview(input, partition, activation, token);
                await using var reader = await read.ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false) || reader.IsDBNull(0))
                    throw new ObservationConcurrencyConflictException(
                        $"Observation '{update.Repository.EntityType}:{update.Write.Entity.EntityId.Value}' failed optimistic concurrency validation.");
                // The update returned its xmin. A deadlock during the following lock
                // interrupts the second node, while the transaction still rolls back both.
                _ = reader.GetFieldValue<uint>(0);
                Update = null;
                if (!await reader.NextResultAsync(token).ConfigureAwait(false))
                    throw new InvalidOperationException("Missing locking read after atomic update.");
                snapshot = await reader.ReadAsync(token).ConfigureAwait(false)
                    ? update.Repository.ReadSnapshot(reader, null) : null;
            }
            catch
            {
                batch.Dispose();
                throw;
            }
            pipeline.Return(batch);
            return snapshot;
        }

        internal BatchResults? Pending;
        internal (ExecutionNodeId Node, ExceptionDispatchInfo Error)? DeferredFault;
        LockedRow lastLock;
        const int Idle = 0, Busy = 1, Closed = 2;
        int state;
        internal NpgsqlTransaction LockedReadTransaction => transaction;

        // Monotone under Enter(). Draining a batch or rejecting a later transition
        // cannot undo the obligation to publish an earlier write.
        internal NpgsqlTransaction RequireCommit()
        {
            mayRollback = false;
            return transaction;
        }

        // The transaction must stay exclusive even while an authorization callback awaits.
        internal Operation Enter()
        {
            if (Interlocked.CompareExchange(ref state, Busy, Idle) != Idle)
                throw new InvalidOperationException("Atomic session is busy or closed.");
            return new(this);
        }

        internal readonly struct Operation(Session owner) : IDisposable
        {
            public void Dispose() => Volatile.Write(ref owner.state, Idle);
        }

        internal void Remember(EntityDefinition definition, string key, EntitySnapshot? row)
        {
            // An unrelated miss (e.g. checking order absence) leaves an existing row locked.
            // Absence itself is never protected by FOR UPDATE.
            if (row is not null)
                lastLock = row.Entity.EntityId.Value == key ? new(definition, row) : default;
            else if (ReferenceEquals(lastLock.Definition, definition))
                lastLock = default;
        }

        internal LockedRow TakeLock()
        {
            // Even a write to another table could change this row through a trigger.
            var prior = lastLock;
            lastLock = default;
            return prior;
        }

        public ValueTask<ProcessOperationResult> InvokeTransitionAsync(OperationContext context, ProcessTransitionInvocation invocation) =>
            operations.Writes[invocation.Definition](this, context, invocation);

        public ValueTask<ProcessOperationResult> EvaluateRelationAsync(OperationContext context, ProcessRelationEvaluation evaluation) =>
            operations.Reads[evaluation.Definition](this, context, evaluation);

        public ValueTask<ProcessSignalTargetResult> ResolveSignalTargetAsync(OperationContext context, ProcessSignalTargetResolution resolution) =>
            throw new NotSupportedException("An atomic PostgreSQL Process cannot emit signals.");

        internal void RequireDrained()
        {
            if (Pending is not null || DeferredFault is not null || Update is not null)
                throw new InvalidOperationException("Unconsumed or conflicting atomic batch.");
        }

        public ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref state, Closed, Idle) != Idle)
                throw new InvalidOperationException("Atomic session is busy or closed.");
            lastLock = default;
            RequireDrained();
            if (events is not null) return PublishAndCommit(cancellationToken);
            return new(mayRollback
                ? transaction.RollbackAsync(cancellationToken)
                : transaction.CommitAsync(cancellationToken));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.CompareExchange(ref state, Closed, Idle) == Busy)
                throw new InvalidOperationException("Cannot dispose an active atomic session.");
            lastLock = default;
            try { await transaction.DisposeAsync().ConfigureAwait(false); }
            finally { await connection.DisposeAsync().ConfigureAwait(false); }
        }
    }
}

/// <summary>Exact link or structural admission failures before any PostgreSQL operation.</summary>
public sealed class PostgresAtomicProcessException(DocumentValidationResult validation)
    : ArgumentException(string.Join("; ", validation.Diagnostics.Select(d => $"{d.Code}: {d.Message}")))
{
    /// <summary>Canonical diagnostics with node locations and evidence.</summary>
    public DocumentValidationResult Validation => validation;
}
