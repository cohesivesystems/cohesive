using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Cohesive.Api.Execution.Services;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Storage;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Attaches native PostgreSQL mappings to application service resolution.</summary>
public static class PostgresServicePersistenceExtensions
{
    /// <summary>Prepares model-owned storage using the DI-owned source keyed by the declared database identity.</summary>
    /// <param name="bindings">Frozen storage declaration.</param>
    /// <param name="services">Host services owning the native data source and optional history client.</param>
    /// <param name="authority">Repository provenance authority.</param>
    /// <param name="cancellationToken">Preparation cancellation.</param>
    /// <returns>Prepared persistence borrowing the native clients.</returns>
    /// <exception cref="ArgumentNullException">Bindings or services is null.</exception>
    /// <exception cref="InvalidOperationException">The keyed source is absent or storage admission fails.</exception>
    public static Task<PostgresPreparedPersistence> PrepareAsync(this PostgresPersistenceBindings bindings,
        IServiceProvider services, string authority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(services);
        return bindings.PrepareAsync(services, services.GetRequiredKeyedService<NpgsqlDataSource>(bindings.Database.Value), authority, cancellationToken);
    }

    /// <summary>Exposes the prepared registration and its model-declared attachments to services.</summary>
    /// <param name="prepared">Prepared persistence borrowing caller-owned native clients.</param>
    /// <returns>A resolver sharing repositories and queries without opening a connection.</returns>
    /// <exception cref="ArgumentNullException">Prepared persistence is null.</exception>
    public static IServicePersistence ForServices(this PostgresPreparedPersistence prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return prepared.Persistence.ForServices(prepared.Receipts, prepared.History, prepared.Outbox);
    }

    /// <summary>Creates one host-owned repository scope over existing native mappings.</summary>
    /// <param name="persistence">Caller-owned native persistence.</param>
    /// <param name="receipts">Optional validated receipt storage from the same data source.</param>
    /// <param name="stateHistory">Optional schema-validated state authority for all registered entities.</param>
    /// <param name="outbox">Optional validated direct-transition outbox, independent of state authority.</param>
    /// <param name="atomicReceipts">StateOnly explicitly allows existing-row commands to share mappings used for receipt writes elsewhere. Attached stores still cannot be bypassed.</param>
    /// <param name="authorizeQuery">Additional permission for an exact bounded projection after command admission. Required for atomic relation queries.</param>
    /// <returns>A resolver sharing repositories by exact observation contract. No connection is opened.</returns>
    public static IServicePersistence ForServices(this PostgresPersistenceRegistration persistence,
        PostgresTransitionReceiptStorage? receipts = null, PostgresEntityHistoryStorage? stateHistory = null, PostgresEntityOutboxStorage? outbox = null,
        AtomicReceiptPolicy atomicReceipts = AtomicReceiptPolicy.Reject,
        Func<OperationContext, ServiceProcessOperation, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery = null)
    {
        ArgumentNullException.ThrowIfNull(persistence);
        if (!Enum.IsDefined(atomicReceipts)) throw new ArgumentOutOfRangeException(nameof(atomicReceipts));
        return new ServicePersistence(persistence, receipts, stateHistory, outbox, atomicReceipts, authorizeQuery);
    }

    sealed class ServicePersistence(PostgresPersistenceRegistration persistence, PostgresTransitionReceiptStorage? receipts, PostgresEntityHistoryStorage? stateHistory, PostgresEntityOutboxStorage? outbox,
        AtomicReceiptPolicy atomicReceipts,
        Func<OperationContext, ServiceProcessOperation, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? authorizeQuery) : IAtomicServicePersistence
    {
        public bool SupportsCurrentMembership => true;

        public IAtomicProcessBinding BindAtomic<TInput, TResult>(ProcessModel<TInput, TResult> model,
            InteractionAuthorityScope scope, ServiceProcessOperation operation, IServiceInvocationAuthorization authorization,
            ParticipantGrant? participant = null)
        {
            // The local transaction path cannot yet enlist these repository attachments.
            if (receipts is not null || stateHistory is not null || outbox is not null)
                throw new NotSupportedException("Atomic PostgreSQL processes cannot bypass configured receipts, history or outbox storage.");
            if (participant is not null && authorization is not IdentityServiceInvocationAuthorization { Directory: not null })
                throw new NotSupportedException("Participant checks require a current membership directory.");
            Func<OperationContext, ExecutionDefinitionReference, PortableValue, ValueTask<bool>>? allowQuery =
                authorizeQuery is null ? null : (context, query, input) => authorizeQuery(context, operation, query, input);
            if (authorization is IdentityServiceInvocationAuthorization { Directory: { } directory } policy)
            {
                if (directory is not PostgresMembershipDirectory postgres ||
                    !ReferenceEquals(postgres.Source, persistence.Runtime.DataSource))
                    throw new NotSupportedException("Current membership requires the same PostgreSQL data source as the command.");
                return persistence.BindAtomicCore(model.Definition, scope, model.Dependencies,
                    (_, snapshot) => ValueTask.FromResult(policy.Owns(snapshot, scope.Tenant!)), null,
                    entity => policy.ValidateResource(operation, entity),
                    (context, tx) => postgres.AdmitAsync(context, tx, policy, operation, scope.Tenant!),
                    authorizeQuery: allowQuery, receipts: atomicReceipts,
                    guarded: participant?.Transition, check: participant is null ? null :
                        (context, tx, row) => PostgresMembershipDirectory.RequireParticipantAsync(context, tx, policy, participant, row));
            }
            return persistence.BindAtomic(model.Definition, scope, model.Dependencies,
                (context, snapshot) => authorization.AuthorizeResourceAsync(context, operation, snapshot),
                validateResource: entity => authorization.ValidateResource(operation, entity),
                authorizeQuery: allowQuery, receipts: atomicReceipts);
        }

        readonly Dictionary<ValueContract, IEntityRepository> repositories = [];
        readonly Dictionary<object, Dictionary<(int Rows, long Bytes), object>> queries = new(ReferenceEqualityComparer.Instance);
        public IEntityRepository Repository(ValueContract observation)
        {
            lock (repositories)
            {
                if (!repositories.TryGetValue(observation, out var repository))
                {
                    var native = (PostgresEntityRepository)persistence.Repository(observation, receipts, stateHistory);
                    repository = outbox is null ? native : new PostgresEntityOutboxRepository(native, outbox);
                    repositories.Add(observation, repository);
                }
                return repository;
            }
        }
        public IRelationQueryReader<TInput, TResult> Query<TInput, TResult>(RelationQuery<TInput, TResult> query,
            int maximumRows, long maximumBytes, RelationQueryConsistency consistency)
        {
            ArgumentNullException.ThrowIfNull(query);
            lock (queries)
            {
                if (!queries.TryGetValue(query, out var bounded)) queries.Add(query, bounded = []);
                var key = (maximumRows, maximumBytes);
                if (!bounded.TryGetValue(key, out var reader))
                    bounded.Add(key, reader = persistence.Query(query, maximumRows, maximumBytes));
                return ServiceQueryConsistencyValidation.Require((IRelationQueryReader<TInput, TResult>)reader, consistency);
            }
        }
    }
}
