using System.Collections.Immutable;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Execution;
using Cohesive.Adapters.Sql;
using Cohesive.Processes.Execution;
using Cohesive.Storage.Processes;
using Npgsql;
using NpgsqlTypes;

namespace Cohesive.Adapters.Postgres;

/// <summary>Durable PostgreSQL realization of the atomic provider-neutral Process store.</summary>
/// <remarks>
/// <para>
/// The portable <see cref="ProcessDurableStoreDocument"/> remains the semantic authority. PostgreSQL projects each
/// aggregate into one independently fenced instance root and deterministic content-addressed pages. Mutations write
/// only pages whose canonical content has not already been retained, then compare-and-swap the small root row in the
/// same transaction. Different Process instances therefore do not share one serialization lock.
/// </para>
/// <para>
/// <see cref="EnsureCreatedAsync"/> transactionally imports aggregates from the first-generation single-document
/// table when it exists. The source document is retained alongside its import fingerprint.
/// Run migration with exclusive ownership of the configured authority; concurrent first-generation writers are not
/// supported after the normalized projection becomes authoritative.
/// </para>
/// <para>
/// The caller owns the supplied <see cref="NpgsqlDataSource"/>. Call <see cref="EnsureCreatedAsync"/> explicitly
/// during bootstrap. Ordinary operations perform no schema DDL; reads lazily repair the terminal-discovery
/// projection of older roots from their canonical checkpoint. Upgrade readers and writers together.
/// </para>
/// </remarks>
public sealed partial class PostgresProcessDurableStore : IProcessDurableStore, IProcessInstanceSource
{
    const int MaximumCompareAndSwapAttempts = 32;
    readonly NpgsqlDataSource dataSource;
    readonly PostgresProcessDurableStoreOptions options;
    readonly PostgresProcessDurableStoreSql sql;
    readonly PostgresProcessReaders readers = new();

    /// <summary>Creates a PostgreSQL Process durability authority over a caller-owned data source.</summary>
    /// <param name="dataSource">Caller-owned PostgreSQL connection pool.</param>
    /// <param name="options">Exact authority, table binding, paging policy, and optional reconstruction bound.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public PostgresProcessDurableStore(
        NpgsqlDataSource dataSource,
        PostgresProcessDurableStoreOptions options)
    {
        this.dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        this.options = options ?? throw new ArgumentNullException(nameof(options));
        sql = new(options);
        Capabilities = new(
            SupportsAtomicAggregateCommit: true,
            SupportsCompareAndSwap: true,
            SupportsWorkerFencing: true,
            MaxCommitBytes: options.MaximumAggregateBytes);
    }

    /// <inheritdoc />
    public ProcessDurableStoreCapabilities Capabilities { get; }

    /// <inheritdoc />
    /// <exception cref="NpgsqlException">The discovery query fails.</exception>
    public async Task<ImmutableArray<ProcessInstanceId>> ListInstancesAsync(OperationContext context, ProcessInstanceId? after, int maximumInstances)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumInstances, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumInstances, 1000);
        var result = await PostgresNpgsqlExecution.ExecuteAsync(dataSource,
            sql.ListInstances(options.AuthorityId, after?.Value ?? "", maximumInstances), context.CancellationToken).ConfigureAwait(false);
        return [.. result.Rows.Select(row => new ProcessInstanceId((string)row[0]!))];
    }

    /// <inheritdoc />
    public async Task<ImmutableArray<ProcessInstanceId>> ListPendingInstancesAsync(OperationContext context, ProcessInstanceId? after, int maximumInstances)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumInstances, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maximumInstances, 1000);
        var result = await PostgresNpgsqlExecution.ExecuteAsync(dataSource,
            sql.ListInstances(options.AuthorityId, after?.Value ?? "", maximumInstances, pendingOnly: true), context.CancellationToken).ConfigureAwait(false);
        return [.. result.Rows.Select(row => new ProcessInstanceId((string)row[0]!))];
    }

    /// <summary>Creates normalized tables and transactionally imports any legacy authority document.</summary>
    /// <param name="context">Explicit cancellation, clock, identity, and tracing context.</param>
    /// <returns>A task completing after DDL and compatible migration commit.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    /// <exception cref="OperationCanceledException">The operation is cancelled before bootstrap commits.</exception>
    /// <exception cref="InvalidDataException">Legacy or normalized durable content fails canonical verification.</exception>
    /// <exception cref="NpgsqlException">PostgreSQL rejects or cannot execute bootstrap.</exception>
    public async Task EnsureCreatedAsync(OperationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ThrowIfCancellationRequested();
        var cancellationToken = context.CancellationToken;
        // Decide at bootstrap, never in a mutation. The clause only affects new page tables.
        var compression = options.PreferLz4PageCompression && await SupportsLz4Async(cancellationToken).ConfigureAwait(false)
            ? " COMPRESSION lz4"
            : string.Empty;
        await using (var command = dataSource.CreateCommand($$"""
            CREATE SCHEMA IF NOT EXISTS {{options.QualifiedSchema}};
            CREATE TABLE IF NOT EXISTS {{options.QualifiedTable}} (
                authority_id text PRIMARY KEY,
                revision bigint NOT NULL CHECK (revision > 0),
                document jsonb NOT NULL,
                document_fingerprint text NOT NULL,
                imported_fingerprint text,
                updated_at timestamptz NOT NULL
            );
            CREATE TABLE IF NOT EXISTS {{options.QualifiedPageTable}} (
                authority_id text NOT NULL,
                page_fingerprint text NOT NULL,
                content bytea{{compression}} NOT NULL,
                content_bytes integer NOT NULL CHECK (content_bytes > 0),
                created_at timestamptz NOT NULL,
                PRIMARY KEY (authority_id, page_fingerprint),
                CHECK (octet_length(content) = content_bytes)
            );
            CREATE TABLE IF NOT EXISTS {{options.QualifiedInstanceTable}} (
                authority_id text NOT NULL,
                instance_id text NOT NULL,
                physical_revision bigint NOT NULL CHECK (physical_revision > 0),
                storage_format text NOT NULL,
                aggregate_fingerprint text NOT NULL,
                aggregate_bytes bigint NOT NULL CHECK (aggregate_bytes > 0),
                page_manifest text NOT NULL CHECK (octet_length(page_manifest) > 0),
                page_count integer NOT NULL CHECK (page_count > 0),
                is_terminal boolean NOT NULL DEFAULT false,
                updated_at timestamptz NOT NULL,
                PRIMARY KEY (authority_id, instance_id)
            );
            ALTER TABLE {{options.QualifiedInstanceTable}} ADD COLUMN IF NOT EXISTS is_terminal boolean NOT NULL DEFAULT false;
            CREATE INDEX IF NOT EXISTS {{new SqlIdentifier(options.InstanceTable + "_recovery").ToSql(PostgresSqlDialect.Instance)}}
                ON {{options.QualifiedInstanceTable}} (authority_id, is_terminal, instance_id COLLATE "C");
            """))
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await MigrateLegacyDocumentAsync(context).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<ProcessDurableStoreSnapshot?> LoadAsync(
        OperationContext context,
        ProcessInstanceId instanceId) =>
        AccessAsync(
            context: context,
            instanceId: instanceId,
            operation: (store, providerContext) => store.LoadAsync(
                context: providerContext,
                instanceId: instanceId));

    /// <summary>Rewrites one instance as inline v1 pages before a coordinated rollback.</summary>
    /// <remarks>
    /// Quiesce all writers and run for every instance, including terminal instances. A later mutation uses the
    /// current encoding again. Only the physical root changes. Business revisions, leases and receipts are preserved.
    /// </remarks>
    /// <param name="context">Cancellation and tracing for this atomic rewrite.</param>
    /// <param name="instanceId">Instance in this store's authority.</param>
    /// <returns>The unchanged current snapshot, or null if there is no such instance.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is null.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="InvalidOperationException">The expanded aggregate exceeds the configured limit.</exception>
    /// <exception cref="InvalidDataException">The stored representation is invalid.</exception>
    /// <exception cref="NpgsqlException">PostgreSQL could not complete the transaction.</exception>
    public Task<ProcessDurableStoreSnapshot?> RewriteInPreviousFormatAsync(
        OperationContext context,
        ProcessInstanceId instanceId) =>
        AccessAsync(context, instanceId, (store, clock) => store.LoadAsync(clock, instanceId), downgrade: true);

    /// <inheritdoc />
    public Task<ProcessStoreMutationResult> InitializeAsync(
        OperationContext context,
        ProcessCommitId commitId,
        ProcessDurableCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        var instanceId = checkpoint.ContinuationIdentity.ProcessInstanceId;
        return AccessAsync(
            context: context,
            instanceId: instanceId,
            operation: (store, providerContext) => store.InitializeAsync(
                context: providerContext,
                commitId: commitId,
                checkpoint: checkpoint));
    }

    /// <inheritdoc />
    public Task<ProcessStoreMutationResult> AdmitInputAsync(
        OperationContext context,
        ProcessInstanceId instanceId,
        ProcessActivationInput input,
        DateTimeOffset admittedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(input);
        return AccessAsync(
            context: context,
            instanceId: instanceId,
            operation: (store, providerContext) => store.AdmitInputAsync(
                context: providerContext,
                instanceId: instanceId,
                input: input,
                admittedAtUtc: admittedAtUtc));
    }

    /// <inheritdoc />
    public Task<ProcessStoreMutationResult> AcquireWorkerAsync(
        OperationContext context,
        ProcessInstanceId instanceId,
        ProcessStorageRevision expectedRevision,
        string owner,
        TimeSpan leaseDuration,
        DateTimeOffset observedAtUtc) =>
        AccessAsync(
            context: context,
            instanceId: instanceId,
            operation: (store, providerContext) => store.AcquireWorkerAsync(
                context: providerContext,
                instanceId: instanceId,
                expectedRevision: expectedRevision,
                owner: owner,
                leaseDuration: leaseDuration,
                observedAtUtc: observedAtUtc));

    /// <inheritdoc />
    public Task<ProcessStoreMutationResult> RenewWorkerAsync(
        OperationContext context,
        ProcessInstanceId instanceId,
        string owner,
        ProcessWorkerFence fence,
        TimeSpan leaseDuration,
        DateTimeOffset observedAtUtc) =>
        AccessAsync(
            context: context,
            instanceId: instanceId,
            operation: (store, providerContext) => store.RenewWorkerAsync(
                context: providerContext,
                instanceId: instanceId,
                owner: owner,
                fence: fence,
                leaseDuration: leaseDuration,
                observedAtUtc: observedAtUtc));

    /// <inheritdoc />
    public Task<ProcessStoreMutationResult> CommitAsync(
        OperationContext context,
        ProcessDurableCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        var instanceId = commit.Checkpoint.ContinuationIdentity.ProcessInstanceId;
        return AccessAsync(
            context: context,
            instanceId: instanceId,
            operation: (store, providerContext) => store.CommitAsync(
                context: providerContext,
                commit: commit));
    }

    async Task<TResult> AccessAsync<TResult>(
        OperationContext context,
        ProcessInstanceId instanceId,
        Func<InMemoryProcessDurableStore, OperationContext, Task<TResult>> operation,
        bool downgrade = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(operation);
        if (string.IsNullOrWhiteSpace(instanceId.Value))
            throw new ArgumentException("A PostgreSQL Process-store operation requires an instance identity.", nameof(instanceId));
        context.ThrowIfCancellationRequested();
        for (var attempt = 0; attempt < MaximumCompareAndSwapAttempts; attempt++)
        {
            try
            {
                return await PostgresSerializationRetrier.ExecuteAsync(
                        context: context,
                        operation: () => AccessOnceAsync(
                            context: context,
                            instanceId: instanceId,
                            operation: operation,
                            downgrade: downgrade))
                    .ConfigureAwait(false);
            }
            catch (PostgresProcessDurableStoreConcurrencyException)
                when (attempt < MaximumCompareAndSwapAttempts - 1)
            {
                context.ThrowIfCancellationRequested();
            }
        }
        throw new DBConcurrencyException(
            $"The PostgreSQL Process aggregate '{instanceId.Value}' did not stabilize after {MaximumCompareAndSwapAttempts} compare-and-swap attempts.");
    }

    async Task<TResult> AccessOnceAsync<TResult>(
        OperationContext context,
        ProcessInstanceId instanceId,
        Func<InMemoryProcessDurableStore, OperationContext, Task<TResult>> operation,
        bool downgrade)
    {
        var cancellationToken = context.CancellationToken;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken)
            .ConfigureAwait(false);
        var execute = PostgresNpgsqlExecution.CreateTransactionExecutor(connection, transaction);
        var root = await LoadRootAsync(execute, instanceId, cancellationToken).ConfigureAwait(false);
        var loaded = root is null ? null
            : await LoadAggregateAsync(execute, instanceId, root, cancellationToken).ConfigureAwait(false);
        var reference = loaded is null
            ? new InMemoryProcessDurableStore()
            : new InMemoryProcessDurableStore(document: new(
                schemaVersion: ProcessDurableStoreDocument.CurrentSchemaVersion,
                aggregates: [loaded]));
        var providerNow = await ReadProviderNowAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var providerContext = context with { TimeProvider = new FixedTimeProvider(providerNow) };
        var result = await operation(reference, providerContext).ConfigureAwait(false);
        var replacement = reference.CaptureDocument().Aggregates;
        if (replacement.IsEmpty)
        {
            if (root is not null)
            {
                throw new InvalidOperationException(
                    "A PostgreSQL Process-store operation cannot remove an existing aggregate implicitly.");
            }
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        if (replacement.Length != 1 || replacement[0].InstanceId != instanceId)
        {
            throw new InvalidOperationException(
                "A PostgreSQL Process-store operation must retain exactly its addressed aggregate.");
        }

        // Every mutation published by the reference store advances its storage revision.
        // A replay can return an older receipt, so compare the current aggregate, not the
        // returned snapshot. Older roots still need their discovery flag repaired by CAS.
        var unchanged = root is not null && loaded?.Revision == replacement[0].Revision;
        if (unchanged && root is not null && (!downgrade || root.StorageFormat == PostgresProcessDurableStorePaging.PreviousFormat)
            && root.IsTerminal == PostgresProcessDurableStorePaging.IsTerminal(replacement[0]))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }

        // Repairing a discovery flag on read must not upgrade the wire format during rollback.
        var inline = downgrade || (unchanged && root?.StorageFormat == PostgresProcessDurableStorePaging.PreviousFormat);
        var paged = PostgresProcessDurableStorePaging.Page(replacement[0], options, inline);
        await PersistMissingPagesAsync(transaction, execute, paged, cancellationToken).ConfigureAwait(false);
        var stored = await execute(
                root is null
                    ? sql.InsertRoot(options.AuthorityId, instanceId.Value, paged)
                    : sql.UpdateRoot(options.AuthorityId, instanceId.Value, root.PhysicalRevision, paged),
                cancellationToken)
            .ConfigureAwait(false);
        if (stored.Rows.Length != 1)
            throw new PostgresProcessDurableStoreConcurrencyException(instanceId);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    async Task<bool> SupportsLz4Async(CancellationToken cancellationToken)
    {
        // Older PostgreSQL versions have no row for this setting. Builds without
        // LZ4 omit it from the server's supported compression methods.
        await using var command = dataSource.CreateCommand("""
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_settings
                WHERE name = 'default_toast_compression' AND 'lz4' = ANY(enumvals)
            )
            """);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
    }

    async Task MigrateLegacyDocumentAsync(OperationContext context)
    {
        var cancellationToken = context.CancellationToken;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(
                IsolationLevel.ReadCommitted,
                cancellationToken)
            .ConfigureAwait(false);
        // Upgrade the pre-paging table before taking a row lock. Avoid a lock upgrade
        // between concurrent authority imports and avoid ALTER on subsequent boots.
        await using (var column = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT FROM pg_catalog.pg_attribute
                WHERE attrelid = @legacy::regclass AND attname = 'imported_fingerprint' AND NOT attisdropped
            )
            """, connection, transaction))
        {
            column.Parameters.AddWithValue("legacy", options.QualifiedTable);
            if (await column.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                await using var upgrade = new NpgsqlCommand(
                    $"ALTER TABLE {options.QualifiedTable} ADD COLUMN IF NOT EXISTS imported_fingerprint text",
                    connection, transaction);
                await upgrade.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        string? documentJson = null;
        string? retainedFingerprint = null;
        string? importedFingerprint = null;
        await using (var command = new NpgsqlCommand($$"""
            SELECT document::text, document_fingerprint, imported_fingerprint
            FROM {{options.QualifiedTable}}
            WHERE authority_id = @authority_id
            FOR UPDATE;
            """, connection, transaction))
        {
            command.Parameters.Add(new NpgsqlParameter
            {
                ParameterName = "authority_id",
                NpgsqlDbType = NpgsqlDbType.Text,
                Value = options.AuthorityId
            });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                documentJson = reader.GetString(0);
                retainedFingerprint = reader.GetString(1);
                importedFingerprint = reader.IsDBNull(2) ? null : reader.GetString(2);
            }
        }
        if (documentJson is null)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var document = ProcessDurableStoreJsonSerializer.Deserialize(documentJson, out var inline);
        var canonical = inline ? ProcessDurableStoreJsonSerializer.SerializeV2(document)
            : ProcessDurableStoreJsonSerializer.Serialize(document);
        if (!string.Equals(Fingerprint(canonical), retainedFingerprint, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                "The legacy PostgreSQL Process durable-store fingerprint does not match its canonical document.");
        }

        if (importedFingerprint is not null && importedFingerprint != retainedFingerprint)
            throw new InvalidDataException("The legacy Process authority changed after import.");

        var execute = PostgresNpgsqlExecution.CreateTransactionExecutor(connection, transaction);
        foreach (var aggregate in document.Aggregates)
        {
            context.ThrowIfCancellationRequested();
            var existing = await LoadRootAsync(execute, aggregate.InstanceId, cancellationToken).ConfigureAwait(false);
            if (importedFingerprint is not null)
            {
                // After import, a process may have advanced. Never overwrite or recreate it from the old snapshot.
                if (existing is null)
                    throw new InvalidDataException($"Imported Process root '{aggregate.InstanceId.Value}' is missing.");
                continue;
            }
            var paged = PostgresProcessDurableStorePaging.Page(aggregate, options, inline);
            if (existing is not null)
            {
                if (!string.Equals(
                        existing.AggregateFingerprint,
                        paged.AggregateFingerprint,
                        StringComparison.Ordinal))
                {
                    throw new InvalidDataException(
                        $"Normalized Process aggregate '{aggregate.InstanceId.Value}' conflicts with its legacy authority document.");
                }
                continue;
            }

            await PersistMissingPagesAsync(transaction, execute, paged, cancellationToken).ConfigureAwait(false);
            var inserted = await execute(
                    sql.InsertRoot(options.AuthorityId, aggregate.InstanceId.Value, paged),
                    cancellationToken)
                .ConfigureAwait(false);
            if (inserted.Rows.Length != 1)
            {
                throw new DBConcurrencyException(
                    $"Process aggregate '{aggregate.InstanceId.Value}' changed during legacy migration.");
            }
        }
        if (importedFingerprint is null)
        {
            // The locked source, all imported pages, and the import receipt commit together.
            await using var record = new NpgsqlCommand($$"""
                UPDATE {{options.QualifiedTable}} SET imported_fingerprint = document_fingerprint
                WHERE authority_id = @authority_id;
                """, connection, transaction);
            record.Parameters.AddWithValue("authority_id", options.AuthorityId);
            await record.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    async ValueTask<PostgresProcessDurableStoreRoot?> LoadRootAsync(
        PostgresNpgsqlCommandExecutor execute,
        ProcessInstanceId instanceId,
        CancellationToken cancellationToken,
        bool forUpdate = false)
    {
        var result = await execute(
                sql.LoadRoot(options.AuthorityId, instanceId.Value, forUpdate),
                cancellationToken)
            .ConfigureAwait(false);
        if (result.Rows.IsEmpty)
            return null;
        if (result.Rows.Length != 1)
        {
            throw new InvalidDataException(
                $"PostgreSQL retained multiple roots for Process aggregate '{instanceId.Value}'.");
        }
        var row = result.Rows[0];
        var root = new PostgresProcessDurableStoreRoot(
            PhysicalRevision: (long)row[0]!,
            StorageFormat: (string)row[1]!,
            AggregateFingerprint: (string)row[2]!,
            AggregateBytes: (long)row[3]!,
            PageManifest: (string)row[4]!,
            PageCount: (int)row[5]!,
            IsTerminal: (bool)row[6]!);
        if (root.StorageFormat is not (PostgresProcessDurableStorePaging.Format or PostgresProcessDurableStorePaging.PreviousFormat))
        {
            throw new InvalidDataException(
                $"Process aggregate '{instanceId.Value}' uses unsupported PostgreSQL storage format '{root.StorageFormat}'.");
        }
        var manifest = PostgresProcessDurableStorePaging.ParseManifest(root.PageManifest);
        if (manifest.Length != root.PageCount)
        {
            throw new InvalidDataException(
                $"Process aggregate '{instanceId.Value}' page count differs from its manifest.");
        }
        return root;
    }

    async ValueTask<ProcessDurableAggregateDocument> LoadAggregateAsync(
        PostgresNpgsqlCommandExecutor execute,
        ProcessInstanceId instanceId,
        PostgresProcessDurableStoreRoot root,
        CancellationToken cancellationToken)
    {
        var manifest = PostgresProcessDurableStorePaging.ParseManifest(root.PageManifest);
        var unique = manifest.Distinct(StringComparer.Ordinal).ToImmutableArray();
        var result = await execute(
                sql.LoadPages(options.AuthorityId, unique),
                cancellationToken)
            .ConfigureAwait(false);
        var pages = ImmutableDictionary.CreateBuilder<string, ImmutableArray<byte>>(StringComparer.Ordinal);
        foreach (var row in result.Rows)
        {
            var fingerprint = (string)row[0]!;
            var content = (byte[])row[1]!;
            var declaredBytes = (int)row[2]!;
            if (content.Length != declaredBytes || !pages.TryAdd(fingerprint, ImmutableArray.Create(content)))
            {
                throw new InvalidDataException(
                    $"Process aggregate '{instanceId.Value}' retained malformed or duplicate page '{fingerprint}'.");
            }
        }
        return readers.For(instanceId).Reconstruct(
            aggregateFingerprint: root.AggregateFingerprint,
            aggregateBytes: root.AggregateBytes,
            manifest: root.PageManifest,
            pages: pages,
            options: options,
            storageFormat: root.StorageFormat);
    }

    // At most 1 MiB of copied content per submission with the default 64 KiB page limit.
    internal const int MaximumPagesPerBatch = 16;

    async ValueTask PersistMissingPagesAsync(
        NpgsqlTransaction transaction,
        PostgresNpgsqlCommandExecutor execute,
        PostgresProcessDurablePagedAggregate aggregate,
        CancellationToken cancellationToken)
    {
        var unique = aggregate.Pages
            .DistinctBy(static page => page.Fingerprint, StringComparer.Ordinal)
            .OrderBy(static page => page.Fingerprint, StringComparer.Ordinal)
            .ToArray();
        ImmutableArray<string> fingerprints = [.. unique.Select(static page => page.Fingerprint)];
        var retained = await execute(
                sql.FindPages(options.AuthorityId, fingerprints),
                cancellationToken)
            .ConfigureAwait(false);
        var existing = retained.Rows.Select(static row => (string)row[0]!).ToHashSet(StringComparer.Ordinal);
        // All writers acquire page keys in the same order, including across batch boundaries.
        // The caller publishes the root only after all submissions have completed on its transaction.
        var missing = unique.Where(page => !existing.Contains(page.Fingerprint));
        foreach (var pages in missing.Chunk(MaximumPagesPerBatch))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var batch = new NpgsqlBatch(transaction.Connection, transaction);
            foreach (var page in pages)
                batch.BatchCommands.Add(sql.InsertPage(options.AuthorityId, page));
            await batch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    async ValueTask<DateTimeOffset> ReadProviderNowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql.ProviderNowSql, connection, transaction);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("PostgreSQL returned no Process-store clock observation.");
        var databaseNow = (DateTime)value;
        return new(DateTime.SpecifyKind(databaseNow, DateTimeKind.Utc));
    }

    static string Fingerprint(string document) =>
        $"sha256-v1:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document)))}";

    sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

sealed record PostgresProcessDurableStoreRoot(
    long PhysicalRevision,
    string StorageFormat,
    string AggregateFingerprint,
    long AggregateBytes,
    string PageManifest,
    int PageCount,
    bool IsTerminal);

sealed class PostgresProcessDurableStoreConcurrencyException(ProcessInstanceId instanceId)
    : InvalidOperationException(
        $"The PostgreSQL Process aggregate '{instanceId.Value}' changed before its root compare-and-swap.");
