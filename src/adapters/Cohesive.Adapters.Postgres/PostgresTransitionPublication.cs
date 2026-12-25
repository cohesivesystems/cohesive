using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.Model;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

// Only the publication binding can enlist an admission. Ordinary subscribers cannot veto a write.
internal interface IRequiredPublication
{
    ValueTask<bool> AdmitAsync(NpgsqlTransaction transaction, string subject, DomainEventEnvelope envelope, CancellationToken ct);
}

public sealed partial class PostgresCommandStore
{
    internal string? PublicationChannel { get; set; }
    internal IRequiredPublication? RequiredPublication { get; set; }
}

internal sealed record ChangePublication(string? Channel, object Declaration, EntityDefinition Entity, string Partition, PostgresSchemaInitialization Initialization,
    ExecutionDefinitionReference Transition, FieldPath Field, DomainEventContractReference Contract,
    Func<TransitionDecision, ObservationValue, ObservationValue, PortableValue?> Project, Func<IRequiredPublication>? Admission);

public sealed partial class PostgresPersistenceBindings
{
    readonly Dictionary<(ExecutionDefinitionId Transition, string? Channel), ChangePublication> publications = [];

    /// <summary>Publish a watched field change from an existing-row transition in a sequential atomic Process.</summary>
    /// <remarks>Declare one projection per transition. The outbox is dedicated to the mapped entity, authority
    /// and partition. Direct repository writes and other transitions do not trigger this declaration.</remarks>
    /// <typeparam name="TEntity">Registered entity.</typeparam>
    /// <typeparam name="TInput">Transition input.</typeparam>
    /// <typeparam name="TOutcome">Transition outcome.</typeparam>
    /// <typeparam name="TFact">Event payload.</typeparam>
    /// <param name="entity">Previously mapped entity.</param>
    /// <param name="change">Exact transition and shared event projection.</param>
    /// <param name="partition">Tenant served by this publication.</param>
    /// <param name="initialization">Outbox and subscription table admission policy.</param>
    /// <returns>This binding for further configuration.</returns>
    /// <exception cref="ArgumentException">An argument, mapping or publication is invalid or duplicated.</exception>
    /// <exception cref="InvalidOperationException">Configuration has already completed.</exception>
    public PostgresPersistenceBindings PublishChanges<TEntity, TInput, TOutcome, TFact>(
        DomainEntity<TEntity> entity, TransitionChange<TEntity, TInput, TOutcome, TFact> change,
        string partition, PostgresSchemaInitialization initialization = PostgresSchemaInitialization.ValidateOnly)
        where TEntity : notnull where TFact : notnull
        => PublishCore(entity, change, partition, initialization, null);

    /// <summary>Realize a named retained subject feed in a dedicated transactional PostgreSQL outbox.</summary>
    /// <param name="entity">Mapped event owner.</param>
    /// <param name="channel">Exact publication declared on the transition.</param>
    /// <param name="partition">Trusted publisher partition.</param>
    /// <param name="initialization">Outbox schema policy.</param>
    /// <returns>This binding.</returns>
    /// <exception cref="ArgumentException">The mapping or publication is incompatible.</exception>
    public PostgresPersistenceBindings UsePostgresOutbox<TEntity, TInput, TOutcome, TFact>(
        DomainEntity<TEntity> entity, EventChannel<TEntity, TInput, TOutcome, TFact> channel,
        string partition, PostgresSchemaInitialization initialization = PostgresSchemaInitialization.ValidateOnly)
        where TEntity : notnull where TFact : notnull =>
        PublishCore(entity, channel, partition, initialization, null);

    internal PostgresPersistenceBindings PublishCore<TEntity, TInput, TOutcome, TFact>(
        DomainEntity<TEntity> entity, TransitionChange<TEntity, TInput, TOutcome, TFact> change,
        string partition, PostgresSchemaInitialization initialization, Func<IRequiredPublication>? admission)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        if (!Enum.IsDefined(initialization)) throw new ArgumentOutOfRangeException(nameof(initialization));
        return state.Edit(() =>
        {
            var mapping = Mapping(entity);
            if (mapping.Table.SchemaName is null || change.Event.EntityId != entity.Definition.Shape.Id)
                throw new ArgumentException("Change publication needs a schema-qualified mapping for the event owner.", nameof(entity));
            var reference = change.Transition.Reference;
            var channel = (change as EventChannel<TEntity, TInput, TOutcome, TFact>)?.Name;
            if (channel is null && !change.Transition.Definition.Changes.IsDefaultOrEmpty)
                throw new ArgumentException("Bind declared change events through their channels.", nameof(change));
            if (publications.Values.Any(p =>
                    p.Transition.DefinitionId == reference.DefinitionId &&
                        (p.Transition != reference || p.Contract == change.Event.Contract.Reference) ||
                    channel is not null && p.Channel == channel && p.Entity.Shape.Id == entity.Definition.Shape.Id && p.Partition == partition))
                throw new ArgumentException("Use a distinct channel and event per transition and one exact producer revision.", nameof(change));
            if (publications.Values.Any(p => (p.Admission is not null || admission is not null)
                    && p.Entity.Shape.Id == entity.Definition.Shape.Id && p.Partition == partition
                    && p.Contract == change.Event.Contract.Reference))
                throw new ArgumentException("Exclusive admission requires one publisher of this event per partition.", nameof(change));
            publications.Add((reference.DefinitionId, channel), new(channel, change, entity.Definition, partition, initialization, reference,
                change.Field, change.Event.Contract.Reference, change.ProjectPayload, admission));
            return this;
        });
    }
}

public sealed partial class PostgresPersistenceRegistration
{
    sealed record Publication(ChangePublication Rule, InteractionAuthorityScope Scope,
        PostgresEntityOutboxStorage Storage, PostgresCommandStore Store);
    readonly Dictionary<ExecutionDefinitionId, List<Publication>> publications = [];

    internal async Task InstallPublication(ChangePublication rule, CancellationToken ct)
    {
        var mapping = tables[rule.Entity.StateShape.QualifiedId].Mapping;
        var db = runtime.DataSource;
        var scope = new InteractionAuthorityScope(runtime.Authority, rule.Partition);
        var schema = mapping.Table.SchemaName!.Value.Value;
        // Separate subscriber cursors and history by authority, subject type, physical table and tenant.
        var source = new List<string> { mapping.Table.TableName.Value, rule.Entity.Shape.Id.Value, scope.Authority, rule.Partition };
        if (rule.Channel is not null) source.Add(rule.Channel);
        var table = "changes_" + Identity([.. source])[..32];
        var storage = await PostgresSchemaPreparation.PrepareAsync(db, new PostgresEntityOutboxOptions(schema, table),
            rule.Initialization, static options => options.SchemaSql,
            static (options, source, policy, token) => options.AdmitAsync(source, policy, token), ct).ConfigureAwait(false);
        var repo = new PostgresEntityOutboxRepository(ResolveRepository(ValueContract.FromShape(rule.Entity.Shape)), storage!);
        var store = await PostgresCommandStore.OpenReadersAsync(db, schema, table, scope, rule.Initialization,
            repo, storage!, ct, publicationOwner: this).ConfigureAwait(false);
        store.PublicationChannel = rule.Channel;
        store.RequiredPublication = rule.Admission?.Invoke();
        if (!publications.TryGetValue(rule.Transition.DefinitionId, out var feeds))
            publications.Add(rule.Transition.DefinitionId, feeds = []);
        feeds.Add(new(rule, scope, storage!, store));
    }

    static string Identity(params string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    List<Publication>? PublicationFor<TEntity, TInput, TOutcome>(Transition<TEntity, TInput, TOutcome> transition)
        where TEntity : notnull
    {
        publications.TryGetValue(transition.Reference.DefinitionId, out var feeds);
        if (feeds is not null && feeds.Any(p => p.Rule.Transition != transition.Reference))
            throw new ArgumentException("The registered publication requires the exact transition revision and fingerprint.");
        var projections = transition.Definition.Changes;
        if (!projections.IsDefaultOrEmpty && (feeds is null || feeds.Count != projections.Length))
            throw new ArgumentException("Bind every declared change to an outbox before preparing the transition.", nameof(transition));
        return feeds;
    }

    /// <summary>Resolve the retained event log for a registered change, including typed history and subscriptions.</summary>
    /// <typeparam name="TEntity">Registered entity.</typeparam>
    /// <typeparam name="TInput">Transition input.</typeparam>
    /// <typeparam name="TOutcome">Transition outcome.</typeparam>
    /// <typeparam name="TFact">Event payload.</typeparam>
    /// <param name="change">Registered publication declaration.</param>
    /// <returns>The command store shared by publications for this source and partition.</returns>
    /// <exception cref="ArgumentException">The declaration is missing or differs from the registered publication.</exception>
    public PostgresCommandStore Publications<TEntity, TInput, TOutcome, TFact>(
        TransitionChange<TEntity, TInput, TOutcome, TFact> change) where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(change);
        var source = PublicationFor(change.Transition)?.Find(p => ReferenceEquals(p.Rule.Declaration, change));
        if (source is null)
            throw new ArgumentException("The change is not registered for publication.", nameof(change));
        return source.Store;
    }

    // Defer the commit gate until business row locks and updates are complete. A later refusal
    // discards this session and its unpublished snapshots. Keep invocation order within each log.
    sealed partial class Session
    {
        List<(PostgresEntityOutboxOptions Log, PostgresEntityRepository Repository, EntityCommitResult Result)>? events;

        internal async ValueTask<bool> StageAsync(List<Publication> feeds, PostgresEntityRepository repository,
            TransitionDecision decision, EntitySnapshot before, EntitySnapshot saved, ExecutionProvenance provenance, CancellationToken ct)
        {
            foreach (var publication in feeds)
                if (!await StageOneAsync(publication, repository, decision, before, saved, provenance, ct).ConfigureAwait(false))
                    return false;
            return true;
        }

        async ValueTask<bool> StageOneAsync(Publication publication, PostgresEntityRepository repository, TransitionDecision decision,
            EntitySnapshot before, EntitySnapshot saved, ExecutionProvenance provenance, CancellationToken ct)
        {
            var rule = publication.Rule;
            var payload = rule.Project(decision, before.Entity.Observation.Value, saved.Entity.Observation.Value);
            if (payload is null) return true;

            var entity = saved.Entity;
            var subject = new InteractionEntityReference(new(repository.EntityType), entity.EntityId);
            var node = decision.Patch.First(p => p.Changed && p.Path.Overlaps(rule.Field)).Node;
            var outcome = decision.Evidence.Trace.Last(t => t.Kind == TransitionTraceEventKind.OutcomeReturned).Node;
            var key = Identity("change/v1", publication.Scope.Authority, rule.Partition, repository.EntityType,
                entity.EntityId.Value, entity.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                rule.Contract.Definition.DefinitionId.Value, rule.Contract.Definition.RevisionId.Value);
            var envelope = new DomainEventEnvelope(InteractionEnvelope.CurrentSchemaVersion,
                new(new(key), new TransitionInteractionOrigin(rule.Transition, node, subject, outcome),
                    new(decision.Evidence.Activation.Value), null, publication.Scope, new(key), null,
                    new(InteractionDurabilityDemand.Durable, InteractionVisibilityDemand.AfterOriginCommit), provenance),
                rule.Contract, payload);
            if (publication.Store.RequiredPublication is { } admission &&
                !await admission.AdmitAsync(transaction, entity.EntityId.Value, envelope, ct).ConfigureAwait(false))
                return false;
            (events ??= []).Add((publication.Storage.Options, repository, new(saved, [envelope])));
            return true;
        }

        async ValueTask PublishAndCommit(CancellationToken ct)
        {
            string? locked = null;
            foreach (var item in events!.OrderBy(e => e.Log.Commits, StringComparer.Ordinal))
            {
                if (item.Log.Commits != locked)
                {
                    await PostgresEntityRepository.LockOutbox(ct, item.Log, connection, transaction).ConfigureAwait(false);
                    locked = item.Log.Commits;
                }
                await item.Repository.AppendOutbox(ct, item.Log, connection, transaction, item.Result).ConfigureAwait(false);
            }
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }
}
