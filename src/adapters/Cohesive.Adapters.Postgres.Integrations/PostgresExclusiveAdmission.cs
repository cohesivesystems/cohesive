using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

public static partial class PostgresEventSubscriptions
{
    /// <summary>Bind a named feed and its required admission to the same PostgreSQL transaction.</summary>
    /// <param name="storage">Source registration.</param>
    /// <param name="entity">Mapped owner.</param>
    /// <param name="channel">Named publication.</param>
    /// <param name="partition">Trusted publisher partition.</param>
    /// <param name="required">Exact admitted reaction hosted by the reader.</param>
    /// <param name="initialization">Schema policy.</param>
    /// <returns>The storage builder.</returns>
    /// <exception cref="ArgumentException">Source or policy mismatch.</exception>
    public static PostgresPersistenceBindings UsePostgresOutbox<TEntity, TEdit, TOutcome, TFact, TInput, TResult>(
        this PostgresPersistenceBindings storage, DomainEntity<TEntity> entity,
        EventChannel<TEntity, TEdit, TOutcome, TFact> channel, string partition,
        DurableProcessSubscription<TEntity, TFact, TInput, TResult> required,
        PostgresSchemaInitialization initialization = PostgresSchemaInitialization.ValidateOnly)
        where TEntity : notnull where TFact : notnull =>
        storage.PublishChanges(entity, channel, partition, required, initialization: initialization);

    /// <summary>Enlist a required durable reaction at the source. Only matching facts reserve
    /// the publishing subject. The assignment and event roll back together on denial.</summary>
    /// <param name="storage">Registration owning the source and its outbox.</param>
    /// <param name="entity">Mapped subject.</param>
    /// <param name="change">Exact watched transition.</param>
    /// <param name="partition">Trusted source partition.</param>
    /// <param name="required">Same declaration used by the hosted reader.</param>
    /// <param name="eligible">Optional pure local routing check on the actual event. Never perform I/O here.</param>
    /// <param name="initialization">Outbox and admission schema policy.</param>
    /// <returns>The original storage builder.</returns>
    /// <exception cref="ArgumentException">The event or admission policy is incompatible.</exception>
    public static PostgresPersistenceBindings PublishChanges<TEntity, TEdit, TOutcome, TFact, TInput, TResult>(
        this PostgresPersistenceBindings storage, DomainEntity<TEntity> entity,
        TransitionChange<TEntity, TEdit, TOutcome, TFact> change, string partition,
        DurableProcessSubscription<TEntity, TFact, TInput, TResult> required, Func<TFact, bool>? eligible = null,
        PostgresSchemaInitialization initialization = PostgresSchemaInitialization.ValidateOnly)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(required);
        if (required.ExclusiveReleaseResult is null || required.Source.Contract != change.Event.Contract.Reference ||
            required.Source.EntityId != change.Event.EntityId ||
            required.Source.Channel != (change as EventChannel<TEntity, TEdit, TOutcome, TFact>)?.Name)
            throw new ArgumentException("The required reaction must declare exclusive admission for this event.", nameof(required));
        if (required.RouteMatch is not null && eligible is not null)
            throw new ArgumentException("A routed reaction already declares eligibility.", nameof(eligible));
        var allows = required.AllowsRoute ?? eligible;
        return storage.PublishCore(entity, change, partition, initialization, () =>
            new ExclusiveAdmission(required, envelope =>
            {
                if (!required.Source.TryRead(envelope, out var fact)) return null;
                return allows?.Invoke(fact) ?? true;
            }));
    }

    // The event is the durable intent. A claim outlives the publisher, the reader lease and
    // even terminal refusal. Never infer availability from a missing or stale Process head.
    sealed class ExclusiveAdmission(object declaration, Func<DomainEventEnvelope, bool?> select) : IRequiredPublication
    {
        public object Declaration => declaration;
        volatile string? authority;

        // Called after the durable live boundary and the policy snapshot have been installed.
        internal void Enable(string key) => authority = key;

        public async ValueTask<bool> AdmitAsync(NpgsqlTransaction transaction, string subject,
            DomainEventEnvelope envelope, CancellationToken ct)
        {
            var accepted = select(envelope);
            if (!accepted.HasValue) return true;
            if (!accepted.Value) return false;
            var key = authority ?? throw new InvalidOperationException("The required subscription has not bound its live boundary.");
            await using var claim = new NpgsqlCommand("""
                INSERT INTO cohesive.subscription_process_claims (authority,subject,emission)
                VALUES ($1,$2,$3) ON CONFLICT (authority,subject) DO NOTHING
                """, transaction.Connection, transaction);
            claim.Parameters.AddWithValue(key);
            claim.Parameters.AddWithValue(subject);
            claim.Parameters.AddWithValue(envelope.Context.EmissionId.Value);
            return await claim.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
        }
    }
}
