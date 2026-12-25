using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Immutable;
using Cohesive.Execution;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Physical;
using Cohesive.Storage.Materialization;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Explicit offline placement, CDC and execution policy for one PostgreSQL materialization partition.</summary>
public sealed record PostgresMaterializationStorageOptions
{
    /// <summary>Field mapped as the partition on every entity.</summary>
    public required string PartitionField { get; init; }
    /// <summary>Physical relation planning limits.</summary>
    public required RelationQueryPhysicalPlanningPolicy Planning { get; init; }
    /// <summary>Read limits and mandatory logical partition scope.</summary>
    public required PostgresRelationQuerySourcePolicy Reads { get; init; }
    /// <summary>Rebuild and activation limits.</summary>
    public required MaterializationRebuildLimits Rebuild { get; init; }
    /// <summary>Dedicated pgoutput publication.</summary>
    public required string Publication { get; init; }
    /// <summary>Stable slot naming recipe, evaluated once per input during declaration.</summary>
    public required Func<RelationQueryInputId, string> Slot { get; init; }
    /// <summary>Optional retained event feeds keyed by canonical relation input. Each replaces that input's WAL
    /// slot and borrows the prepared baseline reader. The producer must atomically append every mutation.</summary>
    public ImmutableDictionary<RelationQueryInputId, Func<PostgresMaterializationSource, IMaterializationRetainedChangeSource>> EventSources { get; init; } =
        ImmutableDictionary<RelationQueryInputId, Func<PostgresMaterializationSource, IMaterializationRetainedChangeSource>>.Empty;
    /// <summary>Native replication read policy.</summary>
    public required PostgresLogicalReplicationSourcePolicy Replication { get; init; }
    /// <summary>Configured progress authority and native schema.</summary>
    public required PostgresMaterializationStateStoreOptions Checkpoints { get; init; }
    /// <summary>Stable provider interpretation identity.</summary>
    public required string Provider { get; init; }
    /// <summary>Explicit host concurrency evidence.</summary>
    public required MaterializationPhysicalCapacityDomain Capacity { get; init; }
    /// <summary>Caller-owned producer and source provenance.</summary>
    public required ExecutionProvenance Provenance { get; init; }
}

/// <summary>Storage-model contribution deriving readers, CDC inputs and rebuild bindings from one declaration.</summary>
/// <remarks>Construction performs no native IO. Bind borrows clients; InitializeSourcesAsync is separately opt-in.</remarks>
public sealed class PostgresMaterializationStorage
{
    readonly PostgresPersistenceBindings bindings;
    readonly PostgresMaterializationRelation relation;
    readonly PostgresMaterializationStorageOptions options;
    readonly ImmutableDictionary<RelationQueryInputId, string> slots;

    /// <summary>Prepares immutable native placement and retains explicit operational policy.</summary>
    /// <param name="bindings">Existing entity mappings; no parallel resource catalog.</param>
    /// <param name="materialization">Admitted semantic declaration.</param>
    /// <param name="options">Native configuration and operating guarantees.</param>
    /// <exception cref="ArgumentException">A policy, mapping, partition or slot declaration is invalid.</exception>
    public PostgresMaterializationStorage(PostgresPersistenceBindings bindings, PreparedMaterialization materialization,
        PostgresMaterializationStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(materialization);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Reads);
        ArgumentNullException.ThrowIfNull(options.Planning);
        ArgumentNullException.ThrowIfNull(options.Rebuild);
        ArgumentNullException.ThrowIfNull(options.Replication);
        ArgumentNullException.ThrowIfNull(options.Checkpoints);
        ArgumentNullException.ThrowIfNull(options.Capacity);
        ArgumentNullException.ThrowIfNull(options.Provenance);
        ArgumentNullException.ThrowIfNull(options.Slot);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Provider);
        _ = PostgresSqlDialect.Identifier(options.Publication);
        if (options.Reads.PartitionScope is null)
            throw new ArgumentException("Materialization reads require an explicit partition scope.", nameof(options));
        this.bindings = bindings;
        this.options = options;
        Materialization = materialization;
        relation = new(bindings, materialization, options.PartitionField, options.Planning);
        ArgumentNullException.ThrowIfNull(options.EventSources);
        foreach (var entry in options.EventSources)
            if (entry.Value is null || !materialization.Document.Definition.Sources.Any(source => source.Input == entry.Key))
                throw new ArgumentException("An event feed must bind a declared relation input.", nameof(options));
        var names = new HashSet<string>(StringComparer.Ordinal);
        var declared = ImmutableDictionary.CreateBuilder<RelationQueryInputId, string>();
        foreach (var input in materialization.Document.Definition.Sources)
        {
            if (options.EventSources.ContainsKey(input.Input)) continue;
            var name = options.Slot(input.Input);
            if (string.IsNullOrWhiteSpace(name) || name.Length > 63 || name.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')) || !names.Add(name))
                throw new ArgumentException("Replication slots must be distinct PostgreSQL lowercase slot identifiers.", nameof(options));
            declared.Add(input.Input, name);
        }
        slots = declared.ToImmutable();
    }

    /// <summary>Exact prepared semantic authority.</summary>
    public PreparedMaterialization Materialization { get; }

    /// <summary>Explicitly initializes declared source publication, slots and checkpoint storage.</summary>
    /// <param name="database">Borrowed native pool for the declared database.</param>
    /// <param name="cancellationToken">Cancels initialization.</param>
    /// <returns>Completion after native initialization; no target or live route is changed.</returns>
    public async Task InitializeSourcesAsync(NpgsqlDataSource database, CancellationToken cancellationToken = default)
    {
        var state = new PostgresMaterializationStateStore(database, options.Checkpoints);
        var tables = relation.Reads.Impact.Placement.Bindings
            .Where(binding => slots.ContainsKey(binding.Input))
            .Select(binding => bindings.Mapping(binding.Shape).Table).Distinct();
        if (slots.Count > 0)
            await PostgresLogicalReplicationPreparation.InitializeAsync(database, tables, options.Publication,
                slots.Values, state, cancellationToken).ConfigureAwait(false);
        await state.EnsureCreatedAsync(Cohesive.Prelude.OperationContext.Create(cancellationToken: cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>Required key in the ForReads section: base64 CDC position authentication key.</summary>
    public const string PositionKeyConfigurationKey = "PositionKey";
    /// <summary>Required key in the ForReads section: nonempty replication-slot incarnation.</summary>
    public const string SlotGenerationConfigurationKey = "SlotGeneration";

    /// <summary>Declares DI-backed source admission with configuration deferred until selected reads are prepared.</summary>
    /// <param name="configurationSection">Section containing PositionKey (base64) and SlotGeneration.</param>
    /// <returns>Offline source binding reusing this declaration and its existing native resource identity.</returns>
    public IMaterializationReadSourceBinding ForReads(string configurationSection)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configurationSection);
        return new ReadSource(this, configurationSection);
    }

    sealed class ReadSource(PostgresMaterializationStorage owner, string configurationSection) : IMaterializationReadSourceBinding
    {
        public PreparedMaterialization Materialization => owner.Materialization;
        public PreparedMaterializationReadSource Prepare(IServiceProvider services)
        {
            ArgumentNullException.ThrowIfNull(services);
            var section = services.GetRequiredService<IConfiguration>().GetSection(configurationSection);
            var key = Convert.FromBase64String(section[PositionKeyConfigurationKey]
                ?? throw new InvalidOperationException($"{section.Path}:{PositionKeyConfigurationKey} is required for read-plan admission."));
            var incarnation = section[SlotGenerationConfigurationKey]
                ?? throw new InvalidOperationException($"{section.Path}:{SlotGenerationConfigurationKey} is required for read-plan admission.");
            ArgumentException.ThrowIfNullOrWhiteSpace(incarnation);
            return (target, ct) => owner.BindAsync(services, target, key, incarnation, ct);
        }
    }

    /// <summary>Binds the declaration using host-owned clients keyed by its existing database identity.</summary>
    /// <param name="services">Keyed NpgsqlDataSource and PostgresLogicalReplicationConnectionFactory registrations.</param>
    /// <param name="target">Host-owned materialization target.</param><param name="authenticationKey">CDC position authentication key.</param>
    /// <param name="slotGeneration">Explicit replication-slot incarnation.</param><param name="cancellationToken">Cancels native preflight.</param>
    /// <returns>Admitted native ports; no ownership of registered clients is transferred.</returns>
    /// <exception cref="InvalidOperationException">A required keyed native resource is missing.</exception>
    public Task<BoundMaterialization> BindAsync(IServiceProvider services, IMaterializationTarget target,
        ReadOnlyMemory<byte> authenticationKey, string slotGeneration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(services);
        return BindAsync(services.GetRequiredKeyedService<NpgsqlDataSource>(bindings.Database.Value),
            services.GetRequiredKeyedService<PostgresLogicalReplicationConnectionFactory>(bindings.Database.Value),
            target, authenticationKey, slotGeneration, cancellationToken);
    }

    /// <summary>Preflights borrowed native clients and resolves the declared materialization; performs no DDL.</summary>
    /// <param name="database">Borrowed native pool; database identity and authority come from this declaration.</param>
    /// <param name="replicationConnectionFactory">Creates caller-configured native replication connections, owned per operation.</param>
    /// <param name="target">Admitted target, owned by the host.</param>
    /// <param name="authenticationKey">Persistent position-authentication key.</param>
    /// <param name="slotGeneration">Explicit slot incarnation retained across restart.</param>
    /// <param name="cancellationToken">Cancels native admission.</param>
    /// <returns>Shared bound runtime borrowing all native resources.</returns>
    /// <exception cref="ArgumentException">Native identity or declared policy is inconsistent.</exception>
    public async Task<BoundMaterialization> BindAsync(NpgsqlDataSource database, PostgresLogicalReplicationConnectionFactory replicationConnectionFactory, IMaterializationTarget target,
        ReadOnlyMemory<byte> authenticationKey, string slotGeneration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(replicationConnectionFactory);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(slotGeneration);
        var partition = await BindPartitionAsync(database, replicationConnectionFactory, authenticationKey, slotGeneration, cancellationToken);
        var compilation = MaterializationPartitionedRebuildCompiler.Compile(Materialization.Document, relation.Plan,
            options.Rebuild, options.Provider, target.Descriptor, [partition], Materialization.Impact, options.Capacity, options.Provenance);
        var state = new PostgresMaterializationStateStore(database, options.Checkpoints);
        return new(compilation, target, state, state);
    }

    internal async Task<MaterializationPartitionBinding> BindPartitionAsync(NpgsqlDataSource database,
        PostgresLogicalReplicationConnectionFactory replicationConnectionFactory, ReadOnlyMemory<byte> authenticationKey,
        string slotGeneration, CancellationToken cancellationToken)
    {
        var native = new PostgresNpgsqlRuntimeBinding(bindings.Database, database, options.Checkpoints.AuthorityId,
            logicalReplicationConnectionFactory: replicationConnectionFactory);
        return await relation.BindAsync(Materialization.Document, native.DataSource, native, options.Reads,
            options.Reads.PartitionScope!.CanonicalValue, authenticationKey, input => new(options.Publication, slots[input], slotGeneration,
                expectedReplicaIdentity: new(PostgresLogicalReplicationReplicaIdentityKind.Full),
                beforeImageRequirement: PostgresLogicalReplicationBeforeImageRequirement.Required),
            options.Replication, options.EventSources, cancellationToken).ConfigureAwait(false);
    }

    internal PostgresMaterializationStateStore CheckpointStore(NpgsqlDataSource database) => new(database, options.Checkpoints);

    /// <summary>Declare a durable schedule over the tables selected by the prepared impact plan.</summary>
    public PostgresRowsSchedule Schedule(NpgsqlDataSource database, string name) => new(database,
        relation.Reads.Impact.Placement.Bindings.Select(binding => bindings.Mapping(binding.Shape).Table.ToSql(PostgresSqlDialect.Instance)).Distinct(), name);

    internal PostgresRelationQuerySourcePolicy ReadLimits => options.Reads;

    /// <summary>Bind a hosted catch-up worker to an initialized flat target whose selected field
    /// is the identity of the prepared relation root. The target binding determines the durable generation and worker lease.</summary>
    public Task<PostgresRootedRowsWorker<TRow>> BindRowsWorkerAsync<TRow>(NpgsqlDataSource database,
        PostgresLogicalReplicationConnectionFactory replication, ReadOnlyMemory<byte> positionKey, string slotGeneration,
        PostgresMaterializedRows<TRow> target, System.Linq.Expressions.Expression<Func<TRow, string>> rootKey,
        TimeSpan interval, PostgresRowsSchedule? schedule = null, CancellationToken cancellationToken = default) =>
        BindRowsWorkerAsync(database, database, replication, positionKey, slotGeneration, target, rootKey, interval, schedule, cancellationToken);

    /// <summary>Bind a worker with a separate unpooled, non-enlisting lease source. Both sources are borrowed.</summary>
    public async Task<PostgresRootedRowsWorker<TRow>> BindRowsWorkerAsync<TRow>(NpgsqlDataSource database,
        NpgsqlDataSource operatorDataSource, PostgresLogicalReplicationConnectionFactory replication,
        ReadOnlyMemory<byte> positionKey, string slotGeneration, PostgresMaterializedRows<TRow> target,
        System.Linq.Expressions.Expression<Func<TRow, string>> rootKey, TimeSpan interval,
        PostgresRowsSchedule? schedule = null, CancellationToken cancellationToken = default)
    {
        PostgresSessionLease.RequireUnpooled(operatorDataSource, nameof(operatorDataSource));
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        var partition = await BindPartitionAsync(database, replication, positionKey, slotGeneration, cancellationToken);
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target.PublicationIdentity));
        return new(database, operatorDataSource, this, target, rootKey, partition, System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(digest),
            Convert.ToHexStringLower(digest), interval, schedule);
    }
}
