using Cohesive.Adapters.Sql;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Storage;
using Cohesive.Transitions.Model;
using Npgsql;
using NpgsqlTypes;

namespace Cohesive.Adapters.Postgres;

/// <summary>Maps one canonical entity field to one PostgreSQL column and exact scalar encoding.</summary>
public sealed record PostgresEntityRepositoryFieldBinding
{
    /// <summary>Creates one entity-field binding.</summary>
    /// <param name="fieldName">Canonical field name owned by the entity definition.</param>
    /// <param name="columnName">Physical PostgreSQL column name.</param>
    /// <param name="scalarType">Exact PostgreSQL scalar encoding.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="fieldName"/> is empty, or <paramref name="columnName"/> is not a valid PostgreSQL identifier.
    /// </exception>
    public PostgresEntityRepositoryFieldBinding(
        string fieldName,
        string columnName,
        PostgresRelationQueryScalarType scalarType)
    {
        FieldName = Guard.RequireNotNullOrWhiteSpace(fieldName);
        Column = PostgresSqlDialect.Identifier(columnName);
        if (!Enum.IsDefined(scalarType))
            throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, "Unsupported PostgreSQL scalar type.");
        ScalarType = scalarType;
    }

    /// <summary>Canonical field name owned by the entity definition.</summary>
    public string FieldName { get; }

    /// <summary>Physical PostgreSQL column identifier.</summary>
    public SqlIdentifier Column { get; }

    /// <summary>Exact PostgreSQL scalar encoding.</summary>
    public PostgresRelationQueryScalarType ScalarType { get; }
}

/// <summary>
/// Explicit physical realization of one canonical entity definition in one PostgreSQL table.
/// </summary>
/// <remarks>
/// This mapping owns physical names and encodings only. The supplied <see cref="EntityDefinition"/> remains the
/// semantic authority for the field set and value contracts. Schema creation and migration remain explicit
/// lifecycle operations outside the repository.
/// </remarks>
public sealed record PostgresEntityRepositoryMapping
{
    /// <summary>Authors a physical mapping using POCO selectors and an authoritative canonical definition.</summary>
    /// <typeparam name="T">POCO whose serialized property names address canonical fields.</typeparam>
    /// <param name="definition">Canonical field authority; owned and reused by the caller.</param>
    /// <returns>A new invocation-local mapping builder.</returns>
    /// <exception cref="ArgumentNullException">Definition is null.</exception>
    public static PostgresEntityRepositoryMappingBuilder<T> For<T>(EntityDefinition definition) where T : notnull => new(definition);

    /// <summary>Starts physical mapping from a typed canonical domain entity.</summary>
    /// <typeparam name="T">Canonical POCO state type.</typeparam>
    /// <param name="entity">Typed handle retaining the authoritative entity definition.</param>
    /// <returns>A new invocation-local mapping builder using that exact definition.</returns>
    /// <exception cref="ArgumentNullException">The entity handle is null.</exception>
    public static PostgresEntityRepositoryMappingBuilder<T> For<T>(Cohesive.Transitions.Authoring.DomainEntity<T> entity) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        return new(entity.Definition);
    }


    /// <summary>Creates a normalized PostgreSQL entity mapping.</summary>
    /// <param name="table">Physical table containing the entity rows.</param>
    /// <param name="fields">Complete one-to-one bindings for every canonical entity field.</param>
    /// <param name="identityField">Canonical text field whose value must equal the observation identity.</param>
    /// <param name="partitionField">Canonical text field used for physical partition scoping.</param>
    /// <param name="versionColumn">Column storing the semantic observation version.</param>
    /// <param name="maximumBatchItems">Maximum writes accepted by one repository batch.</param>
    /// <exception cref="ArgumentNullException"><paramref name="table"/> or <paramref name="fields"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// A field or column is duplicated, an identity is empty, the version column overlaps a field column, or a
    /// physical identifier is invalid.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maximumBatchItems"/> is not positive.</exception>
    public PostgresEntityRepositoryMapping(
        SqlQualifiedTable table,
        IReadOnlyList<PostgresEntityRepositoryFieldBinding> fields,
        string identityField,
        string partitionField,
        string versionColumn = "observation_version",
        int maximumBatchItems = 1_000)
    {
        Table = Guard.RequireNotNull(table);
        ArgumentNullException.ThrowIfNull(fields);
        IdentityField = Guard.RequireNotNullOrWhiteSpace(identityField);
        PartitionField = Guard.RequireNotNullOrWhiteSpace(partitionField);
        VersionColumn = PostgresSqlDialect.Identifier(versionColumn);
        if (maximumBatchItems <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBatchItems), maximumBatchItems, "Maximum batch items must be positive.");
        MaximumBatchItems = maximumBatchItems;

        Dictionary<string, PostgresEntityRepositoryFieldBinding> byField = new(fields.Count, StringComparer.Ordinal);
        HashSet<string> columns = new(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            ArgumentNullException.ThrowIfNull(field);
            if (!byField.TryAdd(field.FieldName, field))
                throw new ArgumentException($"Entity field '{field.FieldName}' has more than one PostgreSQL binding.", nameof(fields));
            if (!columns.Add(field.Column.Value))
                throw new ArgumentException($"PostgreSQL column '{field.Column.Value}' is bound more than once.", nameof(fields));
        }
        if (columns.Contains(VersionColumn.Value))
            throw new ArgumentException($"Version column '{VersionColumn.Value}' overlaps an entity field column.", nameof(versionColumn));

        Fields = [.. fields];
        FieldByName = byField.ToImmutableDictionary(StringComparer.Ordinal);
    }

    /// <summary>Physical entity table.</summary>
    public SqlQualifiedTable Table { get; }

    /// <summary>Ordered complete field bindings.</summary>
    public ImmutableArray<PostgresEntityRepositoryFieldBinding> Fields { get; }

    /// <summary>Canonical observation-identity field.</summary>
    public string IdentityField { get; }

    /// <summary>Canonical physical-partition field.</summary>
    public string PartitionField { get; }

    /// <summary>Column storing the semantic observation version.</summary>
    public SqlIdentifier VersionColumn { get; }

    /// <summary>Maximum number of writes accepted in one batch.</summary>
    public int MaximumBatchItems { get; }

    // The live catalog check and both INSERT forms must infer the same conflict target.
    internal string[] ConflictColumns
    {
        get
        {
            var identity = FieldByName[IdentityField].Column.Value;
            var partition = FieldByName[PartitionField].Column.Value;
            return partition == identity ? [identity] : [partition, identity];
        }
    }

    internal ImmutableDictionary<string, PostgresEntityRepositoryFieldBinding> FieldByName { get; }
}

/// <summary>
/// PostgreSQL observation repository backed by a normalized relational table.
/// </summary>
/// <remarks>
/// The repository validates writes through the canonical entity definition. State authority uses PostgreSQL
/// <c>xmin</c>; event authority uses an ordered stream position. Both store semantic observation version separately. Batches execute in
/// one database transaction and therefore support same-partition and cross-partition all-or-nothing semantics.
/// The caller owns the bound <see cref="NpgsqlDataSource"/> and must keep it alive for the repository lifetime.
/// </remarks>
public sealed partial class PostgresEntityRepository : IEntityTransitionOperationRepository
{
    readonly PostgresNpgsqlRuntimeBinding runtime;
    readonly PostgresEntityRepositoryMapping mapping;
    readonly PostgresEntityRepositorySql sql;
    readonly PostgresEntityCommand readById;
    readonly PostgresEntityCommand readByPartition;
    readonly PostgresEntityCommand lockByPartition;
    readonly PostgresEntityCommand upsert;
    readonly PostgresEntityCommand create;
    readonly PostgresEntityCommand replace;
    readonly ObservationLayout layout;
    readonly int identityOrdinal;
    readonly int partitionOrdinal;

    /// <summary>Creates a repository for one canonical entity definition and physical table mapping.</summary>
    /// <param name="entityDefinition">Canonical entity definition used to validate every read and write.</param>
    /// <param name="runtime">Exact attested Npgsql runtime that owns database access.</param>
    /// <param name="mapping">Explicit table, column, identity, partition, version, and batch mapping.</param>
    /// <param name="transitionReceipts">Optional explicit receipt table and trusted partition; schema migration remains caller-owned.</param>
    /// <param name="stateHistory">Optional validated state authority and history attachment on the same data source.</param>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// The mapping does not bind every semantic field exactly once, contains an extra field, uses an incompatible
    /// scalar encoding, or does not use text identity and partition fields.
    /// </exception>
    public PostgresEntityRepository(
        EntityDefinition entityDefinition,
        PostgresNpgsqlRuntimeBinding runtime,
        PostgresEntityRepositoryMapping mapping,
        PostgresTransitionReceiptStorage? transitionReceipts = null,
        PostgresEntityHistoryStorage? stateHistory = null)
    {
        EntityDefinition = Guard.RequireNotNull(entityDefinition);
        this.runtime = Guard.RequireNotNull(runtime);
        this.mapping = Guard.RequireNotNull(mapping);
        if (transitionReceipts is not null && !ReferenceEquals(transitionReceipts.DataSource, runtime.DataSource))
            throw new ArgumentException("Receipt storage was validated against a different native data source.", nameof(transitionReceipts));
        if (stateHistory is not null && !ReferenceEquals(stateHistory.DataSource, runtime.DataSource))
            throw new ArgumentException("State history belongs to a different native data source.", nameof(stateHistory));
        history = stateHistory;
        receipts = transitionReceipts?.Options;
        receiptFenceNames = transitionReceipts?.FenceNames;
        layout = ObservationLayout.Create(entityDefinition.StateShape, mapping.Fields.Select(static field => field.FieldName));
        identityOrdinal = layout.GetOrdinal(mapping.IdentityField);
        partitionOrdinal = layout.GetOrdinal(mapping.PartitionField);
        ValidateMapping(entityDefinition, mapping);
        sql = PostgresEntityRepositorySql.Create(mapping);
        readById = new(sql.ReadByIdentity, runtime.DataSource);
        readByPartition = new(sql.ReadByIdentityAndPartition, runtime.DataSource);
        lockByPartition = new(sql.LockByIdentityAndPartition);
        upsert = new(sql.Upsert);
        create = new(sql.CreateIfAbsent);
        replace = new(sql.Replace);
        BatchCapabilities = new(
            SupportsNativeBatching: true,
            SupportsSamePartitionAtomicity: true,
            SupportsAllOrNothingAtomicity: true,
            MaxItemsPerBatch: mapping.MaximumBatchItems);
    }

    /// <inheritdoc />
    public EntityDefinition EntityDefinition { get; }

    /// <inheritdoc />
    public string IdentityField => mapping.IdentityField;

    /// <inheritdoc />
    public string EntityType => EntityDefinition.Shape.Id.Value;

    /// <inheritdoc />
    public EntityBatchCapabilities BatchCapabilities { get; }

    /// <inheritdoc />
    public async Task<EntitySnapshot?> TryGet(
        OperationContext context,
        string id,
        EntityReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        context.ThrowIfCancellationRequested();

        if (history?.Authority == EntityStateAuthority.Events)
            return await ReadHistory(context, id, options).ConfigureAwait(false);
        var plan = options?.PartitionKey is null ? readById : readByPartition;
        var command = plan.Take();
        EntitySnapshot? snapshot;
        try
        {
            BindReadParameters(command, plan.Template, id, options?.PartitionKey);
            await using var reader = await command.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
            snapshot = await reader.ReadAsync(context.CancellationToken).ConfigureAwait(false)
                ? ReadSnapshot(reader, options?.Fields) : null;
            if (snapshot is not null)
            {
                if (await reader.ReadAsync(context.CancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException(
                        $"Observation '{EntityType}:{id}' exists in multiple partitions and cannot be loaded by id alone.");
                ValidateReadPreconditions(id, snapshot, options);
            }
        }
        catch
        {
            command.Dispose();
            throw;
        }
        plan.Return(command);
        return snapshot;
    }

    /// <inheritdoc />
    public EntityCreationCapabilities CreationCapabilities => EntityCreationCapabilities.AtomicAbsence;
    /// <inheritdoc />
    public async Task<EntitySnapshot> Create(OperationContext context, EntityObservationSnapshot entity, EntityCreationPolicy policy)
    {
        CreationCapabilities.Require(policy);
        if (policy == EntityCreationPolicy.ReplaceExisting) return await Upsert(context, new(entity)).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(context);
        var write = new EntityWriteRequest(entity);
        ValidateWrite(write);
        await using var connection = await runtime.DataSource.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        return await UpsertCore(context, connection, transaction: null, write, createOnly: true).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<EntitySnapshot> Upsert(OperationContext context, EntityWriteRequest write)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(write);
        context.ThrowIfCancellationRequested();
        ValidateWrite(write);

        await using var connection = await runtime.DataSource.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        return await UpsertCore(context, connection, transaction: null, write).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<EntityBatchWriteResult> UpsertBatch(
        OperationContext context,
        EntityBatchWriteRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(request);
        context.ThrowIfCancellationRequested();
        var writes = request.Writes ?? throw new ArgumentException("Batch write request must include writes.", nameof(request));
        if (!Enum.IsDefined(request.Atomicity))
            throw new ArgumentOutOfRangeException(nameof(request), request.Atomicity, "Unsupported entity batch atomicity.");
        if (!BatchCapabilities.SupportsAtomicity(request.Atomicity))
            throw new NotSupportedException($"Repository '{EntityType}' does not support requested batch atomicity '{request.Atomicity}'.");
        if (writes.Count > mapping.MaximumBatchItems)
        {
            throw new NotSupportedException(
                $"Repository '{EntityType}' accepts at most {mapping.MaximumBatchItems.ToString(CultureInfo.InvariantCulture)} writes per batch.");
        }
        if (writes.Count == 0)
            return new([], request.Atomicity);

        string? requiredPartition = null;
        for (var index = 0; index < writes.Count; index++)
        {
            var write = writes[index];
            ValidateWrite(write);
            if (request.Atomicity != EntityBatchAtomicity.SamePartition)
                continue;
            var partition = GetPartitionKey(write.Entity);
            requiredPartition ??= partition;
            if (!string.Equals(requiredPartition, partition, StringComparison.Ordinal))
            {
                throw new NotSupportedException(
                    $"Repository '{EntityType}' cannot satisfy same-partition atomicity for writes spanning multiple partitions.");
            }
        }

        await using var connection = await runtime.DataSource.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        EntitySnapshot[] snapshots = new EntitySnapshot[writes.Count];
        if (request.Atomicity == EntityBatchAtomicity.None)
        {
            // Separate commits retain a successful prefix and give successive writes distinct xmin fences.
            for (var index = 0; index < writes.Count; index++)
                snapshots[index] = await UpsertCore(context, connection, transaction: null, writes[index]).ConfigureAwait(false);
            return new(snapshots, request.Atomicity);
        }
        await using var transaction = await connection.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        try
        {
            for (var index = 0; index < writes.Count; index++)
            {
                snapshots[index] = await UpsertCore(context, connection, transaction, writes[index])
                    .ConfigureAwait(false);
            }
            await transaction.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Preserve the write or commit failure; disposal still releases the failed transaction.
            }
            throw;
        }

        return new(snapshots, request.Atomicity);
    }

    ValueTask<EntitySnapshot> UpsertCore(OperationContext context, NpgsqlConnection connection,
        NpgsqlTransaction? transaction, EntityWriteRequest write, bool createOnly = false)
    {
        if (context.GetAuditAttribution() is { } action)
            return new(UpsertAttributed(context, connection, transaction, write, createOnly, action));
        if (history is null) return UpsertMapped(context, connection, transaction, write, createOnly);
        return new(transaction is null
            ? UpsertInHistoryTransaction(context, connection, write, createOnly)
            : UpsertWithHistory(context, connection, transaction, write, createOnly));
    }

    async Task<EntitySnapshot> UpsertAttributed(OperationContext context, NpgsqlConnection connection,
        NpgsqlTransaction? transaction, EntityWriteRequest write, bool createOnly, AuditAttribution action)
    {
        var ct = context.CancellationToken;
        await using var owned = transaction is null
            ? await connection.BeginTransactionAsync(ct).ConfigureAwait(false) : null;
        var tx = transaction ?? owned!;
        // The setting lives only for this transaction, including the trigger on the actual write.
        // An outer transaction may perform more writes, so restore its prior setting after this one.
        await using var setting = new NpgsqlCommand("""
            WITH prior AS MATERIALIZED (SELECT current_setting('cohesive.audit_action', true) AS value)
            SELECT value, set_config('cohesive.audit_action', $1, true) FROM prior
            """, connection, tx);
        var parameter = setting.Parameters.AddWithValue(System.Text.Json.JsonSerializer.Serialize(action));
        var previous = await setting.ExecuteScalarAsync(ct).ConfigureAwait(false);
        var restore = owned is null;
        try
        {
            var result = history is null
                ? await UpsertMapped(context, connection, tx, write, createOnly).ConfigureAwait(false)
                : await UpsertWithHistory(context, connection, tx, write, createOnly).ConfigureAwait(false);
            if (owned is not null) await owned.CommitAsync(ct).ConfigureAwait(false);
            return result;
        }
        catch (NpgsqlException)
        {
            // An aborted transaction rejects commands until rollback, which also resets SET LOCAL.
            restore = false;
            throw;
        }
        finally
        {
            if (restore)
            {
                parameter.Value = previous as string ?? string.Empty;
                await setting.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    async Task<EntitySnapshot> UpsertInHistoryTransaction(OperationContext context, NpgsqlConnection connection,
        EntityWriteRequest write, bool createOnly)
    {
        await using var owned = await connection.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        var result = await UpsertWithHistory(context, connection, owned, write, createOnly).ConfigureAwait(false);
        await owned.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        return result;
    }

    // Only the inner operation is single-consumer. Await it once inside the repository
    // so the public Task remains safe to retain and await again after the box is reused.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    async ValueTask<EntitySnapshot> UpsertMapped(
        OperationContext context,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        EntityWriteRequest write, bool createOnly = false)
    {
        var plan = createOnly ? create : write.ExpectedConcurrencyToken is null ? upsert : replace;
        var command = plan.Take();
        EntitySnapshot snapshot;
        try
        {
            command.Connection = connection;
            command.Transaction = transaction;
            BindWriteParameters(command.Parameters, plan.Template, write);
            var token = await command.ExecuteScalarAsync(context.CancellationToken).ConfigureAwait(false);
            if (token is not uint transactionId)
            {
                throw new ObservationConcurrencyConflictException(
                    $"Observation '{EntityType}:{write.Entity.EntityId.Value}' failed optimistic concurrency validation.");
            }

            snapshot = new(
                write.Entity,
                GetPartitionKey(write.Entity),
                new(transactionId.ToString(CultureInfo.InvariantCulture)));
        }
        catch
        {
            command.Dispose();
            throw;
        }
        plan.Return(command);
        return snapshot;
    }

    static void BindReadParameters(NpgsqlCommand command, SqlCommandTemplate template, string identity, string? partition) =>
        BindReadParameters(command.Parameters, template, identity, partition);

    static void BindReadParameters(
        NpgsqlParameterCollection parameters,
        SqlCommandTemplate template,
        string identity,
        string? partition)
    {
        var index = 0;
        foreach (var slot in template.Parameters)
        {
            var value = slot.Binding switch
            {
                PostgresEntityRepositorySql.IdentityBinding => identity,
                PostgresEntityRepositorySql.PartitionBinding when partition is not null => partition,
                _ => throw new InvalidOperationException(
                    $"PostgreSQL entity read template contains unsupported binding '{slot.Binding}'.")
            };
            Bind<string?>(parameters, index++, NpgsqlDbType.Text, SqlUtf8.RequireText(value, slot.Binding));
        }
    }

    void BindWriteParameters(
        NpgsqlParameterCollection parameters,
        SqlCommandTemplate template,
        EntityWriteRequest write)
    {
        var index = 0;
        foreach (var slot in template.Parameters)
        {
            var name = slot.Binding
                ?? throw new InvalidOperationException("PostgreSQL entity write templates cannot contain constant parameters.");
            if (sql.FieldIndexByBinding.TryGetValue(name, out var fieldIndex))
            {
                var field = mapping.Fields[fieldIndex];
                var observed = write.Entity.Observation.GetField(field.FieldName);
                BindField(parameters, index, observed, field);
            }
            else if (name == PostgresEntityRepositorySql.ObservationVersionBinding)
                Bind<long?>(parameters, index, NpgsqlDbType.Bigint, write.Entity.Version);
            else if (name == PostgresEntityRepositorySql.ExpectedConcurrencyBinding
                && write.ExpectedConcurrencyToken is { } expected)
                Bind<uint?>(parameters, index, NpgsqlDbType.Xid, ParseXid(name, expected.Value));
            else
                throw new InvalidOperationException($"PostgreSQL entity write template contains unsupported binding '{name}'.");
            index++;
        }
    }

    // The template fixes the CLR type even on a first write of SQL NULL. Nullable
    // slots also let the command release all inputs before it is published for reuse.
    static void Bind<T>(NpgsqlParameterCollection parameters, int index, NpgsqlDbType type, T value)
    {
        if (index == parameters.Count)
            parameters.Add(new NpgsqlParameter<T> { NpgsqlDbType = type, TypedValue = value });
        else
            ((NpgsqlParameter<T>)parameters[index]).TypedValue = value;
    }

    // Canonical storage is retained only as a differential benchmark/reference realization.
    internal EntitySnapshot ReadSnapshot(NpgsqlDataReader reader, IReadOnlySet<string>? selectedFields,
        bool ordinalStorage = true)
    {
        var fields = ordinalStorage ? ImmutableArray.CreateBuilder<ObservationValue>(mapping.Fields.Length) : null;
        var canonical = ordinalStorage ? null : new Dictionary<string, ObservationValue>(mapping.Fields.Length, StringComparer.Ordinal);
        for (var index = 0; index < mapping.Fields.Length; index++)
        {
            var value = reader.IsDBNull(index) ? ObservationValue.Null
                : ReadPostgresValue(reader, index, mapping.Fields[index].ScalarType);
            if (fields is not null) fields.Add(value);
            else canonical!.Add(mapping.Fields[index].FieldName, value);
        }

        var version = reader.GetInt64(mapping.Fields.Length);
        var token = reader.GetFieldValue<uint>(mapping.Fields.Length + 1)
            .ToString(CultureInfo.InvariantCulture);
        var identity = (fields is not null ? fields[identityOrdinal] : canonical![mapping.IdentityField]).GetRequiredString();
        var partition = (fields is not null ? fields[partitionOrdinal] : canonical![mapping.PartitionField]).GetRequiredString();
        var observation = fields is not null
            ? Observation.Create(EntityDefinition.StateShape, layout, fields.MoveToImmutable())
            : Observation.Create(EntityDefinition.StateShape, canonical!);
        EntityObservationSnapshot complete = new(new(identity), version, observation);
        return CreateValidatedReadSnapshot(
            complete: complete,
            partition: partition,
            concurrencyToken: new(token),
            selectedFields: selectedFields);
    }

    internal EntitySnapshot CreateValidatedReadSnapshot(
        EntityObservationSnapshot complete,
        string partition,
        EntityConcurrencyToken concurrencyToken,
        IReadOnlySet<string>? selectedFields)
    {
        ArgumentNullException.ThrowIfNull(complete);
        _ = EntityDefinition.CreateState(complete);

        if (selectedFields is null)
            return new(complete, partition, concurrencyToken);

        return new(complete, partition, concurrencyToken, selectedFields);
    }

    void ValidateWrite(EntityWriteRequest write)
    {
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(write.Entity);
        EntityDefinition.ValidateObservation(write.Entity.Observation);
        var identity = write.Entity.Observation.GetField(mapping.IdentityField).GetRequiredString();
        if (!string.Equals(identity, write.Entity.EntityId.Value, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Observation '{EntityType}:{write.Entity.EntityId.Value}' identity field '{mapping.IdentityField}' contains '{identity}'.");
        }
        _ = GetPartitionKey(write.Entity);
    }

    internal string GetPartitionKey(EntityObservationSnapshot observation)
    {
        var partition = observation.Observation.GetField(mapping.PartitionField).GetRequiredString();
        return Guard.RequireNotNullOrWhiteSpace(partition);
    }

    void ValidateReadPreconditions(string id, EntitySnapshot snapshot, EntityReadOptions? options)
    {
        if (options?.ExpectedVersion is { } version && snapshot.Entity.Version != version)
        {
            throw new ObservationConcurrencyConflictException(
                $"Observation '{EntityType}:{id}' expected version '{version}' but found '{snapshot.Entity.Version}'.");
        }
        if (options?.ExpectedConcurrencyToken is { } token && token != snapshot.ConcurrencyToken)
        {
            throw new ObservationConcurrencyConflictException(
                $"Observation '{EntityType}:{id}' expected concurrency token '{token.Value}' but found '{snapshot.ConcurrencyToken.Value}'.");
        }
    }

    internal static void ValidateMapping(EntityDefinition definition, PostgresEntityRepositoryMapping mapping)
    {
        HashSet<string> expected = definition.Fields
            .Select(static field => field.Name.Value)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var binding in mapping.Fields)
        {
            if (!expected.Remove(binding.FieldName))
                throw new ArgumentException($"PostgreSQL mapping contains unknown or repeated entity field '{binding.FieldName}'.", nameof(mapping));
            var field = definition.Fields.Single(candidate => candidate.MatchesName(binding.FieldName));
            if (field.Presence != FieldPresence.Required)
            {
                throw new ArgumentException(
                    $"Entity field '{binding.FieldName}' is optional, but the PostgreSQL entity repository does not declare a missing-value encoding.",
                    nameof(mapping));
            }
            if (field.Cardinality != FieldCardinality.Single
                || !PostgresRelationQueryScalarCatalog.TryFromSemanticType(field.Type, out var semanticScalar)
                || semanticScalar != binding.ScalarType)
            {
                throw new ArgumentException(
                    $"Entity field '{binding.FieldName}' cannot be preserved by PostgreSQL scalar '{binding.ScalarType}'.",
                    nameof(mapping));
            }
        }
        if (expected.Count > 0)
            throw new ArgumentException($"PostgreSQL mapping is missing entity field(s): {string.Join(", ", expected.Order(StringComparer.Ordinal))}.", nameof(mapping));

        RequireTextKey(mapping.IdentityField, "identity", definition, mapping);
        RequireTextKey(mapping.PartitionField, "partition", definition, mapping);

        static void RequireTextKey(
            string fieldName,
            string role,
            EntityDefinition definition,
            PostgresEntityRepositoryMapping mapping)
        {
            if (!mapping.FieldByName.TryGetValue(fieldName, out var binding))
                throw new Prelude.PreparationArgumentException("postgres.mapping.unboundKey",
                    $"PostgreSQL {role} field '{fieldName}' is not bound for table '{mapping.Table.TableName.Value}'. " +
                    $"Use a canonical entity field name from [{string.Join(", ", mapping.FieldByName.Keys.Order(StringComparer.Ordinal))}], " +
                    "including any serialized name override.", nameof(mapping));
            var field = definition.Fields.Single(candidate => candidate.MatchesName(fieldName));
            if (binding.ScalarType != PostgresRelationQueryScalarType.Text
                || field.Presence != FieldPresence.Required
                || field.Nullability != FieldNullability.NonNullable)
            {
                throw new ArgumentException($"PostgreSQL {role} field '{fieldName}' must be required non-null text.", nameof(mapping));
            }
        }
    }

    internal static void BindField(NpgsqlParameterCollection parameters, int index,
        ObservationValue value, PostgresEntityRepositoryFieldBinding binding)
    {
        var type = PostgresRelationQueryScalarCatalog.ToNpgsqlDbType(binding.ScalarType, array: false);
        var absent = value.Kind is ObservationValueKind.Null or ObservationValueKind.Undefined;
        void Set<T>(T input) => Bind(parameters, index, type, input);

        try
        {
            switch (binding.ScalarType)
            {
                case PostgresRelationQueryScalarType.Boolean:
                    Set<bool?>(absent ? null : value.GetBoolean());
                    break;
                case PostgresRelationQueryScalarType.Int32:
                    Set<int?>(absent ? null : value.GetInt32());
                    break;
                case PostgresRelationQueryScalarType.Int64:
                    Set<long?>(absent ? null : value.GetInt64());
                    break;
                case PostgresRelationQueryScalarType.Numeric:
                    Set<decimal?>(absent ? null : value.GetDecimal());
                    break;
                case PostgresRelationQueryScalarType.Text:
                    Set(absent ? null : SqlUtf8.RequireText(value.GetRequiredString(), binding.FieldName));
                    break;
                case PostgresRelationQueryScalarType.Uuid:
                    Set<Guid?>(absent ? null : Guid.ParseExact(value.GetRequiredString(), "D"));
                    break;
                case PostgresRelationQueryScalarType.Date:
                    Set<DateOnly?>(absent ? null : value.GetDateOnly());
                    break;
                case PostgresRelationQueryScalarType.Timestamp:
                    Set<DateTime?>(absent ? null : DateTime.SpecifyKind(
                        DateTime.ParseExact(value.GetRequiredString(), "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                        DateTimeKind.Unspecified));
                    break;
                case PostgresRelationQueryScalarType.TimestampWithTimeZone:
                    Set<DateTimeOffset?>(absent ? null : value.GetDateTimeOffset().ToUniversalTime());
                    break;
                case PostgresRelationQueryScalarType.Bytea:
                    if (!absent && value.Kind != ObservationValueKind.Bytes)
                        throw new InvalidOperationException("A PostgreSQL bytea field requires a bytes observation value.");
                    Set(absent ? null : value.Bytes.ToArray());
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(binding), binding.ScalarType, "Unsupported PostgreSQL scalar type.");
            }
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException or OverflowException)
        {
            throw new InvalidOperationException(
                $"Entity field '{binding.FieldName}' cannot be encoded as PostgreSQL scalar '{binding.ScalarType}'.",
                exception);
        }
    }

    static ObservationValue ReadPostgresValue(
        NpgsqlDataReader reader,
        int ordinal,
        PostgresRelationQueryScalarType scalarType)
    {
        object value = scalarType switch
        {
            PostgresRelationQueryScalarType.Boolean => reader.GetBoolean(ordinal),
            PostgresRelationQueryScalarType.Int32 => reader.GetInt32(ordinal),
            PostgresRelationQueryScalarType.Int64 => reader.GetInt64(ordinal),
            PostgresRelationQueryScalarType.Numeric => reader.GetDecimal(ordinal),
            PostgresRelationQueryScalarType.Text => reader.GetString(ordinal),
            PostgresRelationQueryScalarType.Uuid => reader.GetGuid(ordinal),
            PostgresRelationQueryScalarType.Date => reader.GetFieldValue<DateOnly>(ordinal),
            PostgresRelationQueryScalarType.Timestamp => reader.GetDateTime(ordinal),
            PostgresRelationQueryScalarType.TimestampWithTimeZone => reader.GetFieldValue<DateTime>(ordinal),
            PostgresRelationQueryScalarType.Bytea => reader.GetFieldValue<byte[]>(ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, "Unsupported PostgreSQL scalar type.")
        };
        return PostgresRelationQueryScalarCatalog.ToObservationValue(value, scalarType);
    }

    static uint ParseXid(string binding, string value)
    {
        if (!uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var transactionId))
        {
            throw new ObservationConcurrencyConflictException(
                $"PostgreSQL concurrency binding '{binding}' contains invalid transaction identifier '{value}'.");
        }
        return transactionId;
    }
}

internal sealed record PostgresEntityRepositorySql(
    SqlCommandTemplate ReadByIdentity,
    SqlCommandTemplate ReadByIdentityAndPartition,
    SqlCommandTemplate LockByIdentityAndPartition,
    SqlCommandTemplate Upsert,
    SqlCommandTemplate CreateIfAbsent,
    SqlCommandTemplate Replace,
    ImmutableDictionary<string, int> FieldIndexByBinding)
{
    const string SourceAlias = "entity";
    internal const string IdentityBinding = "identity";
    internal const string PartitionBinding = "partition";
    internal const string ObservationVersionBinding = "observation_version";
    internal const string ExpectedConcurrencyBinding = "expected_concurrency";
    const string ConcurrencyColumn = "xmin";
    const string ConcurrencyResultAlias = "concurrency_token";

    internal static PostgresEntityRepositorySql Create(PostgresEntityRepositoryMapping mapping)
    {
        var identity = mapping.FieldByName[mapping.IdentityField];
        var partition = mapping.FieldByName[mapping.PartitionField];
        var readByIdentity = CreateRead(mapping, identity, partition: null);
        var readByIdentityAndPartition = CreateRead(mapping, identity, partition);

        SqlUpdateBuilder replace = new(mapping.Table);
        for (var index = 0; index < mapping.Fields.Length; index++)
        {
            replace.Set(
                columnName: mapping.Fields[index].Column.Value,
                value: SqlExpression.RuntimeParameter(FieldBinding(index)));
        }
        replace.Set(
            columnName: mapping.VersionColumn.Value,
            value: SqlExpression.RuntimeParameter(ObservationVersionBinding));
        replace.Where(SqlExpression.Binary(
            @operator: SqlBinaryOperator.Equal,
            left: SqlExpression.UnqualifiedColumn(identity.Column.Value),
            right: SqlExpression.RuntimeParameter(FieldBinding(mapping.Fields.IndexOf(identity)))));
        if (partition != identity)
        {
            replace.Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.UnqualifiedColumn(partition.Column.Value),
                right: SqlExpression.RuntimeParameter(FieldBinding(mapping.Fields.IndexOf(partition)))));
        }
        replace.Where(SqlExpression.Binary(
            @operator: SqlBinaryOperator.Equal,
            left: SqlExpression.UnqualifiedColumn(ConcurrencyColumn),
            right: SqlExpression.RuntimeParameter(ExpectedConcurrencyBinding)));
        replace.Returning(
            expression: SqlExpression.UnqualifiedColumn(ConcurrencyColumn),
            alias: ConcurrencyResultAlias);

        return new(
            readByIdentity,
            readByIdentityAndPartition,
            CreateRead(mapping, identity, partition, lockRow: true),
            CreateInsert(mapping, createOnly: false),
            CreateInsert(mapping, createOnly: true),
            replace.BuildTemplate(PostgresSqlDialect.Instance),
            mapping.Fields
                .Select(static (_, index) => KeyValuePair.Create(FieldBinding(index), index))
                .ToImmutableDictionary(StringComparer.Ordinal));
    }

    internal static SqlCommandTemplate CreateLocalInsert(PostgresEntityRepositoryMapping mapping) =>
        Insert(mapping, createOnly: true, version: SqlExpression.Intrinsic(PostgresSqlDialect.InitialObservationVersion))
            .BuildTemplate(PostgresSqlDialect.Instance);

    static SqlCommandTemplate CreateInsert(PostgresEntityRepositoryMapping mapping, bool createOnly) =>
        Insert(mapping, createOnly, SqlExpression.RuntimeParameter(ObservationVersionBinding))
            .Returning(SqlExpression.UnqualifiedColumn(ConcurrencyColumn), ConcurrencyResultAlias)
            .BuildTemplate(PostgresSqlDialect.Instance);

    static SqlInsertBuilder Insert(PostgresEntityRepositoryMapping mapping, bool createOnly, SqlExpression version)
    {
        SqlInsertBuilder insert = new(mapping.Table);
        for (var index = 0; index < mapping.Fields.Length; index++)
        {
            insert.Value(
                columnName: mapping.Fields[index].Column.Value,
                value: SqlExpression.RuntimeParameter(FieldBinding(index)));
        }
        insert.Value(mapping.VersionColumn.Value, version);
        var conflictColumns = mapping.ConflictColumns;
        if (createOnly)
            insert.OnConflictDoNothing(conflictColumns);
        else insert.OnConflictDoUpdate(
            conflictColumns: conflictColumns,
            excludedUpdateColumns:
            [
                .. mapping.Fields.Select(static field => field.Column.Value),
                mapping.VersionColumn.Value
            ]);
        return insert;
    }

    static SqlCommandTemplate CreateRead(
        PostgresEntityRepositoryMapping mapping,
        PostgresEntityRepositoryFieldBinding identity,
        PostgresEntityRepositoryFieldBinding? partition, bool lockRow = false)
    {
        SqlAliasAllocator aliases = new(PostgresSqlDialect.StandardMaxUtf8ByteLength, StringComparer.Ordinal);
        SqlSelectBuilder selected = new(mapping.Table, SourceAlias);
        foreach (var field in mapping.Fields)
        {
            selected.Select(
                expression: SqlExpression.Column(SourceAlias, field.Column.Value),
                alias: aliases.Allocate(field.Column.Value, $"field:{field.FieldName}", "field"));
        }
        selected.Select(
            expression: SqlExpression.Column(SourceAlias, mapping.VersionColumn.Value),
            alias: aliases.Allocate(mapping.VersionColumn.Value, "observation-version", "version"));
        selected.Select(
            expression: SqlExpression.Column(SourceAlias, ConcurrencyColumn),
            alias: aliases.Allocate(ConcurrencyResultAlias, "concurrency-token", "concurrency"));
        selected.Where(SqlExpression.Binary(
            @operator: SqlBinaryOperator.Equal,
            left: SqlExpression.Column(SourceAlias, identity.Column.Value),
            right: SqlExpression.RuntimeParameter(IdentityBinding)));
        if (partition is not null)
        {
            selected.Where(SqlExpression.Binary(
                @operator: SqlBinaryOperator.Equal,
                left: SqlExpression.Column(SourceAlias, partition.Column.Value),
                right: SqlExpression.RuntimeParameter(PartitionBinding)));
        }
        if (lockRow) selected.ForUpdate();
        return selected.Limit(2).BuildTemplate(PostgresSqlDialect.Instance);
    }

    internal static string FieldBinding(int index) =>
        $"field_{index.ToString(CultureInfo.InvariantCulture)}";
}
