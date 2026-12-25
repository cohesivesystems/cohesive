using Cohesive.Adapters.Sql;
using Cohesive.Prelude;
using Cohesive.Storage;
using Cohesive.Transitions.Model;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Claims due entities in one statement. HTTP runs after the claim commits, with no connection held.</summary>
public sealed class PostgresDeliveryWorker : BackgroundService, IStartupReadiness
{
    readonly NpgsqlDataSource database;
    readonly PostgresEntityRepository repository;
    readonly string partition;
    readonly ILogger logger;
    readonly PostgresDeliveryOptions options;
    readonly DeliveryRoute[] routes;
    readonly string claim;
    readonly int routeIndex;
    readonly PostgresCatalogSchema schema;
    readonly string park;
    readonly string advance;
    readonly string inspect;
    readonly PostgresStartupCheck startup;

    /// <summary>Whether the worker has admitted its schema. Does not probe current database connectivity.</summary>
    public bool IsSchemaValidated => startup.IsReady;
    bool IStartupReadiness.IsStartupReady => IsSchemaValidated;

    sealed record Attempt(string Id, uint Version, int Count, DeliveryRoute Route, string Key,
        string? Checkpoint, EntitySnapshot? Snapshot, Exception? Invalid);

    internal PostgresDeliveryWorker(NpgsqlDataSource database, PostgresEntityRepository repository,
        PostgresEntityRepositoryMapping mapping, EntityDefinition entity, string partition, ILogger logger, PostgresDeliveryOptions options,
        DeliveryRoute[] routes)
    {
        this.database = database;
        this.repository = repository;
        this.partition = partition;
        this.logger = logger;
        startup = new("entity delivery schema", logger);
        this.options = options;
        this.routes = routes;
        var dialect = PostgresSqlDialect.Instance;
        var table = mapping.Table.ToSql(dialect);
        var due = PostgresSqlDialect.Identifier(options.DueColumn).ToSql(dialect);
        var id = mapping.FieldByName[mapping.IdentityField].Column.ToSql(dialect);
        var scope = mapping.FieldByName[mapping.PartitionField].Column.ToSql(dialect);
        var fallback = routes.Any(r => r.Fallback);
        if (fallback && (options.DueColumn == "delivery_fallback" || mapping.VersionColumn.Value == "delivery_fallback"
            || mapping.Fields.Any(f => f.Column.Value == "delivery_fallback")))
            throw new ArgumentException("Reserve delivery_fallback for delivery metadata.", nameof(mapping));
        var progress = fallback ? "e.delivery_fallback" : "NULL::text";
        schema = new([new(table, [
            .. mapping.Fields.Select(f => PostgresEntitySchema.MappedColumn(entity, mapping, f.FieldName)),
            new(mapping.VersionColumn.Value, "bigint", true),
            new(options.DueColumn, "timestamp with time zone", true),
            new("delivery_key", "text", false),
            new("delivery_attempts", "integer", true, DefaultValue: 0),
            .. fallback ? new[] { new PostgresCatalogSchema.Column("delivery_fallback", "text", false) }
                : Array.Empty<PostgresCatalogSchema.Column>(),
            .. options.PersistParkReason
                ? new[] { new PostgresCatalogSchema.Column("delivery_park_reason", "text", false) }
                : Array.Empty<PostgresCatalogSchema.Column>()
        ], [new([mapping.FieldByName[mapping.PartitionField].Column.Value,
            mapping.FieldByName[mapping.IdentityField].Column.Value])])]);
        // Write the reason under the same xmin fence as the parking decision. A new
        // claim after operator repair invalidates any earlier reason in that statement.
        var saveReason = options.PersistParkReason ? ", delivery_park_reason = $4" : "";
        var clearReason = options.PersistParkReason ? "delivery_park_reason = NULL," : "";
        var reasonColumn = options.PersistParkReason ? "e.delivery_park_reason" : "NULL::text";
        park = $"UPDATE {table} SET {due} = 'infinity'{saveReason} WHERE {scope} = $1 AND {id} = $2 AND xmin = $3";
        // A refusal grants permission to contact exactly one additional account. Commit
        // that grant before making it claimable. A superseded worker cannot grant it.
        advance = $"""
            UPDATE {table} SET delivery_fallback = $5, delivery_attempts = 0, {due} = statement_timestamp()
            WHERE {scope} = $1 AND {id} = $2 AND xmin = $3 AND delivery_key COLLATE "C" = $4
            """;
        var pending = string.Join(" OR ", routes.Select(r => $"({r.Predicate})"));
        var choose = string.Join(" ", routes.Select((r, i) => $"WHEN {r.Predicate} THEN {i}"));
        // Use one ordered choice for eligibility, the claim, the historical migration and inspection.
        var route = $"CASE {choose} END";
        var keys = string.Join(" ", routes.Select((r, i) => $"WHEN {i} THEN e.{r.Key}"));
        var selectedKey = $"CASE ({route}) {keys} END";
        KeyBackfillSql = $"""
            WITH candidates AS MATERIALIZED (
                SELECT e.{id} AS subject, {selectedKey} AS original_key
                FROM {table} AS e
                WHERE e.{scope} = $1 AND e.delivery_key IS NULL AND ({pending})
                FOR UPDATE
            ), missing AS (
                SELECT count(*) AS missing_keys FROM candidates
                WHERE original_key IS NULL OR btrim(original_key) = ''
            ), pinned AS (
                UPDATE {table} AS e SET delivery_key = c.original_key
                FROM candidates AS c
                WHERE e.{scope} = $1 AND e.{id} = c.subject AND e.delivery_key IS NULL
                    AND (SELECT missing_keys FROM missing) = 0
                RETURNING 1
            )
            SELECT missing_keys, (SELECT count(*) FROM pinned) AS pinned_rows FROM missing
            """;
        inspect = $"""
            SELECT e.delivery_attempts, e.{due} = 'infinity'::timestamptz, e.delivery_key,
                {route}, {selectedKey}, {reasonColumn}, {progress}
            FROM {table} AS e WHERE e.{scope} = $1 AND e.{id} = $2
            """;
        // Preserve the repository's read layout, including the post-claim concurrency token.
        var columns = string.Join(", ", mapping.Fields.Select(f => $"e.{f.Column.ToSql(dialect)}"));
        routeIndex = mapping.Fields.Length + 2;
        claim = $"""
            WITH due AS (
                SELECT e.{id} AS subject, {route} AS route
                FROM {table} e
                WHERE e.{scope} = $1 AND e.{due} <= statement_timestamp() AND ({pending})
                ORDER BY e.{due}, e.{id} LIMIT $2 FOR UPDATE SKIP LOCKED
            )
            UPDATE {table} e SET
                delivery_key = COALESCE(e.delivery_key, CASE due.route {keys} END),
                delivery_attempts = e.delivery_attempts + 1, {clearReason}
                {due} = clock_timestamp() + LEAST($4::interval,
                    $3::interval * (1 << LEAST(5, GREATEST(0, e.delivery_attempts - 1))))
            FROM due WHERE e.{scope} = $1 AND e.{id} = due.subject
            RETURNING {columns}, e.{mapping.VersionColumn.ToSql(dialect)}, e.xmin, due.route, e.{id}, e.delivery_key, e.delivery_attempts, {progress}
            """;
    }

    /// <summary>Parameterized PostgreSQL UPDATE to pin eligible rows with no outstanding key.</summary>
    /// <remarks>Export from the original reviewed routes before changing selectors or route order.
    /// Preserve the SQL with the migration. Bind the authorized partition as text parameter $1 after
    /// draining workers and adding the delivery columns. Includes leased rows. Leaves pins, attempt
    /// counts and due times intact. Read the single result row (missing_keys, pinned_rows) as two
    /// Int64 counts. A null or space-only key prevents all updates. Stop rollout when missing_keys
    /// is nonzero. No input, provider key or partition value is embedded.</remarks>
    public string KeyBackfillSql { get; }

    /// <summary>Read delivery metadata for one entity without claiming work or contacting a provider.</summary>
    /// <param name="entityId">Entity identity in this worker's authorized partition.</param>
    /// <param name="cancellationToken">Cancellation for the database read.</param>
    /// <returns>A point-in-time view under the current routes, or null for a missing entity.</returns>
    /// <exception cref="ArgumentException">The identity is blank.</exception>
    /// <exception cref="PostgresSchemaValidationException">The delivery schema is incompatible.</exception>
    public async Task<PostgresDeliveryState?> InspectAsync(string entityId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        await using var command = database.CreateCommand(inspect);
        command.Parameters.AddWithValue(partition);
        command.Parameters.AddWithValue(entityId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var pinned = !reader.IsDBNull(2);
        var eligible = !reader.IsDBNull(3);
        // Match the dispatcher's ordinal semantics even with a case-insensitive database collation.
        bool? matches = pinned && eligible
            ? !reader.IsDBNull(4) && string.Equals(reader.GetString(2), reader.GetString(4), StringComparison.Ordinal)
            : null;
        var parked = reader.GetBoolean(1);
        DeliveryParkReason? reason = null;
        if (parked && !reader.IsDBNull(5))
        {
            var code = reader.GetString(5);
            reason = Enum.TryParse<DeliveryParkReason>(code, out var parsed) && Enum.IsDefined(parsed) && parsed.ToString() == code
                ? parsed : DeliveryParkReason.Unknown;
        }
        return new(reader.GetInt32(0), parked, eligible, pinned, matches) { ParkReason = reason, HasFallbackCheckpoint = !reader.IsDBNull(6) };
    }

    /// <summary>Recheck worker columns without starting delivery, claiming rows or calling the provider.</summary>
    /// <exception cref="PostgresSchemaValidationException">The worker schema is incompatible.</exception>
    /// <exception cref="NpgsqlException">The database could not be inspected.</exception>
    public Task ValidateSchemaAsync(CancellationToken ct = default) =>
        schema.ValidateProjectionAsync(database, ct);

    async Task EnsureSchemaAsync(CancellationToken ct)
    {
        if (!startup.IsReady)
            await startup.RunAsync(ValidateSchemaAsync, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!startup.IsReady)
            await startup.StartAsync(ValidateSchemaAsync, options.RetryTransientStartup, cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Attempt one bounded batch. The count includes deferred, parked and superseded claims.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default) =>
        (await RunBatchAsync(cancellationToken).ConfigureAwait(false)).Claimed;

    /// <summary>Claim eligible entities and report each outcome separately.</summary>
    /// <param name="cancellationToken">Host shutdown leaves outstanding claims recoverable.</param>
    /// <returns>Counts of committed receipts, deferred attempts, parked rows and lost claims.</returns>
    /// <exception cref="PostgresSchemaValidationException">The mapped table or scheduling columns do not match.</exception>
    public async Task<DeliveryBatch> RunBatchAsync(CancellationToken cancellationToken = default)
    {
        if (System.Transactions.Transaction.Current != null)
            throw new InvalidOperationException("Entity delivery requires independent commits.");
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        var batch = new List<Attempt>();
        await using (var command = database.CreateCommand(claim))
        {
            command.Parameters.AddWithValue(partition);
            command.Parameters.AddWithValue(options.Parallelism);
            command.Parameters.AddWithValue(options.RetryAfter);
            // PostgreSQL LEAST ignores a null bound, preserving the existing exponential schedule.
            command.Parameters.AddWithValue((object?)options.MaximumRetryDelay ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                EntitySnapshot? snapshot = null;
                Exception? invalid = null;
                try { snapshot = repository.ReadSnapshot(reader, null); }
                catch (Exception error) when (DeliveryLoop.CanIsolate(error, cancellationToken) && error is not NpgsqlException)
                {
                    invalid = error;
                }
                batch.Add(new(reader.GetString(routeIndex + 1), reader.GetFieldValue<uint>(routeIndex - 1),
                    reader.GetInt32(routeIndex + 3), routes[reader.GetInt32(routeIndex)],
                    reader.IsDBNull(routeIndex + 2) ? "" : reader.GetString(routeIndex + 2),
                    reader.IsDBNull(routeIndex + 4) ? null : reader.GetString(routeIndex + 4), snapshot, invalid));
            }
        }

        // The SQL limit bounds fan-out. A fault in one task cannot cancel its peers.
        var results = await Task.WhenAll(batch.Select(item => DeliverAsync(item, cancellationToken))).ConfigureAwait(false);
        return new(results.Count(r => r == Outcome.Recorded), results.Count(r => r == Outcome.Deferred),
            results.Count(r => r == Outcome.Parked), results.Count(r => r == Outcome.Superseded))
            { Advanced = results.Count(r => r == Outcome.Advanced) };
    }

    enum Outcome { Recorded, Deferred, Parked, Superseded, Advanced }

    async Task<Outcome> DeliverAsync(Attempt item, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (item.Invalid != null) throw new InvalidOperationException("Invalid entity snapshot.", item.Invalid);
            var result = await item.Route.Deliver(item.Snapshot!, item.Key, item.Checkpoint, ct).ConfigureAwait(false);
            if (result.Recorded) return Outcome.Recorded;
            if (result.Deferred) return Outcome.Deferred;
            if (result.Checkpoint is { } checkpoint)
            {
                await using var command = database.CreateCommand(advance);
                command.Parameters.AddWithValue(partition);
                command.Parameters.AddWithValue(item.Id);
                command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Xid, item.Version);
                command.Parameters.AddWithValue(item.Key);
                command.Parameters.AddWithValue(checkpoint);
                if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1) return Outcome.Advanced;
            }
        }
        catch (Exception error) when (DeliveryLoop.CanIsolate(error, ct) && DeliveryLoop.Retryable(error))
        {
            logger.LogWarning("Deferred delivery {Partition}/{Entity} attempt {Attempt} after {Failure}.",
                partition, item.Id, item.Count, error.GetType().Name);
            return Outcome.Deferred;
        }
        catch (Exception error) when (DeliveryLoop.CanIsolate(error, ct))
        {
            var reason = error switch
            {
                DeliveryFault fault => fault.Reason,
                NpgsqlException => DeliveryParkReason.StorageFailure,
                _ when item.Invalid != null => DeliveryParkReason.InvalidSnapshot,
                _ => DeliveryParkReason.Unknown
            };
            await using var command = database.CreateCommand(park);
            command.Parameters.AddWithValue(partition);
            command.Parameters.AddWithValue(item.Id);
            command.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Xid, item.Version);
            if (options.PersistParkReason) command.Parameters.AddWithValue(reason.ToString());
            var parked = await DeliveryLoop.TryParkAsync(command, logger, partition, error, ct).ConfigureAwait(false);
            if (parked == null)
            {
                logger.LogError("Unconfirmed parking for {Partition}/{Entity} attempt {Attempt} due to {ParkReason}.",
                    partition, item.Id, item.Count, reason);
                return Outcome.Deferred;
            }
            if (parked == 1)
            {
                logger.LogError("Parked delivery {Partition}/{Entity} attempt {Attempt} due to {ParkReason} ({Failure}). Reconcile before retry.",
                    partition, item.Id, item.Count, reason, DeliveryLoop.FailureCode(error));
                return Outcome.Parked;
            }
        }
        logger.LogInformation("Superseded delivery {Partition}/{Entity} attempt {Attempt}.", partition, item.Id, item.Count);
        return Outcome.Superseded;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await startup.CompleteAsync(ValidateSchemaAsync, stoppingToken).ConfigureAwait(false);
        await DeliveryLoop.RunAsync(async ct => await RunOnceAsync(ct).ConfigureAwait(false) > 0,
            options.IdleDelay, logger, partition, stoppingToken).ConfigureAwait(false);
    }
}

/// <summary>Disposition counts for one bounded delivery pass.</summary>
/// <param name="Recorded">Receipts committed.</param>
/// <param name="Deferred">Retryable failures and unconfirmed parking attempts.</param>
/// <param name="Parked">Invalid work requiring operator intervention.</param>
/// <param name="Superseded">Claims lost before recording or parking.</param>
public sealed record DeliveryBatch(int Recorded, int Deferred, int Parked, int Superseded)
{
    /// <summary>Confirmed intermediate refusals committed for the next account.</summary>
    public int Advanced { get; init; }

    /// <summary>Total attempts, including those without a new receipt.</summary>
    public int Claimed => Recorded + Deferred + Parked + Superseded + Advanced;
}

/// <summary>Operator view of a single row. Key values and provider inputs stay private.</summary>
/// <param name="Attempts">Claims made since the last receipt or refusal checkpoint.</param>
/// <param name="Parked">Automatic retries are suspended until an operator intervenes.</param>
/// <param name="Eligible">A route matches the current entity, independently of scheduling.</param>
/// <param name="HasPinnedKey">An outstanding provider key is retained.</param>
/// <param name="KeyMatches">Ordinal agreement with the selected key, or null without a pin or eligible route.</param>
public sealed record PostgresDeliveryState(int Attempts, bool Parked, bool Eligible, bool HasPinnedKey, bool? KeyMatches)
{
    /// <summary>Whether this row carries an intermediate refusal checkpoint.</summary>
    public bool HasFallbackCheckpoint { get; init; }

    /// <summary>Last durable reason for a parked row, or null if absent or persistence was disabled.</summary>
    public DeliveryParkReason? ParkReason { get; init; }
}
