using System.Globalization;
using System.Text;
using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Storage;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceRegistration
{
    /// <summary>Install transactional maintenance and fold existing events before returning a typed reader.</summary>
    /// <remarks>The optional day applies only to pre-timestamp facts. One target owns all partitions separately.</remarks>
    public async Task<PostgresDailyEventTotals> MaterializeAsync<TEntity, TFact>(
        DailyEventSum<TEntity, TFact> sum, string name, DateOnly? undatedDay = null,
        CancellationToken cancellationToken = default) where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(sum);
        var target = new PostgresDailyEventTotals(runtime.DataSource, StreamFor(sum.Source),
            sum.Source.Revisions, sum.Field, sum.Query.CompilationRequest.DefinitionDocument.DefinitionFingerprint.Value,
            name, undatedDay);
        await target.InstallAsync(cancellationToken).ConfigureAwait(false);
        return target;
    }
}

/// <summary>Partitioned, transactionally updated UTC totals over one versioned event source.</summary>
public sealed class PostgresDailyEventTotals
{
    readonly NpgsqlDataSource database;
    readonly string stream, totals, applied, status, trigger, maintain, measure;
    readonly string measureBody, triggerBody, owner;

    internal PostgresDailyEventTotals(NpgsqlDataSource database, PostgresEntityEvents events,
        IReadOnlyList<EventRevisionProjection> revisions, string field, string aggregateFingerprint, string name, DateOnly? undatedDay)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (Encoding.UTF8.GetByteCount(name + "__applied") > 63)
            throw new ArgumentException("Event materialization name is too long.", nameof(name));
        string ObjectName(string suffix) =>
            new SqlQualifiedTable(events.Schema, name + suffix).ToSql(PostgresSqlDialect.Instance);
        this.database = database;
        stream = events.Stream;
        totals = ObjectName("");
        applied = ObjectName("__applied");
        status = ObjectName("__status");
        measure = ObjectName("__measure");
        maintain = ObjectName("__append");
        trigger = PostgresSqlDialect.Identifier(name + "__append").ToSql(PostgresSqlDialect.Instance);
        var day = undatedDay?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var fallback = day is null ? "NULL::date" : $"DATE '{day}'";
        var source = revisions[0].Source;
        var evolution = JsonSerializer.Serialize(source.Evolution, EntityStorageJson.Options);
        var contract = JsonSerializer.Serialize(source.Payload, EntityStorageJson.Options);
        // The event codec is private to this adapter. Compare the complete reference, including
        // the fingerprint. No host delegate, command input or guessed change predicate is needed.
        var selection = $"""
            IF action->'reducer' IS DISTINCT FROM {Literal(evolution)}::jsonb THEN RETURN; END IF;
                item := action->'fact'->'value'->'$value'->{Literal(field)};
                IF action->'fact'->'contract' IS DISTINCT FROM {Literal(contract)}::jsonb
                   OR
            """;
        if (revisions.Count > 1)
        {
            // Match each exact contract before using its historical constant. Keep
            // the single-revision function text stable for installed targets.
            var branches = new StringBuilder();
            foreach (var revision in revisions.OrderBy(r => r.Source.Evolution.RevisionId.Value, StringComparer.Ordinal))
            {
                var key = Literal(JsonSerializer.Serialize(revision.Source.Evolution, EntityStorageJson.Options));
                var schema = Literal(JsonSerializer.Serialize(revision.Source.Payload, EntityStorageJson.Options));
                var item = revision.Defaults.TryGetValue(field, out var value)
                    ? Literal(JsonSerializer.Serialize(value, EntityStorageJson.Options)) + "::jsonb"
                    : $"action->'fact'->'value'->'$value'->{Literal(field)}";
                branches.AppendLine($"WHEN action->'reducer' = {key}::jsonb THEN")
                    .AppendLine($"IF action->'fact'->'contract' IS DISTINCT FROM {schema}::jsonb THEN RAISE EXCEPTION 'Invalid event contract'; END IF;")
                    .AppendLine($"item := {item};");
            }
            selection = $"CASE\n{branches}ELSE RETURN; END CASE;\n    IF";
        }
        measureBody = $"""
            DECLARE doc jsonb; action jsonb; item jsonb;
            BEGIN
                IF encode(sha256(e.body),'hex') IS DISTINCT FROM e.digest THEN
                    RAISE EXCEPTION 'Invalid entity event digest';
                END IF;
                doc := convert_from(e.body,'UTF8')::jsonb;
                action := doc->'action';
                IF (doc->>'format') IS DISTINCT FROM '1' OR doc->>'entity' IS DISTINCT FROM {Literal(events.EntityType)}
                   OR doc->>'partition' IS DISTINCT FROM e.scope OR doc->>'id' IS DISTINCT FROM e.subject
                   OR (action->>'position')::bigint IS DISTINCT FROM e.position THEN
                    RAISE EXCEPTION 'Invalid event identity';
                END IF;
                {selection} action->'fact'->>'state' IS DISTINCT FROM 'concrete'
                   OR item->>'$kind' IS DISTINCT FROM 'int64' OR item->>'$value' IS NULL THEN
                    RAISE EXCEPTION 'Invalid event measure';
                END IF;
                day := coalesce((e.occurred_at AT TIME ZONE 'UTC')::date, {fallback});
                IF day IS NULL THEN RAISE EXCEPTION 'An undated event requires a certified day'; END IF;
                amount := (item->>'$value')::bigint;
                RETURN NEXT;
            END;
            """;
        triggerBody = $"BEGIN {Apply("WHERE e.scope=NEW.scope AND e.subject=NEW.subject AND e.position=NEW.position")} RETURN NULL; END;";
        owner = "cohesive.dailyEventSum/v1/" + EntityStorageJson.Hash(Encoding.UTF8.GetBytes(aggregateFingerprint + measureBody + triggerBody));
    }

    static string Literal(string value) => PostgresEntityAudit.Literal(value);

    // Only the winning insert contributes. Group before the upsert so many historical facts
    // for the same bucket update one row, in a deterministic order across concurrent scans.
    string Apply(string filter) => $"""
        WITH accepted AS (
            INSERT INTO {applied} (scope,subject,position,day,amount)
            SELECT e.scope,e.subject,e.position,m.day,m.amount FROM {stream} e
            CROSS JOIN LATERAL {measure}(e) m {filter}
            ON CONFLICT DO NOTHING RETURNING scope,day,amount
        )
        INSERT INTO {totals} AS t SELECT scope,day,sum(amount)::bigint FROM accepted
        GROUP BY scope,day ORDER BY scope,day
        ON CONFLICT (scope,day) DO UPDATE SET total=t.total+excluded.total;
        """;

    // Missing interior positions make a rebuild unsafe. A missing suffix requires independent evidence.
    string Backfill
    {
        get
        {
            var check = $"""
                BEGIN
                    IF EXISTS (SELECT FROM {stream} GROUP BY scope,subject HAVING count(*) <> max(position))
                        THEN RAISE EXCEPTION 'Incomplete entity event stream'; END IF;
                END;
                """;
            return $"DO {Literal(check)}; {Apply("")}";
        }
    }

    internal async Task InstallAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await Run(tx, $"LOCK TABLE {stream} IN SHARE ROW EXCLUSIVE MODE", ct).ConfigureAwait(false);
        await using var check = new NpgsqlCommand("""
            SELECT CASE WHEN to_regclass($1) IS NULL THEN 'new'
              WHEN obj_description(to_regclass($1),'pg_class')=$2 AND to_regclass($3) IS NOT NULL
                 AND to_regclass($4) IS NOT NULL AND EXISTS (
                    SELECT FROM pg_trigger t JOIN pg_proc p ON t.tgfoid=p.oid
                    WHERE tgrelid=to_regclass($5) AND p.oid=to_regprocedure($6)
                    AND tgtype=5 AND tgenabled='O' AND tgqual IS NULL AND p.prosrc=$7)
                 AND (SELECT prosrc FROM pg_proc WHERE oid=to_regprocedure($8))=$9
              THEN 'ready' ELSE 'incompatible' END
            """, connection, tx);
        foreach (var value in new[] { totals, owner, applied, status, stream, maintain + "()", triggerBody,
                     $"{measure}({stream})", measureBody })
            check.Parameters.AddWithValue(value);
        switch (await check.ExecuteScalarAsync(ct).ConfigureAwait(false))
        {
            case "new":
                await Run(tx, $"""
                    CREATE TABLE {totals} (scope text COLLATE "C", day date, total bigint NOT NULL, PRIMARY KEY(scope,day));
                    COMMENT ON TABLE {totals} IS {Literal(owner)};
                    CREATE TABLE {applied} (scope text COLLATE "C",subject text COLLATE "C",position bigint,
                        day date NOT NULL, amount bigint NOT NULL, PRIMARY KEY(scope,subject,position));
                    CREATE TABLE {status} (singleton bool PRIMARY KEY CHECK(singleton), ready bool NOT NULL);
                    INSERT INTO {status} VALUES(true,false);
                    CREATE FUNCTION {measure}(e {stream}) RETURNS TABLE(day date,amount bigint)
                        LANGUAGE plpgsql SET search_path=pg_catalog AS {Literal(measureBody)};
                    CREATE FUNCTION {maintain}() RETURNS trigger LANGUAGE plpgsql SET search_path=pg_catalog AS {Literal(triggerBody)};
                    CREATE TRIGGER {trigger} AFTER INSERT ON {stream} FOR EACH ROW EXECUTE FUNCTION {maintain}();
                    {Backfill}
                    UPDATE {status} SET ready=true;
                    """, ct).ConfigureAwait(false);
                break;
            case "ready":
                break;
            default:
                throw new InvalidOperationException($"Incompatible event materialization at {totals}.");
        }
        await tx.CommitAsync(ct).ConfigureAwait(false);
        // A crash between clearing and scanning leaves the durable flag down. Live capture
        // remains enabled throughout. Resume outside the source lock on the next bind.
        await using var ready = database.CreateCommand($"SELECT ready FROM {status}");
        if (await ready.ExecuteScalarAsync(ct).ConfigureAwait(false) is not true)
            await CatchUpAsync(ct).ConfigureAwait(false);
    }

    static async Task Run(NpgsqlTransaction tx, string statement, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(statement, tx.Connection, tx);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Clear the derived rows across all partitions and catch up while new appends continue.
    /// Readers fail closed until the scan commits. A failed scan can be resumed with CatchUpAsync.</summary>
    public async Task RebuildAsync(CancellationToken cancellationToken = default)
    {
        await using (var clear = database.CreateCommand($"""
            UPDATE {status} SET ready=false;
            TRUNCATE {applied}, {totals};
            """))
            await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await CatchUpAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Insert missing contributions from the retained stream. Repeats do not increment existing totals.</summary>
    public async Task CatchUpAsync(CancellationToken cancellationToken = default)
    {
        await using var scan = database.CreateCommand($"""
            SELECT singleton FROM {status} FOR UPDATE;
            {Backfill}
            UPDATE {status} SET ready=true;
            """);
        await scan.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Read complete daily totals in ascending UTC order for one authorized partition.</summary>
    public async Task<DailyEventTotal[]> ReadAsync(string partition, int maximumDays = 3660,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(partition);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumDays);
        await using var command = database.CreateCommand($"""
            SELECT s.ready,t.day,t.total FROM {status} s LEFT JOIN {totals} t ON t.scope=$1 ORDER BY t.day LIMIT $2
            """);
        command.Parameters.AddWithValue(partition);
        command.Parameters.AddWithValue(1L + maximumDays);
        await using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false) || !rows.GetBoolean(0))
            throw new InvalidOperationException("Daily totals are rebuilding.");
        if (rows.IsDBNull(1)) return [];
        List<DailyEventTotal> result = [];
        do
        {
            if (result.Count == maximumDays) throw new InvalidOperationException("Daily total read budget exceeded.");
            result.Add(new(rows.GetFieldValue<DateOnly>(1), rows.GetInt64(2)));
        } while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false));
        return [.. result];
    }
}
