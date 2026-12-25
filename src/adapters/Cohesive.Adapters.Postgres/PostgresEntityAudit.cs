using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Storage;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceBindings
{
    /// <summary>Explicitly extend an existing audit with trailing scalar fields before binding.</summary>
    /// <param name="database">Database with the extended source columns already prepared.</param>
    /// <param name="previous">Exact earlier layout, including public names.</param>
    /// <param name="legacyDefaults">Scalar values for appended fields keyed by canonical name. Each source row must still have these defaults.</param>
    /// <param name="cancellationToken">Cancellation rolls back the migration.</param>
    /// <typeparam name="T">Current entity type.</typeparam>
    /// <returns>True if upgraded, false for an absent or already current audit.</returns>
    /// <exception cref="ArgumentException">Incompatible policy, fields or defaults.</exception>
    /// <exception cref="InvalidOperationException">Unknown installation or unrecorded changes to new columns.</exception>
    /// <remarks>For ordinary entity audit only. Run before accepting writes. Locks the source and rewrites retained snapshots.</remarks>
    public Task<bool> ExtendAuditAsync<T>(NpgsqlDataSource database, EntityAudit<T> previous,
        IReadOnlyDictionary<string, object?> legacyDefaults, CancellationToken cancellationToken = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(legacyDefaults);
        var entity = previous.Entity;
        var shape = entity.Definition.StateShape.QualifiedId;
        if (!audits.TryGetValue(shape, out var current) || recoverable.Contains(shape) || events.ContainsKey(shape))
            throw new ArgumentException("A plain entity audit is required.", nameof(previous));
        var mapping = Mapping(entity);
        var before = new PostgresEntityAudit(database, mapping, previous.Policy);
        var after = new PostgresEntityAudit(database, mapping, current);
        return after.ExtendAsync(before, legacyDefaults, cancellationToken);
    }

    /// <summary>Bind prepared tables and install all declared audit conventions in one transaction.</summary>
    /// <param name="database">Borrowed database with the mapped schema in place.</param>
    /// <param name="authority">Repository authority.</param>
    /// <param name="cancellationToken">Cancels setup before registration is returned.</param>
    /// <returns>A registration ready for reads and writes. Unconfigured entities incur no audit IO.</returns>
    /// <exception cref="ArgumentException">The authority or a mapped audit field is invalid.</exception>
    /// <exception cref="InvalidOperationException">An existing installation is incompatible.</exception>
    /// <exception cref="NpgsqlException">Schema access or installation failed.</exception>
    public Task<PostgresPersistenceRegistration> BindAsync(NpgsqlDataSource database, string authority,
        CancellationToken cancellationToken = default) =>
        BindAsync(new PostgresNpgsqlRuntimeBinding(Database, database, authority), cancellationToken);

    /// <summary>Bind an explicit native runtime, including any replication configuration.</summary>
    /// <param name="runtime">Exact native runtime for this placement.</param>
    /// <param name="cancellationToken">Cancels admission and uncommitted installation.</param>
    /// <returns>Registration after every required convention is installed.</returns>
    /// <exception cref="ArgumentException">The database or a mapped audit field is incompatible.</exception>
    /// <exception cref="InvalidOperationException">An existing installation is incompatible.</exception>
    /// <exception cref="NpgsqlException">Schema access or installation failed.</exception>
    public async Task<PostgresPersistenceRegistration> BindAsync(PostgresNpgsqlRuntimeBinding runtime,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var registration = Attach(runtime);
        if (audits.Count != 0 || recoverable.Count != 0 || events.Count != 0)
        {
            if ((recoverable.Count != 0 || events.Count != 0) && HistoryConfiguration is not null)
                throw new NotSupportedException("Use a single state authority per binding.");
            var readers = audits.ToDictionary(pair => pair.Key,
                pair => new PostgresEntityAudit(runtime.DataSource, Tables[pair.Key].Mapping, pair.Value));
            var repairs = recoverable.ToDictionary(key => key,
                key => new PostgresEntityRecovery(runtime.DataSource, Tables[key].Mapping, audits.ContainsKey(key)));
            var streams = events.ToDictionary(pair => pair.Key, pair => new PostgresEntityEvents(runtime,
                Tables[pair.Key].Entity, Tables[pair.Key].Mapping, pair.Value, audits.GetValueOrDefault(pair.Key)));
            await registration.InstallAsync(readers, repairs, streams, cancellationToken).ConfigureAwait(false);
        }
        foreach (var publication in publications.Values)
            await registration.InstallPublication(publication, cancellationToken).ConfigureAwait(false);
        return registration;
    }
}

public sealed partial class PostgresPersistenceRegistration
{
    IReadOnlyDictionary<QualifiedShapeId, PostgresEntityAudit>? readers;

    IReadOnlyDictionary<QualifiedShapeId, PostgresEntityRecovery>? recovery;
    IReadOnlyDictionary<QualifiedShapeId, PostgresEntityEvents>? streams;

    PostgresEntityHistoryStorage? HistoryFor(QualifiedShapeId key, PostgresEntityHistoryStorage? history = null)
    {
        if (streams?.GetValueOrDefault(key) is not { } events) return history;
        if (history is not null) throw new InvalidOperationException("Multiple state authorities for one entity.");
        return events;
    }

    /// <summary>Resolve private, offline recovery for the exact enrolled entity.</summary>
    /// <typeparam name="T">Entity state.</typeparam>
    /// <param name="entity">Entity in this registration.</param>
    /// <returns>Partition-scoped repair operations.</returns>
    /// <exception cref="InvalidOperationException">The runtime did not require recovery.</exception>
    public IEntityRecovery Recovery<T>(DomainEntity<T> entity) where T : notnull
    {
        _ = bindings.Mapping(entity);
        return (IEntityRecovery?)streams?.GetValueOrDefault(entity.Definition.StateShape.QualifiedId)
            ?? recovery?.GetValueOrDefault(entity.Definition.StateShape.QualifiedId)
            ?? throw new InvalidOperationException("The entity runtime does not declare recovery.");
    }

    internal async Task InstallAsync(Dictionary<QualifiedShapeId, PostgresEntityAudit> configured,
        Dictionary<QualifiedShapeId, PostgresEntityRecovery> repairs, Dictionary<QualifiedShapeId, PostgresEntityEvents> events, CancellationToken ct)
    {
        await PostgresEntityAudit.InstallAsync(runtime.DataSource, configured.Values, ct, repairs.Values, events.Values).ConfigureAwait(false);
        streams = events;
        readers = configured;
        recovery = repairs;
    }

    /// <summary>Get the committed timeline reader declared by this entity's runtime.</summary>
    /// <typeparam name="T">Entity state.</typeparam>
    /// <param name="entity">Exact canonical entity.</param>
    /// <returns>The installed reader, scoped to this database.</returns>
    /// <exception cref="ArgumentException">The entity is foreign to this registration.</exception>
    /// <exception cref="InvalidOperationException">The entity has no audit convention.</exception>
    public IEntityAuditReader Audit<T>(DomainEntity<T> entity) where T : notnull
    {
        _ = bindings.Mapping(entity);
        return readers?.GetValueOrDefault(entity.Definition.StateShape.QualifiedId)
            ?? throw new InvalidOperationException("The entity runtime does not declare audit.");
    }

    /// <summary>Enroll a mapped table and its existing rows in a transactional audit convention.</summary>
    /// <typeparam name="T">Mapped entity state.</typeparam>
    /// <param name="convention">Visible fields and summary policy.</param>
    /// <param name="cancellationToken">Cancels installation, rolling back unfinished DDL.</param>
    /// <returns>A reader for this mapping and policy.</returns>
    /// <exception cref="ArgumentException">Entity or fields cannot be bound.</exception>
    /// <exception cref="InvalidOperationException">Capture is missing or incompatible with a previous enrollment.</exception>
    /// <remarks>Run during migration or startup before serving requests. Serializes with source writes.
    /// Supports insert and update with stable identities. Deletes are rejected. Do not truncate or reuse identities.</remarks>
    public async Task<PostgresEntityAudit> InstallAuditAsync<T>(EntityAudit<T> convention,
        CancellationToken cancellationToken = default) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(convention);
        var audit = new PostgresEntityAudit(runtime.DataSource, bindings.Mapping(convention.Entity), convention.Policy);
        await PostgresEntityAudit.InstallAsync(runtime.DataSource, [audit], cancellationToken).ConfigureAwait(false);
        return audit;
    }
}

/// <summary>PostgreSQL capture for one entity. All writers participate through the mapped table.</summary>
public sealed class PostgresEntityAudit : IEntityAuditReader
{
    /// <inheritdoc />
    public AuditWriterCoverage Coverage => AuditWriterCoverage.AllWriters;

    readonly NpgsqlDataSource database;
    readonly string source;
    readonly string history;
    readonly string partition;
    readonly string identity;
    readonly string[] columns;
    readonly string layout;

    internal PostgresEntityAudit(NpgsqlDataSource database, PostgresEntityRepositoryMapping mapping, EntityAuditPolicy policy)
    {
        policy.ValidateBinding(Coverage);
        if (policy.Fields.Length > 100)
            throw new ArgumentException("Select 1–100 direct scalar fields for PostgreSQL audit.", nameof(policy));
        this.database = database;
        Policy = policy;
        var dialect = PostgresSqlDialect.Instance;
        source = mapping.Table.ToSql(dialect);
        var schema = mapping.Table.SchemaName?.Value
            ?? throw new ArgumentException("Audit requires a schema-qualified source.", nameof(mapping));
        history = new SqlQualifiedTable(schema, mapping.Table.TableName.Value + "__audit").ToSql(dialect);
        string Column(string field) => mapping.FieldByName[field].Column.ToSql(dialect);
        partition = Column(mapping.PartitionField);
        identity = Column(mapping.IdentityField);
        columns = policy.Fields.Select(f => Column(f.Field)).ToArray();
        // Snapshot positions are meaningful only within one exact public layout.
        var fields = policy.Fields.Select(f => new { f.Field, f.Name, mapping.FieldByName[f.Field].ScalarType });
        layout = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { source, partition, identity, columns, fields })));
    }

    /// <summary>Visible fields in snapshot order and their rendering policy.</summary>
    public EntityAuditPolicy Policy { get; }

    string Snapshot(string row) =>
        $"jsonb_build_array({string.Join(", ", columns.Select(column => $"{row}.{column}"))})";

    // Identifier quoting and string-literal escaping are separate SQL contexts.
    internal static string Literal(string value) => "E'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";

    string CaptureBody(bool attributed = false) => $"""
        BEGIN
            IF TG_OP = 'DELETE' THEN
                RAISE EXCEPTION 'Audited subjects require stable identities. Use a logical deletion.';
            END IF;
            IF TG_OP = 'UPDATE' THEN
                IF (OLD.{partition}, OLD.{identity}) IS DISTINCT FROM (NEW.{partition}, NEW.{identity}) THEN
                    RAISE EXCEPTION 'An audited identity cannot move';
                END IF;
                IF {Snapshot("OLD")} = {Snapshot("NEW")} THEN RETURN NULL; END IF;
            END IF;
            -- Restored clusters can reuse transaction IDs. Generate one nonce per transaction.
            INSERT INTO {history} (scope, subject, writer, snapshot)
            VALUES (NEW.{partition}, NEW.{identity},
                pg_current_xact_id()::text || '/' || COALESCE(NULLIF(current_setting('cohesive.audit_writer', true), ''),
                    set_config('cohesive.audit_writer', gen_random_uuid()::text, true)),
                {Snapshot("NEW")})
            ON CONFLICT (scope, subject, writer) DO UPDATE SET snapshot = excluded.snapshot{(attributed ? AttributionGuard() : ";")}
            RETURN NULL;
        END;
        """;

    // A single committed change cannot truthfully represent two different actors.
    string AttributionGuard() => $"""

            WHERE {history}.attribution IS NOT DISTINCT FROM excluded.attribution;
            IF NOT FOUND THEN RAISE EXCEPTION 'Conflicting audit actions for one subject'; END IF;
        """;

    internal static async Task InstallAsync(NpgsqlDataSource database, IEnumerable<PostgresEntityAudit> readers,
        CancellationToken ct, IEnumerable<PostgresEntityRecovery>? repairs = null, IEnumerable<PostgresEntityEvents>? streams = null)
    {
        await using var connection = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        // Acquire locks in the same order even when two hosts register their entities differently.
        foreach (var reader in readers.OrderBy(r => r.source, StringComparer.Ordinal))
            await reader.InstallAsync(connection, transaction, ct).ConfigureAwait(false);
        if (repairs is not null)
            foreach (var repair in repairs.OrderBy(r => r.Source, StringComparer.Ordinal))
                await repair.InstallAsync(connection, transaction, ct).ConfigureAwait(false);
        if (streams is not null)
            foreach (var stream in streams.OrderBy(r => r.Source, StringComparer.Ordinal))
                await stream.InstallAsync(transaction, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    internal async Task<bool> ExtendAsync(PostgresEntityAudit prior, IReadOnlyDictionary<string, object?> defaults,
        CancellationToken ct)
    {
        int width = prior.columns.Length;
        if (width >= columns.Length || Policy.IncludeAttribution != prior.Policy.IncludeAttribution ||
            !Policy.Fields.Take(width).Select(f => (f.Field, f.Name)).SequenceEqual(prior.Policy.Fields.Select(f => (f.Field, f.Name))))
            throw new ArgumentException("The prior layout must be an exact prefix with the same attribution policy.");
        var suffix = Policy.Fields.Skip(width).Select(f => defaults.TryGetValue(f.Field, out var value)
            ? JsonSerializer.SerializeToElement(value)
            : throw new ArgumentException($"Missing legacy default for '{f.Field}'.")).ToArray();
        if (defaults.Count != suffix.Length || suffix.Any(x => x.ValueKind is JsonValueKind.Array or JsonValueKind.Object))
            throw new ArgumentException("Supply one scalar default per appended field.");

        await using var connection = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var acquire = new NpgsqlCommand($"LOCK TABLE {source} IN SHARE ROW EXCLUSIVE MODE; SET LOCAL TIME ZONE 'UTC'",
            connection, transaction);
        await acquire.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await using var lookup = new NpgsqlCommand(
            "SELECT obj_description(to_regclass($1), 'pg_class') WHERE to_regclass($1) IS NOT NULL", connection, transaction);
        lookup.Parameters.AddWithValue(history);
        var installed = await lookup.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (installed is null) return false;
        if (Equals(installed, layout))
        {
            await InstallAsync(connection, transaction, ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return false;
        }
        if (!Equals(installed, prior.layout)) throw new InvalidOperationException("Unexpected previous audit layout.");
        // Validate the actual trigger as well as the layout marker before altering history.
        await prior.InstallAsync(connection, transaction, ct).ConfigureAwait(false);
        string tail = string.Join(", ", columns.Skip(width));
        var json = JsonSerializer.Serialize(suffix);
        await using var verify = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT FROM {source} WHERE jsonb_build_array({tail}) IS DISTINCT FROM $1::jsonb)
                OR EXISTS (SELECT FROM {history} WHERE jsonb_array_length(snapshot) <> {width})
            """, connection, transaction);
        verify.Parameters.AddWithValue(json);
        if (await verify.ExecuteScalarAsync(ct).ConfigureAwait(false) is true)
            throw new InvalidOperationException("Audit width or current source fields disagree with the declared upgrade.");
        await using var extend = new NpgsqlCommand($"UPDATE {history} SET snapshot = snapshot || $1::jsonb", connection, transaction);
        extend.Parameters.AddWithValue(json);
        await extend.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await using var replace = new NpgsqlCommand($"""
            CREATE OR REPLACE FUNCTION {history}() RETURNS trigger LANGUAGE plpgsql
                SET search_path = pg_catalog SET timezone = 'UTC' AS {Literal(CaptureBody(Policy.IncludeAttribution))};
            COMMENT ON TABLE {history} IS '{layout}';
            """, connection, transaction);
        await replace.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await InstallAsync(connection, transaction, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    async Task InstallAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        async Task Execute(string text)
        {
            await using var command = new NpgsqlCommand(text, connection, transaction);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // The lock closes the gap between copying existing state and enabling capture.
        await Execute($"LOCK TABLE {source} IN SHARE ROW EXCLUSIVE MODE; SET LOCAL TIME ZONE 'UTC'").ConfigureAwait(false);
        var body = CaptureBody();
        // pg_trigger.tgtype = ROW (1) | INSERT (4) | DELETE (8) | UPDATE (16), AFTER timing.
        await using var lookup = new NpgsqlCommand("""
            SELECT CASE WHEN to_regclass($1) IS NULL THEN 'new'
                WHEN obj_description(to_regclass($1), 'pg_class') = $2 AND EXISTS (
                    SELECT FROM pg_trigger t JOIN pg_proc p ON p.oid = t.tgfoid
                    WHERE t.tgrelid = to_regclass($3) AND t.tgname = 'cohesive_entity_audit'
                      AND t.tgenabled IN ('O','A') AND t.tgtype = 29 AND t.tgqual IS NULL
                      AND t.tgattr = ''::int2vector AND p.prosrc IN ($4, $5)
                ) THEN 'ready' ELSE 'incompatible' END
            """, connection, transaction);
        lookup.Parameters.AddWithValue(history);
        lookup.Parameters.AddWithValue(layout);
        lookup.Parameters.AddWithValue(source);
        lookup.Parameters.AddWithValue(body);
        var attributedBody = CaptureBody(attributed: true);
        lookup.Parameters.AddWithValue(Policy.IncludeAttribution ? attributedBody : body);
        switch (await lookup.ExecuteScalarAsync(ct).ConfigureAwait(false))
        {
            case "new":
                await Execute($"""
                    CREATE TABLE {history} (
                        position bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                        scope text COLLATE "C" NOT NULL, subject text COLLATE "C" NOT NULL,
                        writer text, snapshot jsonb NOT NULL, UNIQUE(scope, subject, writer));
                    COMMENT ON TABLE {history} IS '{layout}';
                    CREATE INDEX ON {history} (scope, subject, position);
                    INSERT INTO {history} (scope, subject, snapshot)
                        SELECT s.{partition}, s.{identity}, {Snapshot("s")} FROM {source} s;
                    CREATE FUNCTION {history}() RETURNS trigger LANGUAGE plpgsql
                        SET search_path = pg_catalog SET timezone = 'UTC' AS {Literal(body)};
                    CREATE TRIGGER cohesive_entity_audit AFTER INSERT OR UPDATE OR DELETE ON {source}
                        FOR EACH ROW EXECUTE FUNCTION {history}();
                    """).ConfigureAwait(false);
                break;
            case "ready":
                break;
            default:
                throw new InvalidOperationException($"Incompatible audit layout or trigger on {source}. Migrate explicitly.");
        }
        if (Policy.IncludeAttribution)
        {
            // Add the nullable column first. A default during ADD would incorrectly label old snapshots.
            await Execute($"""
                ALTER TABLE {history} ADD COLUMN IF NOT EXISTS attribution jsonb;
                ALTER TABLE {history} ALTER COLUMN attribution SET DEFAULT
                    NULLIF(current_setting('cohesive.audit_action', true), '')::jsonb;
                CREATE OR REPLACE FUNCTION {history}() RETURNS trigger LANGUAGE plpgsql
                    SET search_path = pg_catalog SET timezone = 'UTC' AS {Literal(attributedBody)};
                """).ConfigureAwait(false);
        }
    }

    /// <summary>Read one subject's complete visible history within a trusted partition.</summary>
    /// <param name="partitionKey">Authorized scope supplied by the host.</param>
    /// <param name="id">Mapped subject identity.</param>
    /// <param name="maximumSnapshots">Maximum stored snapshots including the opening state and net no-ops.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Timeline in per-subject write order, or null when absent.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Invalid snapshot limit.</exception>
    /// <exception cref="InvalidOperationException">The history exceeds the bound. Partial results are never returned.</exception>
    public async Task<EntityTimeline?> ReadAsync(string partitionKey, string id, int maximumSnapshots = 1000,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partitionKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSnapshots);
        var projection = Policy.IncludeAttribution ? "snapshot, attribution" : "snapshot";
        await using var command = database.CreateCommand($"""
            SELECT {projection} FROM {history} WHERE scope = $1 AND subject = $2 ORDER BY position LIMIT $3
            """);
        command.Parameters.AddWithValue(partitionKey);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue((long)maximumSnapshots + 1);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<AuditSnapshot> snapshots = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (snapshots.Count == maximumSnapshots)
                throw new InvalidOperationException("Audit snapshot limit exceeded.");
            var action = Policy.IncludeAttribution && !reader.IsDBNull(1)
                ? JsonSerializer.Deserialize<AuditAttribution>(reader.GetString(1)) : null;
            snapshots.Add(new(reader.GetFieldValue<JsonElement>(0), action));
        }
        return Policy.ProjectSnapshots(id, snapshots);
    }
}
