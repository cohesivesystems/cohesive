using System.Text;
using System.Text.Json.Serialization;
using Cohesive.Model;
using Cohesive.Model.Expressions;
using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Storage;
using Cohesive.Transitions.Model;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>The retained stream is incomplete or cannot be interpreted under this registration.</summary>
public sealed class EntityStreamIntegrityException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

// The replacement-history attachment uses the latest action as its checkpoint. Here only position
// one is a snapshot. A bounded full fold is required even on the optimistic append path.
internal sealed partial class PostgresEntityEvents : PostgresEntityHistoryStorage, IEntityRecovery
{
    readonly PostgresEntityRepository projection;
    readonly EntityEventPolicy policy;
    readonly PostgresEntityRepositoryMapping mapping;
    readonly bool audited, attributed;
    readonly string stream;
    internal string Source { get; }
    readonly string scope;
    readonly string subject;
    const int MaxEvents = 10_000, MaxBytes = 16 * 1024 * 1024;

    internal PostgresEntityEvents(PostgresNpgsqlRuntimeBinding runtime, EntityDefinition entity,
        PostgresEntityRepositoryMapping mapping, EntityEventPolicy policy, EntityAuditPolicy? audit)
        : base(runtime.DataSource, EntityStateAuthority.Events, mapping.Table.ToSql(PostgresSqlDialect.Instance))
    {
        this.mapping = mapping;
        this.policy = policy;
        audited = audit is not null;
        attributed = audit?.IncludeAttribution == true;
        projection = new(entity, runtime, mapping);
        Source = LockNamespace;
        var schema = mapping.Table.SchemaName?.Value ?? throw new ArgumentException("Event storage requires a schema.");
        var name = mapping.Table.TableName.Value + "__events";
        if (Encoding.UTF8.GetByteCount(name) > 63) throw new ArgumentException("Event table name is too long.");
        var dialect = PostgresSqlDialect.Instance;
        stream = new SqlQualifiedTable(schema, name).ToSql(dialect);
        scope = mapping.FieldByName[mapping.PartitionField].Column.ToSql(dialect);
        subject = mapping.FieldByName[mapping.IdentityField].Column.ToSql(dialect);
    }

    string Guard => $"""
        BEGIN
            IF TG_LEVEL = 'STATEMENT' THEN RAISE EXCEPTION 'Entity events are append-only'; END IF;
            IF TG_OP = 'DELETE' OR NOT EXISTS (SELECT FROM {stream}
                WHERE scope=NEW.{scope} AND subject=NEW.{subject}
                AND xmin=pg_current_xact_id()::xid) THEN
                RAISE EXCEPTION 'Write through the event repository';
            END IF;
            RETURN NEW;
        END;
        """;

    static async Task Execute(NpgsqlTransaction tx, string text, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(text, tx.Connection, tx);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    async Task<bool> Installed(NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand("""
            SELECT CASE WHEN to_regclass($1) IS NULL THEN 'new'
              WHEN EXISTS (SELECT FROM pg_trigger t JOIN pg_proc p ON t.tgfoid=p.oid
                WHERE tgrelid=to_regclass($2) AND tgname='cohesive_project_event'
                  AND tgenabled='O' AND tgtype=29 AND tgqual IS NULL AND tgattr=''::int2vector AND p.prosrc=$3)
              AND EXISTS (SELECT FROM pg_trigger t JOIN pg_proc p ON t.tgfoid=p.oid
                WHERE tgrelid=to_regclass($1) AND tgname='cohesive_immutable_event'
                  AND tgenabled='O' AND tgtype=58 AND tgqual IS NULL AND p.prosrc=$3)
              THEN 'ready' ELSE 'incompatible' END
            """, tx.Connection, tx);
        check.Parameters.AddWithValue(stream);
        check.Parameters.AddWithValue(Source);
        check.Parameters.AddWithValue(Guard);
        return await check.ExecuteScalarAsync(ct).ConfigureAwait(false) switch
        {
            "ready" => true, "new" => false,
            _ => throw new InvalidOperationException($"Incompatible event installation on {Source}.")
        };
    }

    // No default or backfill. A historical command cannot acquire an identity at migration.
    async Task InstallCorrelationAsync(NpgsqlTransaction tx, CancellationToken ct)
    {
        if (!attributed) return;
        await using var check = new NpgsqlCommand("""
            SELECT atttypid='uuid'::regtype AND NOT atthasdef AND NOT attnotnull
            FROM pg_attribute WHERE attrelid=to_regclass($1) AND attname='change_id' AND NOT attisdropped
            """, tx.Connection, tx);
        check.Parameters.AddWithValue(stream);
        var valid = await check.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (valid is false) throw new InvalidOperationException("Invalid event correlation column.");
        if (valid is null)
            await Execute(tx, $"""
                ALTER TABLE {stream} ADD COLUMN change_id uuid;
                CREATE INDEX ON {stream} (scope,subject,change_id) WHERE change_id IS NOT NULL;
                """, ct).ConfigureAwait(false);
    }

    internal async Task InstallAsync(NpgsqlTransaction tx, CancellationToken ct)
    {
        await Execute(tx, $"LOCK TABLE {Source} IN SHARE ROW EXCLUSIVE MODE", ct).ConfigureAwait(false);
        if (await Installed(tx, ct).ConfigureAwait(false))
        {
            // Two statements preserve unknown dates on pre-upgrade events. Never stamp them with migration time.
            await using var column = new NpgsqlCommand("""
                SELECT atttypid='timestamptz'::regtype AND atthasdef FROM pg_attribute
                WHERE attrelid=to_regclass($1) AND attname='occurred_at' AND NOT attisdropped
                """, tx.Connection, tx);
            column.Parameters.AddWithValue(stream);
            var dated = await column.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (dated is null)
                await Execute(tx, $"""
                    ALTER TABLE {stream} ADD COLUMN occurred_at timestamptz;
                    ALTER TABLE {stream} ALTER COLUMN occurred_at SET DEFAULT statement_timestamp();
                    """, ct).ConfigureAwait(false);
            else if (dated is not true)
                throw new InvalidOperationException("Invalid event occurrence column.");
            await InstallCorrelationAsync(tx, ct).ConfigureAwait(false);
            return;
        }
        await Execute(tx, $"""
            CREATE TABLE {stream} (
                scope text COLLATE "C" NOT NULL, subject text COLLATE "C" NOT NULL,
                position bigint NOT NULL CHECK(position BETWEEN 1 AND {MaxEvents}),
                body bytea NOT NULL, digest text NOT NULL, occurred_at timestamptz DEFAULT statement_timestamp(),
                PRIMARY KEY(scope,subject,position));
            CREATE FUNCTION {stream}() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog
                AS {PostgresEntityAudit.Literal(Guard)};
            CREATE TRIGGER cohesive_project_event AFTER INSERT OR UPDATE OR DELETE ON {Source}
                FOR EACH ROW EXECUTE FUNCTION {stream}();
            CREATE TRIGGER cohesive_immutable_event BEFORE UPDATE OR DELETE OR TRUNCATE ON {stream}
                FOR EACH STATEMENT EXECUTE FUNCTION {stream}();
            """, ct).ConfigureAwait(false);
        await InstallCorrelationAsync(tx, ct).ConfigureAwait(false);
        var dialect = PostgresSqlDialect.Instance;
        var fields = string.Join(",", mapping.Fields.Select(f => f.Column.ToSql(dialect)));
        // A cursor bounds enrollment memory while the migration owns the table.
        await Execute(tx, $"DECLARE cohesive_enroll_entities NO SCROLL CURSOR FOR SELECT {fields},{mapping.VersionColumn.ToSql(dialect)},xmin FROM {Source}", ct)
            .ConfigureAwait(false);
        while (true)
        {
            List<EntitySnapshot> batch = [];
            await using var fetch = new NpgsqlCommand("FETCH 128 FROM cohesive_enroll_entities", tx.Connection, tx);
            await using (var rows = await fetch.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await rows.ReadAsync(ct).ConfigureAwait(false)) batch.Add(projection.ReadSnapshot(rows, null));
            if (batch.Count == 0) break;
            foreach (var row in batch)
                await AppendAsync(tx, projection.EntityType, row.PartitionKey, row.Entity.EntityId.Value, new(1, row.Entity), ct)
                    .ConfigureAwait(false);
        }
        await Execute(tx, "CLOSE cohesive_enroll_entities", ct).ConfigureAwait(false);
    }

    // Include the subject in every envelope so moving a valid action to another stream fails closed.
    sealed record Envelope(int Format, string Entity, string Partition, string Id, EntityStreamEntry Action)
    {
        // Cover the lookup key with the existing digest. Actor and source stay in the authorized audit.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Guid? ChangeId { get; init; }
    }

    public override async Task<EntityStateAction?> ReadAsync(EntityDefinition definition, NpgsqlTransaction transaction,
        string entityType, string partition, string id, string partitionField, bool latestOnly, CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand(ReplaySql, transaction.Connection, transaction);
        return await ReplayAsync(read, entityType, partition, id, null, cancellationToken).ConfigureAwait(false);
    }

    string ReplaySql => $"SELECT position,body,digest FROM {stream} WHERE scope=$1 AND subject=$2 ORDER BY position";

    internal async Task<IReadOnlyList<EventProjectionPoint>> ProjectAsync(NpgsqlDataSource db, string partition,
        string id, ExprDifferential plan, int maximumRows, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        await using var read = db.CreateCommand(ReplaySql + " LIMIT $3");
        List<EventProjectionPoint> points = [];
        DifferentialState? expression = null;
        await ReplayAsync(read, EntityType, partition, id, Observe, cancellationToken, maximumRows).ConfigureAwait(false);
        return points;

        void Observe(EntityStateAction action, ObservationChange? change)
        {
            var snapshot = action.State.Observation.Value;
            if (expression is null)
            {
                expression = plan.Initialize(snapshot);
                points.Add(new(action.Position, action.State.Version, expression.Value, new ObservationChange.Replace(expression.Value)));
                return;
            }
            var update = expression.ApplyValidated(change!, snapshot);
            expression = update.State;
            points.Add(new(action.Position, action.State.Version, expression.Value, update.Change));
        }
    }

    async Task<EntityStateAction?> ReplayAsync(NpgsqlCommand read, string entityType, string partition, string id,
        Action<EntityStateAction, ObservationChange?>? observe, CancellationToken cancellationToken, int? maximumRows = null)
    {
        read.Parameters.AddWithValue(partition);
        read.Parameters.AddWithValue(id);
        if (maximumRows.HasValue)
            read.Parameters.AddWithValue(1L + maximumRows.Value);
        EntityStateAction? current = null;
        var budget = MaxBytes;
        await using var rows = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (maximumRows.HasValue && current?.Position >= maximumRows.Value)
                throw new InvalidOperationException("Event projection row budget exceeded.");
            var bytes = rows.GetFieldValue<byte[]>(1);
            if ((budget -= bytes.Length) < 0)
                throw new EntityStreamIntegrityException("Exceeded entity event replay bound.");
            var entry = Decode(bytes, rows.GetString(2), entityType, partition, id, rows.GetInt64(0));
            ObservationChange? change = null;
            try
            {
                if (observe is not null && current is not null)
                    (current, change) = policy.ApplyWithChange(current, entry);
                else
                    current = policy.Apply(current, entry);
                if (current.State.EntityId.Value != id || projection.GetPartitionKey(current.State) != partition
                    || current.State.Observation.GetField(mapping.IdentityField).GetRequiredString() != id)
                    throw new InvalidOperationException("Reconstituted state changed identity.");
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or JsonException or OverflowException)
            {
                throw new EntityStreamIntegrityException("Cannot reconstitute entity event stream.", error);
            }
            // Projection errors belong to the selected expression, not stream integrity.
            observe?.Invoke(current, change);
        }
        return current;
    }

    public override Task AppendAsync(NpgsqlTransaction transaction, string entityType, string partition,
        string id, EntityStateAction action, CancellationToken cancellationToken) =>
        action.Position == 1 ? AppendDecision(transaction, partition, id, null, new(action.State), null, cancellationToken)
            : throw new InvalidOperationException("A replacement cannot be appended after enrollment.");

    internal Task AppendDecision(NpgsqlTransaction tx, string partition, string id, EntityStateAction? previous,
        EntityWriteRequest write, OperationContext context) =>
        AppendDecision(tx, partition, id, previous, write,
            attributed ? context.GetAuditAttribution()?.ChangeId : null, context.CancellationToken);

    async Task AppendDecision(NpgsqlTransaction tx, string partition, string id, EntityStateAction? previous,
        EntityWriteRequest write, Guid? changeId, CancellationToken ct)
    {
        var entry = policy.Prepare(previous, write);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, projection.EntityType, partition, id, entry) { ChangeId = changeId },
            EntityStorageJson.Options);
        var column = changeId.HasValue ? ",change_id" : "";
        var parameter = changeId.HasValue ? ",$6" : "";
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO {stream} (scope,subject,position,body,digest{column}) SELECT $1,$2,$3,$4,$5{parameter}
            WHERE $3::bigint <= {MaxEvents} AND
              (SELECT coalesce(sum(octet_length(body)),0) FROM {stream} WHERE scope=$1 AND subject=$2)
              + octet_length($4::bytea) <= {MaxBytes}
            """, tx.Connection, tx);
        insert.Parameters.AddWithValue(partition);
        insert.Parameters.AddWithValue(id);
        insert.Parameters.AddWithValue(entry.Position);
        insert.Parameters.AddWithValue(bytes);
        insert.Parameters.AddWithValue(EntityStorageJson.Hash(bytes));
        if (changeId is { } key) insert.Parameters.AddWithValue(key);
        if (await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Event exceeds the bounded replay budget.");
    }

    public async Task<int> RestoreAsync(string partition, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentNullException.ThrowIfNull(ids);
        var keys = ids.ToArray();
        if (keys.Length == 0 || keys.Length > mapping.MaximumBatchItems || keys.Any(string.IsNullOrWhiteSpace)
            || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            throw new ArgumentException("Expected distinct subjects within the mapped batch limit.", nameof(ids));
        var ct = cancellationToken;
        await using var connection = await DataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await Execute(tx, $"LOCK TABLE {Source} IN ACCESS EXCLUSIVE MODE; LOCK TABLE {stream} IN SHARE MODE", ct)
            .ConfigureAwait(false);
        if (!await Installed(tx, ct).ConfigureAwait(false)) throw new InvalidOperationException("Missing event store.");
        List<EntityObservationSnapshot> missing = [];
        foreach (var id in keys)
        {
            var head = await ReadAsync(projection.EntityDefinition, tx, projection.EntityType, partition, id,
                mapping.PartitionField, false, ct).ConfigureAwait(false)
                ?? throw new EntityStreamIntegrityException("Missing opening.");
            var row = await projection.LockLocalRow(tx, partition, id, ct).ConfigureAwait(false);
            if (row is null) missing.Add(head.State);
            else if (row.Entity != head.State) throw new InvalidOperationException("Divergent projection.");
        }
        if (missing.Count == 0) return 0;
        string Triggers(string mode) => $"ALTER TABLE {Source} {mode} TRIGGER cohesive_project_event;"
            + (audited ? $"ALTER TABLE {Source} {mode} TRIGGER cohesive_entity_audit;" : "");
        await Execute(tx, Triggers("DISABLE"), ct).ConfigureAwait(false);
        var context = OperationContext.Create(cancellationToken: ct);
        foreach (var state in missing)
            await projection.InsertProjection(context, tx, state).ConfigureAwait(false);
        await Execute(tx, Triggers("ENABLE"), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return missing.Count;
    }
}
