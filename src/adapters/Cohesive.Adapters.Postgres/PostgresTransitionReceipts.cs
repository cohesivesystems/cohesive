using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Storage;
using Cohesive.Storage.Processes;
using Cohesive.Transitions.IR;
using Cohesive.Transitions.Model;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Explicit native receipt storage and trusted partition for atomic transition operations.</summary>
public sealed class PostgresTransitionReceiptOptions
{
    /// <summary>Declares a receipt table; construction never creates schema or opens a connection.</summary>
    /// <param name="schema">Existing native schema.</param>
    /// <param name="table">Receipt table name, separate from entity tables.</param>
    /// <param name="partitionKey">Trusted physical partition, not request-derived authorization.</param>
    /// <param name="maximumReceiptBytes">Maximum canonical receipt size on write and read.</param>
    /// <exception cref="ArgumentException">An identifier or partition is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Byte bound is not positive.</exception>
    public PostgresTransitionReceiptOptions(string schema, string table, string partitionKey, int maximumReceiptBytes = 1_048_576)
    {
        _ = PostgresSqlDialect.Identifier(schema);
        _ = PostgresSqlDialect.Identifier(table);
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumReceiptBytes);
        var qualified = new SqlQualifiedTable(schema, table);
        Table = qualified.ToSql(PostgresSqlDialect.Instance);
        var insert = new SqlInsertBuilder(qualified);
        foreach (var column in Columns)
            insert.Value(column.Name, SqlExpression.RuntimeParameter(column.Name));
        InsertSql = insert.BuildTemplate(PostgresSqlDialect.Instance).Text;
        PartitionKey = partitionKey;
        MaximumReceiptBytes = maximumReceiptBytes;
        Capabilities = new(true, partitionKey);
        catalog = new([new(Table,
            [.. Columns.Select(column => new PostgresCatalogSchema.Column(column.Name, column.Type, column.Required))],
            [new(["entity_type", "partition_key", "operation_id"], PostgresCatalogSchema.PrimaryKey, NullsDistinct: true),
             new(["entity_type", "partition_key", "creation_subject"], PostgresCatalogSchema.UniqueConstraint, NullsDistinct: true)])]);
    }
    readonly PostgresCatalogSchema catalog;
    static readonly (string Name, string Type, bool Required)[] Columns =
    [
        ("entity_type", "text", true), ("partition_key", "text", true), ("operation_id", "text", true),
        ("subject_id", "text", true), ("creation_subject", "text", false), ("content", "bytea", true),
        ("content_hash", "text", true), ("format_version", "integer", true)
    ];
    internal string InsertSql { get; }
    internal EntityTransitionOperationCapabilities Capabilities { get; }
    internal string Table { get; }
    /// <summary>Trusted physical partition for receipt reads and transition writes.</summary>
    public string PartitionKey { get; }
    /// <summary>Canonical evidence byte bound; oversized evidence fails before commit.</summary>
    public int MaximumReceiptBytes { get; }
    /// <summary>Native DDL for explicit migration; execute once before admitting process traffic.</summary>
    public string SchemaSql => $"""
        CREATE TABLE IF NOT EXISTS {Table} (
          entity_type text NOT NULL, partition_key text NOT NULL, operation_id text NOT NULL,
          subject_id text NOT NULL, creation_subject text NULL, content bytea NOT NULL,
          content_hash text NOT NULL, format_version integer NOT NULL,
          PRIMARY KEY (entity_type, partition_key, operation_id),
          UNIQUE (entity_type, partition_key, creation_subject)
        );
        """;

    /// <summary>Checks receipt columns and both immediate uniqueness fences before admitting traffic.</summary>
    /// <param name="dataSource">Native database authority; no schema changes are made.</param>
    /// <param name="cancellationToken">Cancellation of metadata reads.</param>
    /// <returns>Validated receipt storage bound to this exact native data source; required by repository registration.</returns>
    /// <exception cref="PostgresSchemaValidationException">A table, column or uniqueness fence needs an explicit migration.</exception>
    /// <exception cref="NpgsqlException">The metadata query fails.</exception>
    public async Task<PostgresTransitionReceiptStorage> BindAsync(NpgsqlDataSource dataSource, CancellationToken cancellationToken = default)
    {
        var admission = await catalog.ValidateAsync(dataSource, PostgresSchemaInitialization.ValidateOnly, cancellationToken).ConfigureAwait(false);
        return new(this, dataSource, admission.FenceNames[Table]);
    }

    internal async Task<PostgresTransitionReceiptStorage?> AdmitAsync(NpgsqlDataSource dataSource,
        PostgresSchemaInitialization policy, CancellationToken cancellationToken)
    {
        var admission = await catalog.ValidateAsync(dataSource, policy, cancellationToken).ConfigureAwait(false);
        return admission.MissingCount == 0 ? new(this, dataSource, admission.FenceNames[Table]) : null;
    }

}

/// <summary>Schema-validated receipt authority tied to one caller-owned native data source.</summary>
/// <remarks>Obtain through PostgresTransitionReceiptOptions.BindAsync after explicit migrations.
/// Rebind after schema changes. Validation is setup evidence, not a lock against later external DDL.</remarks>
public sealed class PostgresTransitionReceiptStorage
{
    internal PostgresTransitionReceiptStorage(PostgresTransitionReceiptOptions options, NpgsqlDataSource dataSource, HashSet<string> fenceNames)
    {
        FenceNames = fenceNames;
        Options = options;
        DataSource = dataSource;
    }
    internal IReadOnlySet<string> FenceNames { get; }
    internal PostgresTransitionReceiptOptions Options { get; }
    internal NpgsqlDataSource DataSource { get; }
}

public sealed partial class PostgresEntityRepository
{
    readonly PostgresTransitionReceiptOptions? receipts;
    readonly IReadOnlySet<string>? receiptFenceNames;
    static JsonSerializerOptions ReceiptJson => EntityStorageJson.Options;
    /// <inheritdoc />
    public EntityTransitionOperationCapabilities TransitionOperationCapabilities => receipts is null
        ? EntityTransitionOperationCapabilities.Unsupported : receipts.Capabilities;

    /// <inheritdoc />
    public async Task<EntityTransitionOperationResult> TryGetTransitionOperation(OperationContext context, EntityTransitionOperationRequest request)
    {
        ValidateReceiptRequest(context, request);
        var retained = await ReadReceipt(context, null, null, OperationKey(request.Operation), creation: false).ConfigureAwait(false);
        return retained is null ? EntityTransitionOperationResult.NotFound() : retained.Replay(request);
    }
    /// <inheritdoc />
    public async Task<EntityTransitionOperationResult> TryGetCreationTransitionOperation(OperationContext context, EntityTransitionOperationRequest request)
    {
        ValidateReceiptRequest(context, request);
        var retained = await ReadReceipt(context, null, null, request.Subject.EntityId.Value, creation: true).ConfigureAwait(false);
        return retained is null ? EntityTransitionOperationResult.NotFound() : retained.ReplayCreation(request);
    }
    /// <inheritdoc />
    public async Task<EntityTransitionOperationResult> ResolveTransitionOperation(OperationContext context, EntityTransitionOperationReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        RequireReceipts(context);
        if (reference.Subject.EntityType.Value != EntityType) throw new ArgumentException("Receipt entity authority differs.", nameof(reference));
        var retained = await ReadReceipt(context, null, null, OperationKey(reference.Operation), creation: false).ConfigureAwait(false);
        return retained is null ? EntityTransitionOperationResult.NotFound() : retained.Replay(reference);
    }

    /// <summary>Commits state and immutable operation evidence in one native PostgreSQL transaction.</summary>
    /// <param name="context">Invocation cancellation and physical commit time.</param>
    /// <param name="commit">Canonical conditional write and process-owned result.</param>
    /// <returns>Committed/replayed receipt or structured identity, presence, or concurrency conflict.</returns>
    /// <remarks>No automatic retries. Cancellation or a connection failure during COMMIT is ambiguous;
    /// resolve the exact operation before deciding whether to retry. Receipt retention is explicit and must
    /// outlive supported retries. Rejected and NoChange outcomes lock and validate the existing authority,
    /// retain its concurrency token, and append only the receipt; they do not update state or append history.
    /// Does not deliver emissions or create an outbox.</remarks>
    /// <exception cref="ArgumentException">Entity, partition, or write evidence is invalid.</exception>
    /// <exception cref="NotSupportedException">Receipt support is not configured or encoding is unsupported.</exception>
    /// <exception cref="InvalidOperationException">Retained evidence is corrupt or exceeds its bound.</exception>
    /// <exception cref="NpgsqlException">Native transaction fails; no automatic retry occurs.</exception>
    /// <exception cref="OperationCanceledException">Cancellation is observed.</exception>
    /// <exception cref="ProcessWorkerFenceException">An attached worker fence is stale, expired, or its retained checkpoint has advanced.</exception>
    public Task<EntityTransitionOperationResult> CommitTransitionOperation(OperationContext context, EntityTransitionOperationCommit commit) =>
        CommitTransitionOperation(context, commit, null);

    internal Task<EntityTransitionOperationResult> CommitTransitionOperation(OperationContext context,
        EntityTransitionOperationCommit commit, PostgresEntityOutboxStorage? storage)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ValidateReceiptRequest(context, commit.Request);
        ValidateWrite(commit.Write);
        if (GetPartitionKey(commit.Write.Entity) != receipts!.PartitionKey)
            throw new ArgumentException("Transition candidate differs from the trusted receipt partition.", nameof(commit));
        if (storage is null || commit.PublicationAuthority != EntityTransitionEmissionPublicationAuthority.ReceiptHandoff
            || commit.Result.Emissions.IsEmpty)
            return EntityTransitionCommitProtocol.CommitAsync(this, context, commit,
                (operation, candidate) => TryCommitTransitionOperation(operation, candidate, null));

        RequireOutboxSource(storage);
        _ = new EntityOutboxCommit(commit.Write, commit.Result.Emissions);
        return EntityTransitionCommitProtocol.CommitAsync(this, context, commit,
            (operation, candidate) => TryCommitTransitionOperation(operation, candidate, storage.Options));
    }

    async Task<EntityTransitionOperationResult> TryCommitTransitionOperation(OperationContext context, EntityTransitionOperationCommit commit, PostgresEntityOutboxOptions? outbox)
    {
        await using var connection = await runtime.DataSource.OpenConnectionAsync(context.CancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(context.CancellationToken).ConfigureAwait(false);
        // Root ownership precedes all entity/receipt locks, so takeover cannot acknowledge a new owner
        // until this authorized mutation and its receipt have committed or rolled back.
        if (workerFence is not null)
            await workerFence.ValidateAsync(context, connection, transaction, commit.Request).ConfigureAwait(false);
        if (outbox is not null)
            await LockOutbox(context.CancellationToken, outbox, connection, transaction).ConfigureAwait(false);
        var operation = OperationKey(commit.Request.Operation);
        // Serialize identical occurrences and subject creation; collisions only reduce concurrency.
        await Lock("operation/" + operation).ConfigureAwait(false);
        await Lock("subject/" + commit.Request.Subject.EntityId.Value).ConfigureAwait(false);
        var creation = commit.SubjectCondition == EntityTransitionSubjectCondition.MustBeAbsent;
        EntitySnapshot snapshot;
        try
        {
            snapshot = commit.DecisionKind == TransitionDecisionKind.Applied
                ? await UpsertCore(context, connection, transaction, commit.Write, createOnly: creation).ConfigureAwait(false)
                : await RetainUnchangedSubject(context, connection, transaction, commit.Write).ConfigureAwait(false);
        }
        catch (ObservationConcurrencyConflictException)
        {
            return EntityTransitionCommitProtocol.Conflict(commit);
        }
        var receipt = new EntityTransitionOperationReceipt(commit, snapshot, context.UtcNow);
        var bytes = StrictDocumentJson.GetCanonicalBytes(receipt, ReceiptJson);
        if (bytes.Length > receipts!.MaximumReceiptBytes) throw new InvalidOperationException("Transition receipt exceeds the configured byte limit.");
        await using var insert = new NpgsqlCommand(receipts!.InsertSql, connection, transaction);
        Add(insert, EntityType, receipts.PartitionKey, operation, commit.Request.Subject.EntityId.Value,
            creation ? commit.Request.Subject.EntityId.Value : DBNull.Value, bytes, Hash(bytes), EntityStorageJson.FormatVersion);
        try { await insert.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation
            && exception.ConstraintName is { } name && receiptFenceNames!.Contains(name))
        {
            // Disposal rolls back both state and receipt before the shared resolver reads retained evidence.
            return EntityTransitionCommitProtocol.Conflict(commit);
        }
        if (outbox is not null)
            await AppendOutbox(context.CancellationToken, outbox, connection, transaction,
                new(snapshot, commit.Result.Emissions)).ConfigureAwait(false);
        await transaction.CommitAsync(context.CancellationToken).ConfigureAwait(false);
        return EntityTransitionOperationResult.Committed(receipt);

        async Task Lock(string key)
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1,0))", connection, transaction);
            Add(command, receipts!.Table + "/" + EntityType + "/" + receipts.PartitionKey + "/" + key);
            await command.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false);
        }
    }

    // A rejection or NoChange still needs an atomic concurrency check, but must not manufacture
    // an entity update (xmin, history, triggers or CDC) that can invalidate another operation.
    async Task<EntitySnapshot> RetainUnchangedSubject(OperationContext context, NpgsqlConnection connection,
        NpgsqlTransaction transaction, EntityWriteRequest write)
    {
        var id = write.Entity.EntityId.Value;
        var partition = GetPartitionKey(write.Entity);
        if (history is not null)
            await LockHistorySubject(context, connection, transaction, partition, id).ConfigureAwait(false);
        EntitySnapshot? snapshot;
        if (history?.Authority == EntityStateAuthority.Events)
        {
            var action = await Reconstitute(context, connection, transaction, partition, id).ConfigureAwait(false);
            snapshot = action is null ? null : new(action.State, partition, StreamToken(action.Position));
        }
        else
        {
            var template = sql.LockByIdentityAndPartition;
            await using var command = new NpgsqlCommand(template.Text, connection, transaction);
            BindReadParameters(command, template, id, partition);
            await using var reader = await command.ExecuteReaderAsync(context.CancellationToken).ConfigureAwait(false);
            snapshot = await reader.ReadAsync(context.CancellationToken).ConfigureAwait(false) ? ReadSnapshot(reader, selectedFields: null) : null;
            if (snapshot is not null && await reader.ReadAsync(context.CancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("A partitioned entity identity matched multiple rows.");
        }
        if (snapshot is null || snapshot.ConcurrencyToken != write.ExpectedConcurrencyToken)
            throw new ObservationConcurrencyConflictException("The unchanged entity no longer matches its concurrency fence.");
        if (snapshot.Entity != write.Entity)
            throw new ArgumentException("A rejected or NoChange transition cannot alter the authoritative entity.", nameof(write));
        return snapshot;
    }

    string ReceiptSelect(string projection, bool creation) =>
        $"SELECT {projection} FROM {receipts!.Table} WHERE entity_type=$1 AND partition_key=$2 AND {(creation ? "creation_subject" : "operation_id")}=$3";

    async Task<EntityTransitionOperationReceipt?> ReadReceipt(OperationContext context, NpgsqlConnection? connection,
        NpgsqlTransaction? transaction, string key, bool creation)
    {
        var options = receipts!;
        var text = ReceiptSelect("content, content_hash, format_version, operation_id, subject_id, creation_subject", creation);
        await using var command = connection is null ? runtime.DataSource.CreateCommand(text) : new NpgsqlCommand(text, connection, transaction);
        Add(command, EntityType, options.PartitionKey, key);
        await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess, context.CancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(context.CancellationToken).ConfigureAwait(false)) return null;
        var length = reader.GetBytes(0, 0, null, 0, 0);
        if (length <= 0 || length > options.MaximumReceiptBytes) throw new InvalidOperationException("Invalid receipt size.");
        var bytes = new byte[checked((int)length)];
        if (reader.GetBytes(0, 0, bytes, 0, bytes.Length) != length || Hash(bytes) != reader.GetString(1))
            throw new InvalidOperationException("Receipt integrity check failed.");
        if (reader.GetInt32(2) != EntityStorageJson.FormatVersion) throw new NotSupportedException("Receipt encoding requires explicit migration.");
        var receipt = JsonSerializer.Deserialize<EntityTransitionOperationReceipt>(bytes, ReceiptJson)
            ?? throw new InvalidOperationException("Receipt is absent.");
        ValidateReceiptRequest(context, receipt.Request);
        EntityDefinition.ValidateObservation(receipt.Entity.Entity.Observation);
        if (receipt.Entity.PartitionKey != options.PartitionKey || OperationKey(receipt.Request.Operation) != reader.GetString(3)
            || receipt.Request.Subject.EntityId.Value != reader.GetString(4)
            || (receipt.Commit.SubjectCondition == EntityTransitionSubjectCondition.MustBeAbsent
                ? reader.IsDBNull(5) || reader.GetString(5) != receipt.Request.Subject.EntityId.Value : !reader.IsDBNull(5))
            || !bytes.AsSpan().SequenceEqual(StrictDocumentJson.GetCanonicalBytes(receipt, ReceiptJson)))
            throw new InvalidOperationException("Retained receipt contradicts its identity or canonical evidence.");
        return receipt;
    }
    void RequireReceipts(OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        if (receipts is null) throw new NotSupportedException("Configure transition receipt storage before admitting process operations.");
    }
    void ValidateReceiptRequest(OperationContext context, EntityTransitionOperationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        RequireReceipts(context);
        if (request.Subject.EntityType.Value != EntityType) throw new ArgumentException("Receipt entity authority differs.", nameof(request));
    }
    static string OperationKey(EntityTransitionOperationIdentity operation) => Hash(StrictDocumentJson.GetCanonicalBytes(operation, ReceiptJson));
    static string Hash(byte[] bytes) => EntityStorageJson.Hash(bytes);
    static void Add(NpgsqlCommand command, params object[] values)
    {
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
    }
}
