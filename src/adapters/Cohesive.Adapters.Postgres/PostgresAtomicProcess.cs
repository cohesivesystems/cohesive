using System.Data;
using System.Runtime.CompilerServices;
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

public sealed partial class PostgresPersistenceRegistration
{
    /// <summary>Prepare an atomic Process over mapped entities in one trusted tenant partition.</summary>
    /// <remarks>Only registered point reads and non-emitting transitions participate. No connection is opened
    /// during preparation. Authorization runs against each locked snapshot before use and each validated
    /// creation candidate before insert (with a default concurrency token). Creation requires absence.</remarks>
    public IAtomicProcessBinding BindAtomic<TInput, TResult>(Process<TInput, TResult> process,
        InteractionAuthorityScope scope, IEnumerable<ProcessDependency> dependencies,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource, ShapeGraph? shapeGraph = null,
        Action<EntityDefinition>? validateResource = null) =>
        BindAtomicCore(process, scope, dependencies, authorizeResource, shapeGraph, validateResource, null);

    internal IAtomicProcessBinding BindAtomicCore<TInput, TResult>(Process<TInput, TResult> process,
        InteractionAuthorityScope scope, IEnumerable<ProcessDependency> dependencies,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorizeResource, ShapeGraph? shapeGraph,
        Action<EntityDefinition>? validateResource, Func<OperationContext, NpgsqlTransaction, ValueTask>? admit)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(authorizeResource);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Tenant);
        if (process.Definition.AtomicIsolation is null)
            throw new ArgumentException("Require atomicity on the Process before binding.", nameof(process));
        var operations = new Participants(this, scope.Tenant, authorizeResource, validateResource);
        var participants = new HashSet<ExecutionDefinitionReference>();
        foreach (var dependency in dependencies)
        {
            ArgumentNullException.ThrowIfNull(dependency);
            if (!participants.Add(dependency.Reference))
                throw new ArgumentException($"Duplicate participant '{dependency.Reference.DefinitionId}'.", nameof(dependencies));
            dependency.Contribute(operations);
        }
        var compilation = process.Compile(new(operations.Links, shapeGraph: shapeGraph,
            nonEmittingOperations: participants));
        if (!compilation.IsSuccessful)
            throw new PostgresAtomicProcessException(compilation.Validation);
        var binding = new AtomicBinding(runtime.DataSource, scope, operations, compilation.Plan!, admit);
        // Fail at registration, even for consumers that defer constructing their executor.
        _ = EphemeralProcessExecutor.BindAtomic(binding);
        return binding;
    }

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
                Failure("processes.atomic.transitionRejected", "The transition rejected the command."),
            TransitionDecisionKind.Conflict => Failure("processes.atomic.conflict", "The observation is stale."),
            _ => throw new InvalidOperationException($"Invalid transition decision {decision.Kind}.")
        };

        ProcessOperationResult Completed() =>
            ProcessOperationResult.Completed(decision.Outcome ?? throw new InvalidOperationException("Missing transition outcome."));

        ProcessOperationResult Failure(string code, string message) =>
            ProcessOperationResult.Failed(new(code, DiagnosticSeverity.Error, message, node));
    }

    sealed class Participants(PostgresPersistenceRegistration storage, string partition,
        Func<OperationContext, EntitySnapshot, ValueTask<bool>> authorize, Action<EntityDefinition>? validateResource) : IProcessDependencyReceiver
    {
        // The reducer consumes each participant result once. Forward its ValueTask
        // through the session so suspended operations can reuse their state machines.
        internal readonly List<ProcessDefinitionLink> Links = [];
        internal readonly Dictionary<ExecutionDefinitionReference,
            Func<Session, OperationContext, ProcessTransitionInvocation, ValueTask<ProcessOperationResult>>> Writes = [];
        internal readonly Dictionary<ExecutionDefinitionReference,
            Func<Session, OperationContext, ProcessRelationEvaluation, ValueTask<ProcessOperationResult>>> Reads = [];

        public void Transition<TEntity, TInput, TResult>(Transition<TEntity, TInput, TResult> transition) where TEntity : notnull
        {
            var repository = storage.ResolveRepository(transition.Definition.Observation);
            var plan = storage.PrepareLocalPlan(repository.EntityDefinition, transition);
            validateResource?.Invoke(repository.EntityDefinition);
            var creation = plan.Definition.SubjectCreation is null ? null : repository.PrepareLocalCreation();
            Links.Add(new(transition.Reference, ProcessDefinitionLinkKind.Transition, plan.Definition.Input, plan.Definition.Outcome));
            Writes.Add(transition.Reference, Apply);

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<ProcessOperationResult> Apply(Session session, OperationContext context, ProcessTransitionInvocation invocation)
            {
                using var operation = session.Enter();
                var tx = session.Transaction;
                var prior = session.TakeLock();
                var id = invocation.Subject.Value?.GetRequiredString();
                ArgumentException.ThrowIfNullOrWhiteSpace(id);
                TransitionDecision? decision;
                if (creation is not null)
                {
                    decision = await creation.ExecuteAsync(tx, context, partition, id, plan,
                        invocation.Input, invocation.Activation, authorize).ConfigureAwait(false);
                    if (decision is null)
                        return Failure("processes.atomic.conflict", "The subject already exists in the admitted partition.");
                }
                else
                {
                    var applied = await repository.ApplyLocalAsync(tx, context, partition, id, plan,
                        invocation.Input, invocation.Activation, authorize,
                        locked: prior.Match(repository.EntityDefinition, partition, id)).ConfigureAwait(false);
                    if (applied is not { } result)
                        return Failure("processes.atomic.subjectMissing", "The subject does not exist in the admitted partition.");
                    decision = result.Decision;
                }
                return ProjectAtomicTransition(decision, creation is not null, invocation.ReturnRejection, invocation.Node.Value);

                ProcessOperationResult Failure(string code, string message) =>
                    ProcessOperationResult.Failed(new(code, DiagnosticSeverity.Error, message, invocation.Node.Value));
            }
        }

        public void PointRead<TEntity, TInput, TResult>(EntityPointRead<TEntity, TInput, TResult> read)
            where TEntity : class where TInput : notnull where TResult : notnull
        {
            if (!storage.tables.TryGetValue(read.Entity.Definition.StateShape.QualifiedId, out var mapping)
                || !ReferenceEquals(mapping.Entity, read.Entity.Definition))
                throw new ArgumentException("An atomic point read requires its exact registered entity.", nameof(read));
            validateResource?.Invoke(mapping.Entity);
            var repository = new PostgresEntityRepository(mapping.Entity, storage.runtime, mapping.Mapping);
            Links.Add(read.Query.CreateProcessDefinitionLink());
            Reads.Add(read.Reference, Read);

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<ProcessOperationResult> Read(Session session, OperationContext context, ProcessRelationEvaluation evaluation)
            {
                using var operation = session.Enter();
                var value = evaluation.Input.Value ?? throw new InvalidOperationException("Missing point-read input.");
                var input = value.Deserialize<TInput>()!;
                var key = read.Key(input);
                ArgumentException.ThrowIfNullOrWhiteSpace(key);
                var row = await repository.LockLocalRow(session.Transaction, partition, key, context.CancellationToken).ConfigureAwait(false);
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

    sealed class AtomicBinding(NpgsqlDataSource source, InteractionAuthorityScope scope, Participants operations,
        CompiledProcessPlan plan, Func<OperationContext, NpgsqlTransaction, ValueTask>? admit) : IAtomicProcessBinding
    {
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

        public async ValueTask<IAtomicProcessSession> BeginAsync(OperationContext context, ProcessActivationContext activation)
        {
            if (activation.AuthorityScope != scope)
                throw new UnauthorizedAccessException("The invocation is outside the bound authority or tenant.");
            var connection = await source.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
            try
            {
                var tx = await connection.BeginTransactionAsync(isolation, context.CancellationToken).ConfigureAwait(false);
                if (admit is not null)
                    await admit(context, tx).ConfigureAwait(false);
                return new Session(connection, tx, operations);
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

    sealed class Session(NpgsqlConnection connection, NpgsqlTransaction transaction, Participants operations) : IAtomicProcessSession
    {
        LockedRow lastLock;
        const int Idle = 0, Busy = 1, Closed = 2;
        int state;
        internal NpgsqlTransaction Transaction => transaction;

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

        public ValueTask CommitAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref state, Closed, Idle) != Idle)
                throw new InvalidOperationException("Atomic session is busy or closed.");
            lastLock = default;
            return new(transaction.CommitAsync(cancellationToken));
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
