using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Initial rows for one trusted host partition, independent of schema preparation.</summary>
public sealed class PostgresPartitionInitialization
{
    internal sealed record Row(PostgresEntityRepository Repository, EntityWriteRequest Write);
    readonly PostgresPersistenceRegistration registration;
    readonly Dictionary<(string Table, string Id), Row> rows = [];
    readonly AuthoringState<Row[]> plan;

    internal PostgresPartitionInitialization(PostgresPersistenceRegistration registration, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        this.registration = registration;
        Key = key;
        // Hosts declaring the same rows in different orders must acquire their locks in the same order.
        plan = new(() => rows.Count == 0
            ? throw new InvalidOperationException("Declare at least one initial entity for this partition.")
            : rows.OrderBy(pair => pair.Key.Table, StringComparer.Ordinal)
                .ThenBy(pair => pair.Key.Id, StringComparer.Ordinal).Select(pair => pair.Value).ToArray());
    }

    internal Row[] Freeze() => plan.Value;

    /// <summary>The partition supplied by the host.</summary>
    public string Key { get; }

    /// <summary>Declare a version-one entity to create only when its partition and identity are absent.</summary>
    /// <typeparam name="T">Mapped entity state.</typeparam>
    /// <param name="entity">Exact entity declaration registered with this store.</param>
    /// <param name="initial">Initial state including the mapped identity and this partition's key.</param>
    /// <returns>The current declaration for additional rows.</returns>
    /// <exception cref="ArgumentException">Missing mapping, duplicate identity or incorrect partition.</exception>
    /// <exception cref="InvalidOperationException">The declaration has already been frozen.</exception>
    public PostgresPartitionInitialization Ensure<T>(DomainEntity<T> entity, T initial) where T : notnull =>
        plan.Edit(() =>
        {
            ArgumentNullException.ThrowIfNull(initial);
            var mapping = registration.Bindings.Mapping(entity);
            var image = ObservationValue.FromObject(initial);
            var id = image.GetProperty(mapping.IdentityField).GetRequiredString();
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            var snapshot = entity.Definition.CreateState(id, image.Fields!, version: 1).Snapshot;
            if (!StringComparer.Ordinal.Equals(snapshot.Observation.GetField(mapping.PartitionField).GetRequiredString(), Key))
                throw new PreparationArgumentException("postgres.partitionKeyMismatch",
                    "The initial entity belongs to a different partition. Use the key supplied by the host.", nameof(initial));
            var table = mapping.Table.ToSql(PostgresSqlDialect.Instance);
            if (!rows.TryAdd((table, id), new(new(entity.Definition, registration.Runtime, mapping), new(snapshot))))
                throw new PreparationArgumentException("postgres.partitionDuplicate",
                    "Declare each initial identity only once across initialForPartition and Ensure.", nameof(initial));
            return this;
        });
}

public sealed partial class PostgresPersistenceRegistration
{
    /// <summary>Check one required row in an already initialized partition without seeding or locking it.</summary>
    /// <remarks>Probe every required partition separately. A startup declaration alone is not evidence of a persisted row.</remarks>
    /// <param name="entity">Exact registered entity declaration.</param>
    /// <param name="partitionKey">Trusted partition to verify.</param>
    /// <param name="id">Required entity identity within this partition.</param>
    /// <param name="cancellationToken">Cancels the repository read.</param>
    /// <exception cref="PreparationException">The expected row was absent in this partition.</exception>
    public async Task ValidatePartitionRowAsync<T>(DomainEntity<T> entity, string partitionKey, string id,
        CancellationToken cancellationToken = default) where T : notnull
    {
        // EntityReadOptions normalizes blank keys to an unscoped read. Never permit that here.
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var context = OperationContext.Create(cancellationToken: cancellationToken);
        var snapshot = await Repository(entity).TryGet(context, id, new(partitionKey: partitionKey)).ConfigureAwait(false);
        if (snapshot is null)
            throw new MissingPartitionRow(typeof(T));
    }

    sealed class MissingPartitionRow(Type entity)
        : PreparationException("storage", "postgres.partitionRowMissing",
            $"Required {entity.Name} row is absent in the checked partition. " +
            "Initialize each partition before serving, including when schema preparation is skipped. " +
            "Use AddPostgresPartition with Ensure or InitializePartitionAsync for plain mappings.");

    /// <summary>Apply just the declared mapping defaults to a trusted host partition.</summary>
    public Task<int> InitializePartitionAsync(string key, CancellationToken cancellationToken = default) =>
        InitializePartitionAsync(key, static _ => { }, cancellationToken);

    /// <summary>Create absent mapping defaults and additional rows in one transaction, retaining existing versions.</summary>
    /// <remarks>For trusted bootstrap of plain mappings. Prepare tables first. Concurrent starters share
    /// the mapped unique key. A later default does not migrate an existing row.</remarks>
    /// <param name="key">Trusted partition key.</param>
    /// <param name="configure">Synchronous declaration of initial rows, validated before opening the connection.</param>
    /// <param name="cancellationToken">Cancels initialization and rolls back uncommitted work.</param>
    /// <returns>Number of rows created by this invocation.</returns>
    /// <exception cref="NotSupportedException">History, receipt or outbox behavior would be bypassed.</exception>
    public Task<int> InitializePartitionAsync(string key, Action<PostgresPartitionInitialization> configure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configure);
        cancellationToken.ThrowIfCancellationRequested();
        return ApplyPartitionAsync(key, PreparePartition(key, configure), cancellationToken);
    }

    internal PostgresPartitionInitialization.Row[] PreparePartition(string key, Action<PostgresPartitionInitialization> configure)
    {
        if (bindings.HistoryConfiguration is not null || bindings.OutboxOptions is not null || bindings.ReceiptOptions is not null)
            throw new NotSupportedException("Partition initialization requires plain mappings without history, receipts or outbox.");
        var partition = new PostgresPartitionInitialization(this, key);
        bindings.ApplyDefaults(partition);
        configure(partition);
        return partition.Freeze();
    }

    internal Task<int> ApplyPartitionAsync(string key, PostgresPartitionInitialization.Row[] rows, CancellationToken cancellationToken)
    {
        var context = OperationContext.Create(cancellationToken: cancellationToken);
        return InTransactionAsync(System.Data.IsolationLevel.ReadCommitted, async scope =>
        {
            var transaction = scope.Borrow(this);
            var count = 0;
            foreach (var row in rows)
                if (await row.Repository.EnsureInitialAsync(context, transaction, key, row.Write).ConfigureAwait(false))
                    count++;
            return count;
        }, cancellationToken);
    }
}

public sealed partial class PostgresEntityRepository
{
    internal async Task<bool> EnsureInitialAsync(OperationContext context, NpgsqlTransaction transaction,
        string partition, EntityWriteRequest write)
    {
        ValidateLocalWrite(partition, write);
        var id = write.Entity.EntityId.Value;
        // Use the repository's scoped ON CONFLICT target even on restart. This also rejects a table
        // missing its unique key when it already contains a matching row.
        var template = sql.CreateIfAbsent;
        await using var insert = new NpgsqlCommand(template.Text, transaction.Connection, transaction);
        BindWriteParameters(insert.Parameters, template, write);
        var created = await insert.ExecuteScalarAsync(context.CancellationToken).ConfigureAwait(false) is uint;

        // A conflicting insert may have just committed. A new READ COMMITTED statement sees its
        // row. Check the exact key rather than trusting database collation or a trigger's result.
        var existing = await LockLocalRow(transaction, partition, id, context.CancellationToken).ConfigureAwait(false);
        if (existing is null || existing.PartitionKey != partition || existing.Entity.EntityId.Value != id)
            throw new InvalidOperationException("The stored entity does not match the requested partition and identity.");
        return created;
    }
}

/// <summary>PostgreSQL partition initialization for the .NET generic host.</summary>
public static class PostgresPartitionServiceExtensions
{
    /// <summary>Ensure all initialForPartition rows before workers and HTTP start. Register one store first.</summary>
    public static IServiceCollection AddPostgresPartition(this IServiceCollection services, string key) =>
        services.AddPostgresPartition(key, static _ => { });

    /// <summary>Report whether this registered partition completed its startup transaction.
    /// Gate dependent operations when opting into retries. This does not probe ongoing connectivity.</summary>
    public static bool IsPostgresPartitionReady(this IServiceProvider services, string key) =>
        services.GetRequiredKeyedService<Startup>(key).IsStartupReady;

    /// <summary>When explicitly enabled, retry transient database failures after host startup.
    /// Guard dependent work with IsPostgresPartitionReady until initialization commits.</summary>
    public static IServiceCollection AddPostgresPartition(this IServiceCollection services, string key,
        bool retryTransientStartup) =>
        services.AddPostgresPartition(key, static _ => { }, retryTransientStartup);

    /// <summary>Initialize mapping defaults and additional rows before hosted workers and the HTTP server start.</summary>
    /// <param name="services">Services containing one unkeyed singleton PostgreSQL persistence registration.</param>
    /// <param name="key">Trusted host partition key.</param>
    /// <param name="configure">Initial rows for this partition. Use one declaration per key.</param>
    /// <returns>The service collection.</returns>
    /// <exception cref="ArgumentException">The partition key is blank or already registered.</exception>
    public static IServiceCollection AddPostgresPartition(this IServiceCollection services, string key,
        Action<PostgresPartitionInitialization> configure) =>
        services.AddPostgresPartition(key, configure, retryTransientStartup: false);

    /// <summary>Apply additional initial rows with the same startup policy as the mapped defaults.</summary>
    public static IServiceCollection AddPostgresPartition(this IServiceCollection services, string key,
        Action<PostgresPartitionInitialization> configure, bool retryTransientStartup)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(d => d.ServiceType == typeof(Startup) && Equals(d.ServiceKey, key)))
            throw new ArgumentException("The partition already has an initialization declaration.", nameof(key));
        services.AddKeyedSingleton<Startup>(key, (provider, _) =>
        {
            var stores = provider.GetServices<PostgresPersistenceRegistration>().ToArray();
            if (stores.Length != 1)
                throw new InvalidOperationException("AddPostgresPartition requires exactly one PostgreSQL persistence registration.");
            return new Startup(stores[0], key, configure, retryTransientStartup,
                provider.GetService<ILogger<Startup>>() ?? NullLogger<Startup>.Instance);
        });
        // A registration ordinal identifies each check without disclosing trusted partition keys.
        var ordinal = services.Count(d => d.ServiceType == typeof(Startup));
        services.AddSingleton(sp => new HostPreparationCheck($"postgres.partition.{ordinal}", () =>
        {
            try { sp.GetRequiredKeyedService<Startup>(key).Validate(); }
            catch (Exception error) when (error is not IPreparationDiagnostic)
            {
                throw new InvalidDeclaration(error);
            }
        }));
        return services.AddSingleton<IHostedService>(sp => sp.GetRequiredKeyedService<Startup>(key));
    }

    sealed class InvalidDeclaration(Exception error)
        : PreparationException("storage", "postgres.partitionInvalid",
            "Check the single store, plain mappings and required initial rows for AddPostgresPartition.", error);

    sealed class Startup(PostgresPersistenceRegistration store, string key,
        Action<PostgresPartitionInitialization> configure, bool retry, ILogger logger)
        : BackgroundService, IHostedLifecycleService, IStartupReadiness
    {
        readonly PostgresStartupCheck check = new("partition initialization", logger);
        public bool IsStartupReady => check.IsReady;
        readonly Lazy<PostgresPartitionInitialization.Row[]> plan = new(() => store.PreparePartition(key, configure));
        internal void Validate() => _ = plan.Value;
        public Task StartingAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Validate(); // Configuration errors must never enter the database retry path.
            return check.StartAsync(Apply, retry, token);
        }
        Task Apply(CancellationToken token) => store.ApplyPartitionAsync(key, plan.Value, token);
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            check.CompleteAsync(Apply, stoppingToken);
        public Task StartedAsync(CancellationToken token) => Task.CompletedTask;
        public Task StoppingAsync(CancellationToken token) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken token) => Task.CompletedTask;
    }
}
