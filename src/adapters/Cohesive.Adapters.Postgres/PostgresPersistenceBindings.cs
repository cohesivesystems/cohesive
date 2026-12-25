using System.Runtime.ExceptionServices;
using Npgsql;
using Cohesive.Adapters.Sql;
using Cohesive.Prelude;
using Cohesive.Storage;
using Cohesive.Model;
using Cohesive.Transitions.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Realization;

namespace Cohesive.Adapters.Postgres;

/// <summary>Offline PostgreSQL entity mappings used by native query preparation and runtime registration.</summary>
/// <remarks>Configure once at host composition. Define is the sole authoring entry point and freezes mappings before returning. Runtime registrations
/// share immutable mappings. Completion freezes authoring and rejects late contributions. Preparation performs no IO and retains no credentials or data source.</remarks>
public sealed partial class PostgresPersistenceBindings : Cohesive.Storage.IStorageHistoryBinding
{
    /// <inheritdoc />
    public Cohesive.Storage.StorageHistoryDeclaration? HistoryDeclaration => HistoryConfiguration is { } history
        ? new(Database.Value, history.Authority, history.Reconstitution) : null;
    /// <summary>Canonical shapes placed by the declared entity mappings.</summary>
    public System.Collections.Immutable.ImmutableArray<QualifiedShapeId> Shapes => [.. Tables.Keys];
    /// <summary>Entity contracts derived from the frozen native mappings.</summary>
    public System.Collections.Immutable.ImmutableArray<ValueContract> Observations => [.. Tables.Values.Select(item => ValueContract.FromShape(item.Entity.Shape))];
    readonly AuthoringState<PostgresPersistenceBindings> state;
    readonly WeakPreparationCache<RelationQueryCompilationRequest, PostgresRelationQueryCompiledArtifact> preparedQueries = new();
    ExceptionDispatchInfo? preparationFailure;
    internal readonly Dictionary<QualifiedShapeId, (EntityDefinition Entity, PostgresEntityRepositoryMapping Mapping)> Tables = [];
    /// <summary>Creates offline bindings for one explicitly identified database.</summary>
    /// <param name="database">Stable database identity shared with the eventual runtime binding.</param>
    /// <exception cref="ArgumentException">Database identity is empty.</exception>
    PostgresPersistenceBindings(PostgresRelationQueryDatabaseId database)
    {
        if (string.IsNullOrWhiteSpace(database.Value)) throw new ArgumentException("Database identity is required.", nameof(database));
        Database = database;
        state = new(() =>
        {
            preparationFailure?.Throw();
            if (schemaSelected) productSchema = new(Tables, configureSchema);
            return this;
        });
    }
    /// <summary>Optional native receipt policy, owned by these mappings rather than service binding.</summary>
    public PostgresTransitionReceiptOptions? ReceiptOptions { get; private set; }

    /// <summary>Schema admission policy applied during async runtime preparation.</summary>
    public PostgresSchemaInitialization ReceiptInitialization { get; private set; }

    /// <summary>Prepares configured receipts against a borrowed native data source.</summary>
    /// <param name="database">Native database shared with entity repositories.</param>
    /// <param name="cancellationToken">Cancellation of schema creation and validation.</param>
    /// <returns>Validated storage, or null when receipts are not configured.</returns>
    /// <remarks>Called once by host preparation, never during offline definition. CreateIfMissing creates only
    /// the receipt table in an existing schema; it does not migrate incompatible tables or retry failures.
    /// Concurrent identical bootstraps are serialized. Explicit asynchronous preparation repeats admission checks; synchronous Bind performs no I/O.</remarks>
    /// <exception cref="ArgumentNullException">Database is null.</exception>
    /// <exception cref="OperationCanceledException">Preparation is canceled.</exception>
    /// <exception cref="InvalidOperationException">Existing schema is incompatible.</exception>
    /// <exception cref="NpgsqlException">Native schema creation or metadata access fails.</exception>
    public async Task<PostgresTransitionReceiptStorage?> PrepareReceiptsAsync(NpgsqlDataSource database, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        _ = state.Value;
        return await PostgresSchemaPreparation.PrepareAsync(database, ReceiptOptions, ReceiptInitialization,
            static options => options.SchemaSql, static (options, source, policy, token) => options.AdmitAsync(source, policy, token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Declares atomic operation receipts for repositories bound from this database.</summary>
    /// <param name="options">Native schema/table and trusted partition policy.</param>
    /// <param name="initialization">Validate only by default; explicitly opt into receipt-table bootstrap.</param>
    /// <returns>This authoring builder.</returns>
    /// <exception cref="ArgumentNullException">Options are null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Initialization policy is unknown.</exception>
    /// <exception cref="InvalidOperationException">Already configured or frozen.</exception>
    public PostgresPersistenceBindings TransitionReceipts(PostgresTransitionReceiptOptions options, PostgresSchemaInitialization initialization = PostgresSchemaInitialization.ValidateOnly)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Enum.IsDefined(initialization)) throw new ArgumentOutOfRangeException(nameof(initialization));
        return state.Edit(() =>
        {
            if (ReceiptOptions is not null) throw new InvalidOperationException("Receipt policy is already declared.");
            ReceiptOptions = options;
            ReceiptInitialization = initialization;
            return this;
        });
    }

    /// <summary>Database identity covered by these mappings.</summary>
    public PostgresRelationQueryDatabaseId Database { get; }

    readonly List<Action<PostgresPartitionInitialization>> partitionDefaults = [];

    internal void ApplyDefaults(PostgresPartitionInitialization partition)
    {
        foreach (var declare in partitionDefaults)
            declare(partition);
    }

    /// <summary>Map an entity with a required initial row for each trusted host partition.</summary>
    /// <remarks>Call AddPostgresPartition(key) on the host after registering this store. The pure factory
    /// runs during preparation, never during schema migration or per request. Existing rows are retained.</remarks>
    public PostgresPersistenceBindings Entity<T>(DomainEntity<T> entity, PostgresEntityRepositoryMapping mapping,
        Func<string, T> initialForPartition) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(initialForPartition);
        return state.Edit(() =>
        {
            Entity(entity, mapping);
            partitionDefaults.Add(p => p.Ensure(entity, initialForPartition(p.Key)));
            return this;
        });
    }

    /// <summary>Configure an entity mapping and its initial row for AddPostgresPartition(key).</summary>
    public PostgresPersistenceBindings Entity<T>(DomainEntity<T> entity,
        Action<PostgresEntityRepositoryMappingBuilder<T>> configure, Func<string, T> initialForPartition) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(initialForPartition);
        return ConfigureEntity(entity, configure, initialForPartition);
    }

    /// <summary>Validates and attaches the exact canonical entity and native mapping.</summary>
    /// <remarks>For a required row per site, supply initialForPartition and call AddPostgresPartition(site).</remarks>
    /// <typeparam name="T">Canonical entity state.</typeparam>
    /// <param name="entity">Canonical entity authority.</param>
    /// <param name="mapping">Native table and field bindings.</param>
    /// <returns>This setup builder.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">Mapping is invalid or the entity is already attached.</exception>
    /// <exception cref="InvalidOperationException">The bindings have been frozen by Define.</exception>
    public PostgresPersistenceBindings Entity<T>(DomainEntity<T> entity, PostgresEntityRepositoryMapping mapping) where T : notnull =>
        RegisterEntity(entity, mapping, audit: null);

    /// <summary>Place an entity with its runtime conventions. Bind asynchronously before serving writes.</summary>
    /// <typeparam name="T">Entity state.</typeparam>
    /// <param name="runtime">Configured entity and required conventions.</param>
    /// <param name="mapping">Physical placement of the canonical fields.</param>
    /// <returns>This setup builder.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">Invalid or duplicate mapping.</exception>
    /// <exception cref="InvalidOperationException">The bindings are frozen.</exception>
    public PostgresPersistenceBindings Entity<T>(EntityRuntime<T> runtime, PostgresEntityRepositoryMapping mapping) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return RegisterEntity(runtime.Entity, mapping, runtime.AuditPolicy, runtime.RequiresRecovery, runtime.Events);
    }

    readonly Dictionary<QualifiedShapeId, EntityAuditPolicy> audits = [];
    readonly Dictionary<QualifiedShapeId, EntityEventPolicy> events = [];
    readonly HashSet<QualifiedShapeId> recoverable = [];

    PostgresPersistenceBindings RegisterEntity<T>(DomainEntity<T> entity, PostgresEntityRepositoryMapping mapping,
        EntityAuditPolicy? audit, bool recovery = false, EntityEventPolicy? eventPolicy = null) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(mapping);
        PostgresEntityRepository.ValidateMapping(entity.Definition, mapping);
        return state.Edit(() =>
        {
            if (readTables.ContainsKey(entity.Definition.StateShape.QualifiedId))
                throw new ArgumentException("A read table already maps this entity shape.", nameof(entity));
            Tables.Add(entity.Definition.StateShape.QualifiedId, (entity.Definition, mapping));
            if (audit is not null) audits.Add(entity.Definition.StateShape.QualifiedId, audit);
            if (eventPolicy is not null) events.Add(entity.Definition.StateShape.QualifiedId, eventPolicy);
            if (recovery) recoverable.Add(entity.Definition.StateShape.QualifiedId);
            return this;
        });
    }

    /// <summary>Authors and freezes offline mappings through the existing native mapping builder.</summary>
    /// <param name="database">Stable connection/database identity.</param>
    /// <param name="configure">Setup-only contribution; never retained or run per request.</param>
    /// <returns>Frozen mappings usable for offline evidence and runtime binding.</returns>
    /// <exception cref="ArgumentNullException">Configure is null.</exception>
    /// <exception cref="ArgumentException">A database or mapping is invalid or duplicated.</exception>
    public static PostgresPersistenceBindings Define(PostgresRelationQueryDatabaseId database,
        Action<PostgresPersistenceBindings> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var bindings = new PostgresPersistenceBindings(database);
        try { configure(bindings); }
        catch (Exception error) { bindings.preparationFailure = ExceptionDispatchInfo.Capture(error); }
        _ = bindings.state.Value;
        return bindings;
    }

    /// <summary>Contributes a native mapping directly, without a parallel mapping property catalog.</summary>
    /// <typeparam name="T">Canonical entity state.</typeparam>
    /// <param name="entity">Canonical entity authority.</param>
    /// <param name="configure">Native PostgreSQL mapping configuration.</param>
    /// <returns>This setup builder.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">A mapping is invalid or duplicated.</exception>
    /// <exception cref="InvalidOperationException">The bindings are frozen or required mapping fields are missing.</exception>
    public PostgresPersistenceBindings Entity<T>(DomainEntity<T> entity,
        Action<PostgresEntityRepositoryMappingBuilder<T>> configure) where T : notnull =>
        ConfigureEntity(entity, configure, null);

    PostgresPersistenceBindings ConfigureEntity<T>(DomainEntity<T> entity,
        Action<PostgresEntityRepositoryMappingBuilder<T>> configure, Func<string, T>? initialForPartition) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(configure);
        return state.Edit(() =>
        {
            var builder = PostgresEntityRepositoryMapping.For(entity);
            configure(builder);
            var mapping = builder.Build();
            return initialForPartition is null ? Entity(entity, mapping) : Entity(entity, mapping, initialForPartition);
        });
    }

    /// <summary>Returns a declared mapping for inspection or explicit native composition.</summary>
    /// <typeparam name="T">Canonical state type.</typeparam>
    /// <param name="entity">Exact entity authority used during registration.</param>
    /// <returns>The immutable native mapping.</returns>
    /// <exception cref="ArgumentNullException">Entity is null.</exception>
    /// <exception cref="ArgumentException">The entity is missing or belongs to another declaration instance.</exception>
    public PostgresEntityRepositoryMapping Mapping<T>(DomainEntity<T> entity) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!Tables.TryGetValue(entity.Definition.StateShape.QualifiedId, out var entry)
            || !ReferenceEquals(entry.Entity, entity.Definition))
            throw new ArgumentException("The exact entity is not registered in these database bindings.", nameof(entity));
        return entry.Mapping;
    }

    /// <summary>Attaches a caller-owned data source using this declaration's database identity.</summary>
    /// <param name="dataSource">Single-host native data source; ownership remains with the caller.</param>
    /// <param name="authority">Stable non-secret identity attesting the data source implements the declared database.</param>
    /// <returns>A runtime registration sharing these frozen mappings.</returns>
    /// <remarks>Performs no IO and does not infer or verify the server's database name. The caller attests
    /// the association; the existing explicit runtime-binding overload supports additional replication configuration.</remarks>
    /// <exception cref="ArgumentNullException">Data source or authority is null.</exception>
    /// <exception cref="ArgumentException">The data source is multi-host or the authority is invalid.</exception>
    /// <remarks>After schema setup, use AddPostgresPartition at host startup or InitializePartitionAsync
    /// on the registration to ensure required rows for each new partition without resetting existing data.</remarks>
    /// <exception cref="InvalidOperationException">A runtime convention requires asynchronous binding.</exception>
    public PostgresPersistenceRegistration Bind(NpgsqlDataSource dataSource, string authority) =>
        Bind(new PostgresNpgsqlRuntimeBinding(Database, dataSource, authority));

    /// <summary>Attaches a caller-owned data source to these frozen mappings.</summary>
    /// <param name="runtime">Exact runtime binding for the declared database.</param>
    /// <returns>Runtime registration sharing immutable mappings; data-source ownership remains with the caller.</returns>
    /// <exception cref="ArgumentNullException">Runtime is null.</exception>
    /// <exception cref="ArgumentException">Database identities differ.</exception>
    /// <exception cref="InvalidOperationException">A runtime convention requires asynchronous binding.</exception>
    public PostgresPersistenceRegistration Bind(PostgresNpgsqlRuntimeBinding runtime)
    {
        var registration = Attach(runtime);
        if (audits.Count != 0 || recoverable.Count != 0 || events.Count != 0 || publications.Count != 0)
            throw new InvalidOperationException("Entity conventions require BindAsync or PrepareAsync before admitting writes.");
        return registration;
    }

    PostgresPersistenceRegistration Attach(PostgresNpgsqlRuntimeBinding runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (runtime.Database != Database) throw new ArgumentException("Offline and runtime database identities must match.", nameof(runtime));
        _ = state.Value;
        return new(runtime, this);
    }

    /// <summary>Compiles one native query through the existing semantic, placement and PostgreSQL validators.</summary>
    /// <param name="request">Canonical query and exact semantic snapshots.</param>
    /// <returns>Fingerprint-validated native artifact, without opening a database connection.</returns>
    /// <exception cref="ArgumentNullException">Request is null.</exception>
    /// <exception cref="RelationQueryPreparationException">Semantic compilation fails.</exception>
    /// <exception cref="PostgresQueryPreparationException">Native compilation fails.</exception>
    /// <exception cref="InvalidOperationException">A required entity mapping is absent.</exception>
    /// <exception cref="RelationQueryArtifactAuthoringException">Placement or binding is invalid.</exception>
    public PostgresRelationQueryCompiledArtifact Prepare(RelationQueryCompilationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _ = state.Value;
        return preparedQueries.Get(request, PrepareCore);
    }

    PostgresRelationQueryCompiledArtifact PrepareCore(RelationQueryCompilationRequest request) =>
        CompileQuery(request, new PostgresRelationQueryCompiler(productSchema));

    internal PostgresRelationQueryCompiledArtifact PreparePartitionRows(RelationQueryCompilationRequest request,
        PostgresRelationQueryPartitionScope scope)
    {
        // Constrain each physical scan before joining, preserving unmatched left-join rows.
        return CompileQuery(request, new PostgresRelationQueryCompiler(productSchema, (table, alias) =>
        {
            var mapping = Mapping(table.Shape);
            if (mapping.PartitionField != scope.SourceSelector)
                throw new ArgumentException("Partition selector differs from the registered mapping.", nameof(scope));
            var column = mapping.FieldByName[mapping.PartitionField].Column.Value;
            return SqlExpression.Binary(SqlBinaryOperator.Equal, SqlExpression.Column(alias, column),
                SqlExpression.Constant(scope.CanonicalValue));
        }));
    }

    PostgresRelationQueryCompiledArtifact CompileQuery(RelationQueryCompilationRequest request, PostgresRelationQueryCompiler compiler)
    {
        var compilation = RelationQueryStaticCompiler.Compile(request);
        if (!compilation.IsSuccessful) throw new RelationQueryPreparationException("query preparation", compilation);
        var plan = compilation.Plan!;
        var builder = RelationQueryPlacement.For(plan);
        var source = builder.Source("postgres/query", PostgresRelationQuerySourceTargetProfile.Default, new(Database.Value));
        foreach (var input in plan.InputContract.Sources)
        {
            var placed = builder.Place(input, source);
            if (readTables.TryGetValue(input.Shape, out var read))
            {
                if (read.Key.Length == 1)
                    placed.Identity(read.Key[0], read.Columns[read.Key[0]].Name);
                else
                    placed.Identity("tuple/v1:" + System.Text.Json.JsonSerializer.Serialize(read.Key.Select(path => read.Columns[path].Name)));
                placed.FieldsBySemanticPath();
            }
            else
                Place(placed, input.Shape);
        }
        foreach (var input in plan.InputContract.Traversals)
            Place(builder.Place(input, source), input.ResultShape);
        var placement = builder.Build().RequireValue();
        var binding = PostgresRelationQueryBinding.For(placement).Database(Database);
        foreach (var input in placement.Inputs)
        {
            if (readTables.TryGetValue(input.Shape, out var read))
                read.Bind(binding, input);
            else
                binding.Table(input, Mapping(input.Shape));
        }
        var storage = binding.Build().RequireValue();
        var feasibility = RelationQueryRealizationCompiler.Compile(plan, PostgresRelationQueryTargetProfile.Default,
            PostgresRelationQueryTargetProfile.Policy, RelationQueryResultObservability.NotRequested);
        var native = compiler.Compile(new RelationQueryBoundRealizationRequest(plan, feasibility, placement.Placement), storage);
        if (!native.IsSuccessful) throw new PostgresQueryPreparationException(compilation, native);
        var artifact = native.Artifacts.Single();
        return artifact;
    }

    internal PostgresEntityRepositoryMapping Mapping(QualifiedShapeId shape, Func<Exception>? missing = null) =>
        Tables.TryGetValue(shape, out var mapping) ? mapping.Mapping
            : throw missing?.Invoke() ?? new InvalidOperationException($"No PostgreSQL entity mapping is registered for query shape '{shape}'.");

    internal void Place(RelationQueryPlacementInputBuilder input, QualifiedShapeId shape,
        string? partitionSelector = null, Func<Exception>? missing = null, Func<Exception>? partitionMismatch = null)
    {
        var mapping = Mapping(shape, missing);
        if (partitionSelector is not null && mapping.PartitionField != partitionSelector)
            throw partitionMismatch?.Invoke() ?? new ArgumentException("Partition selector differs from the registered mapping.", nameof(partitionSelector));
        input.Identity(FieldPath.FromField(mapping.IdentityField), mapping.IdentityField).FieldsBySemanticPath();
        if (partitionSelector is not null) input.Partition(mapping.PartitionField);
    }
}
