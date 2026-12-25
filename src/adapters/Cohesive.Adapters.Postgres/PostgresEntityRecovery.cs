using System.Text;
using Cohesive.Adapters.Sql;
using Cohesive.Storage;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

// A private replacement stream per table. Capture at the native write boundary so
// local transitions, receipt-backed writes and direct statements cannot diverge.
internal sealed class PostgresEntityRecovery : IEntityRecovery
{
    readonly NpgsqlDataSource database;
    readonly string stream;
    readonly string partitionColumn;
    readonly string identity;
    readonly bool audited;
    readonly int maximum;
    internal string Source { get; }

    internal PostgresEntityRecovery(NpgsqlDataSource database, PostgresEntityRepositoryMapping mapping, bool audited)
    {
        var dialect = PostgresSqlDialect.Instance;
        this.database = database;
        this.audited = audited;
        maximum = mapping.MaximumBatchItems;
        Source = mapping.Table.ToSql(dialect);
        var schema = mapping.Table.SchemaName?.Value ?? throw new ArgumentException("Recovery requires a schema.");
        var name = mapping.Table.TableName.Value + "__recovery";
        if (Encoding.UTF8.GetByteCount(name) > 63)
            throw new ArgumentException("Recovery table name exceeds the PostgreSQL identifier limit.");
        stream = new SqlQualifiedTable(schema, name).ToSql(dialect);
        partitionColumn = mapping.FieldByName[mapping.PartitionField].Column.ToSql(dialect);
        identity = mapping.FieldByName[mapping.IdentityField].Column.ToSql(dialect);
    }

    string Capture => $"""
        DECLARE head {stream}%ROWTYPE;
        BEGIN
            IF TG_LEVEL = 'STATEMENT' THEN RAISE EXCEPTION 'Entity recovery stream is append-only'; END IF;
            IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'Recoverable entities require stable identities'; END IF;
            IF TG_OP = 'INSERT' THEN
                INSERT INTO {stream} VALUES (NEW.{partitionColumn}, NEW.{identity}, 1, to_jsonb(NEW));
                RETURN NULL;
            END IF;
            SELECT * INTO head FROM {stream}
              WHERE scope = OLD.{partitionColumn} AND subject = OLD.{identity} ORDER BY position DESC LIMIT 1;
            IF (NEW.{partitionColumn}, NEW.{identity}) IS DISTINCT FROM (OLD.{partitionColumn}, OLD.{identity})
                OR head.image IS DISTINCT FROM to_jsonb(OLD) THEN
                RAISE EXCEPTION 'Stale entity projection';
            END IF;
            IF head.image IS DISTINCT FROM to_jsonb(NEW) THEN
                INSERT INTO {stream} VALUES (NEW.{partitionColumn}, NEW.{identity}, head.position + 1, to_jsonb(NEW));
            END IF;
            RETURN NULL;
        END;
        """;

    internal async Task InstallAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await Execute(transaction, $"LOCK TABLE {Source} IN SHARE ROW EXCLUSIVE MODE; SET LOCAL TIME ZONE 'UTC'", ct).ConfigureAwait(false);
        await using var inspect = new NpgsqlCommand("""
            SELECT CASE WHEN to_regclass($1) IS NULL THEN 'new'
              WHEN EXISTS (SELECT FROM pg_trigger t JOIN pg_proc p ON t.tgfoid=p.oid
                WHERE tgrelid=to_regclass($2) AND tgname='cohesive_entity_recovery'
                  AND tgenabled='O' AND tgtype=29 AND tgqual IS NULL AND tgattr=''::int2vector AND p.prosrc=$3)
              AND EXISTS (SELECT FROM pg_trigger t JOIN pg_proc p ON t.tgfoid=p.oid
                WHERE tgrelid=to_regclass($1) AND tgname='cohesive_recovery_immutable'
                  AND tgenabled='O' AND tgtype=58 AND tgqual IS NULL AND tgattr=''::int2vector AND p.prosrc=$3)
              THEN 'ready' ELSE 'incompatible' END
            """, connection, transaction);
        inspect.Parameters.AddWithValue(stream);
        inspect.Parameters.AddWithValue(Source);
        inspect.Parameters.AddWithValue(Capture);
        switch (await inspect.ExecuteScalarAsync(ct).ConfigureAwait(false))
        {
            case "ready": return;
            case "new": break;
            default: throw new InvalidOperationException($"Incompatible recovery installation on {Source}.");
        }
        await Execute(transaction, $"""
            CREATE TABLE {stream} (
                scope text COLLATE "C" NOT NULL, subject text COLLATE "C" NOT NULL,
                position bigint NOT NULL CHECK (position>0), image jsonb NOT NULL,
                PRIMARY KEY(scope,subject,position));
            INSERT INTO {stream} SELECT s.{partitionColumn}, s.{identity}, 1, to_jsonb(s) FROM {Source} s;
            CREATE FUNCTION {stream}() RETURNS trigger LANGUAGE plpgsql
                SET search_path=pg_catalog SET timezone='UTC' AS {PostgresEntityAudit.Literal(Capture)};
            CREATE TRIGGER cohesive_entity_recovery AFTER INSERT OR UPDATE OR DELETE ON {Source}
                FOR EACH ROW EXECUTE FUNCTION {stream}();
            CREATE TRIGGER cohesive_recovery_immutable BEFORE UPDATE OR DELETE OR TRUNCATE ON {stream}
                FOR EACH STATEMENT EXECUTE FUNCTION {stream}();
            """, ct).ConfigureAwait(false);
    }

    public async Task<int> RestoreAsync(string partition, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentNullException.ThrowIfNull(ids);
        var keys = ids.ToArray();
        if (keys.Length == 0 || keys.Length > maximum || keys.Any(string.IsNullOrWhiteSpace)
            || keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            throw new ArgumentException("Expected distinct subjects within the mapped batch limit.", nameof(ids));
        var ct = cancellationToken;
        await using var connection = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await Execute(tx, $"LOCK TABLE {Source} IN ACCESS EXCLUSIVE MODE; LOCK TABLE {stream} IN SHARE MODE; SET LOCAL TIME ZONE 'UTC'", ct).ConfigureAwait(false);
        await InstallAsync(connection, tx, ct).ConfigureAwait(false);
        await using var audit = new NpgsqlCommand("""
            SELECT tgenabled::text FROM pg_trigger WHERE tgrelid=to_regclass($1) AND tgname='cohesive_entity_audit'
            """, connection, tx);
        audit.Parameters.AddWithValue(Source);
        if (!Equals(await audit.ExecuteScalarAsync(ct).ConfigureAwait(false), audited ? "O" : null))
            throw new InvalidOperationException("Audit capture differs from the bound recovery policy.");
        // Positive, unique positions imply contiguity iff max(position) equals count.
        await using var check = new NpgsqlCommand($"""
            SELECT count(*), count(*) FILTER (WHERE o.{identity} IS NULL)
            FROM unnest($2::text[]) k(id)
            CROSS JOIN LATERAL (
                SELECT position, image, count(*) OVER () AS total FROM {stream}
                WHERE scope=$1 AND subject=k.id ORDER BY position DESC LIMIT 1) h
            LEFT JOIN {Source} o ON o.{partitionColumn}=$1 AND o.{identity}=k.id
            CROSS JOIN LATERAL jsonb_populate_record(NULL::{Source},h.image) r
            WHERE h.position=h.total AND r.{partitionColumn}=$1 AND r.{identity}=k.id
                AND to_jsonb(r)=h.image AND (o.{identity} IS NULL OR to_jsonb(o)=h.image)
            """, connection, tx);
        check.Parameters.AddWithValue(partition);
        check.Parameters.AddWithValue(keys);
        int missing;
        await using (var rows = await check.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            await rows.ReadAsync(ct).ConfigureAwait(false);
            if (rows.GetInt64(0) != keys.Length)
                throw new InvalidOperationException("Incomplete recovery stream or divergent entity projection.");
            missing = checked((int)rows.GetInt64(1));
        }
        if (missing == 0) return 0;
        // Transactional DDL. Never bypass foreign keys or unrelated user triggers.
        string Triggers(string operation) => $"ALTER TABLE {Source} {operation} TRIGGER cohesive_entity_recovery;"
            + (audited ? $"ALTER TABLE {Source} {operation} TRIGGER cohesive_entity_audit;" : "");
        await Execute(tx, Triggers("DISABLE"), ct).ConfigureAwait(false);
        await using var restore = new NpgsqlCommand($"""
            INSERT INTO {Source}
            SELECT r.* FROM unnest($2::text[]) k(id)
            CROSS JOIN LATERAL (SELECT image FROM {stream} WHERE scope=$1 AND subject=k.id
                ORDER BY position DESC LIMIT 1) h
            CROSS JOIN LATERAL jsonb_populate_record(NULL::{Source}, h.image) r
            WHERE NOT EXISTS (SELECT FROM {Source} o WHERE o.{partitionColumn}=$1 AND o.{identity}=k.id)
            """, connection, tx);
        restore.Parameters.AddWithValue(partition);
        restore.Parameters.AddWithValue(keys);
        if (await restore.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != missing)
            throw new InvalidOperationException("Incomplete projection repair.");
        await Execute(tx, Triggers("ENABLE"), ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return missing;
    }

    static async Task Execute(NpgsqlTransaction transaction, string sql, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
