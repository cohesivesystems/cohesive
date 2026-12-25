using System.Data;
using System.Text.Json;
using Npgsql;

namespace Cohesive.Sdk.Discovery;

internal sealed record IndexCounters(string Name, long Scans, long EntriesRead);
internal sealed record PlanStep(string Operation, string? Index, long EstimatedRows);
internal sealed record DatabasePerformance(string Relation, string Scope, long SequentialScans, long SequentialRowsRead,
    long IndexEntriesRead, IndexCounters[] Indexes, bool IndexesTruncated, string? EqualityColumn, PlanStep[]? GenericPlan)
{
    static string? Connection => Environment.GetEnvironmentVariable("COHESIVE_PERFORMANCE_CONNECTION");
    internal static bool Enabled => !string.IsNullOrWhiteSpace(Connection) && File.Exists(DatabaseInspection.PathName);

    internal static async Task<DatabasePerformance> ReadAsync(string relation, string? column, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relation);
        if (!Enabled) throw new InvalidOperationException("Performance inspection is disabled.");
        return await InspectAsync(DatabaseInspection.Read(relation, null, 0, null), column, Connection!, ct);
    }

    internal static async Task<DatabasePerformance> InspectAsync(DatabasePage selected, string? column,
        string connection, CancellationToken ct = default)
    {
        var parts = selected.Selected!.Split('.');
        if (parts.Length != 2 || selected.Detail is not JsonElement detail || detail.ValueKind != JsonValueKind.Object ||
            !detail.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String || !kind.ValueEquals("table"))
            throw new ArgumentException("Select a schema-qualified physical table from the database export.");
        if (column != null && (string.IsNullOrWhiteSpace(column) || column.Length > 63 || column.Contains('\0')))
            throw new ArgumentException("Select one text column.");

        return await InspectReadOnlyAsync<DatabasePerformance>(connection, ct, async (db, tx, token) =>
        {
            await using var counters = new NpgsqlCommand("""
                SELECT t.seq_scan, t.seq_tup_read, i.indexrelname, i.idx_scan, i.idx_tup_read,
                       sum(i.idx_tup_read) OVER ()::bigint,
                       EXISTS (SELECT FROM pg_attribute WHERE attrelid=t.relid AND attname::text=$3
                               AND attnum>0 AND NOT attisdropped AND atttypid='text'::regtype)
                FROM pg_stat_user_tables t JOIN pg_class c ON c.oid=t.relid
                LEFT JOIN pg_stat_user_indexes i ON i.relid=t.relid
                WHERE t.schemaname::text=$1 AND t.relname::text=$2 AND c.relkind='r'
                  AND NOT c.relrowsecurity AND has_table_privilege(t.relid,'SELECT')
                ORDER BY i.idx_tup_read DESC, i.indexrelname LIMIT 17
                """, db, tx);
            counters.Parameters.AddWithValue(parts[0]);
            counters.Parameters.AddWithValue(parts[1]);
            counters.Parameters.AddWithValue(column ?? "");
            long scans, rows, entries;
            var indexes = new List<IndexCounters>();
            await using (var reader = await counters.ExecuteReaderAsync(token))
            {
                if (!await reader.ReadAsync(token))
                    throw new ArgumentException("Expected a readable ordinary table without row security.");
                if (column != null && !reader.GetBoolean(6))
                    throw new ArgumentException("Expected a live text column on this table.");
                scans = reader.GetInt64(0);
                rows = reader.GetInt64(1);
                entries = reader.IsDBNull(5) ? 0 : reader.GetInt64(5);
                do
                {
                    if (!reader.IsDBNull(2))
                        indexes.Add(new(reader.GetString(2), reader.GetInt64(3), reader.GetInt64(4)));
                } while (await reader.ReadAsync(token));
            }
            var plan = column == null ? null : await PlanAsync(db, tx, parts, column, token);
            return new(selected.Selected, "Cumulative PostgreSQL counters across sessions. Updates can lag or reset. Plan estimates SELECT * by text equality, without execution.",
                scans, rows, entries, indexes.Take(16).ToArray(), indexes.Count > 16, column, plan);
        });
    }

    internal static Task<ClonePrerequisites> CloningAsync(CancellationToken ct = default)
    {
        if (!Enabled) throw new InvalidOperationException("Database inspection is disabled.");
        return InspectCloningAsync(Connection!, ct);
    }

    internal static Task<ClonePrerequisites> InspectCloningAsync(string connection, CancellationToken ct = default)
        => InspectReadOnlyAsync<ClonePrerequisites>(connection, ct, async (db, tx, token) =>
        {
            await using var command = new NpgsqlCommand("""
                SELECT r.rolsuper OR r.rolcreatedb,
                       d.datistemplate OR pg_has_role(d.datdba, 'USAGE'),
                       pg_stat_get_db_numbackends(d.oid) > 1,
                       EXISTS (SELECT FROM pg_prepared_xacts WHERE database = current_database()),
                       pg_is_in_recovery() OR current_setting('default_transaction_read_only') = 'on'
                FROM pg_database d CROSS JOIN pg_roles r
                WHERE d.datname = current_database() AND r.rolname = current_user
                """, db, tx);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Database role unavailable.");
            return new(reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetBoolean(4), "Configured role and current database only. Connect from another database outside a transaction. Other sessions and prepared transactions block cloning. Snapshot only.");
        });

    static async Task<T> InspectReadOnlyAsync<T>(string connection, CancellationToken ct,
        Func<NpgsqlConnection, NpgsqlTransaction, CancellationToken, Task<T>> inspect)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var token = timeout.Token;
            NpgsqlConnectionStringBuilder settings;
            try { settings = new(connection) { Pooling = false, Multiplexing = false }; }
            catch (Exception e) when (e is ArgumentException or FormatException)
            {
                throw new InvalidOperationException("Invalid performance connection settings.");
            }
            await using var db = new NpgsqlConnection(settings.ConnectionString);
            await db.OpenAsync(token);
            await using var tx = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            await using var setup = new NpgsqlCommand("""
                SET TRANSACTION READ ONLY;
                SET LOCAL statement_timeout='2s';
                SET LOCAL lock_timeout='500ms';
                SET LOCAL search_path=pg_catalog;
                SET LOCAL plan_cache_mode=force_generic_plan
                """, db, tx);
            await setup.ExecuteNonQueryAsync(token);
            return await inspect(db, tx, token);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is NpgsqlException or TimeoutException
            or OperationCanceledException or JsonException or InvalidCastException or FormatException)
        {
            throw new InvalidOperationException("Cannot inspect database. Check database access, statistics and time limits.");
        }
    }

    static async Task<PlanStep[]> PlanAsync(NpgsqlConnection db, NpgsqlTransaction tx, string[] parts, string column,
        CancellationToken ct)
    {
        // The fixed query never accepts SQL or a lookup value. The session ends after one request.
        using var builder = new NpgsqlCommandBuilder();
        var table = string.Join(".", parts.Select(builder.QuoteIdentifier));
        await using var prepare = new NpgsqlCommand(
            $"PREPARE lookup(text) AS SELECT * FROM ONLY {table} WHERE {builder.QuoteIdentifier(column)} = $1", db, tx);
        await prepare.ExecuteNonQueryAsync(ct);
        await using var explain = new NpgsqlCommand("EXPLAIN (FORMAT JSON) EXECUTE lookup(NULL)", db, tx);
        await using var reader = await explain.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidOperationException("Plan missing or too large.");
        using var text = reader.GetTextReader(0);
        var buffer = new char[65537];
        int length = await text.ReadBlockAsync(buffer.AsMemory(), ct);
        if (length == buffer.Length) throw new InvalidOperationException("Plan exceeds 64K characters.");
        using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
        var steps = new List<PlanStep>();
        void Visit(JsonElement node)
        {
            if (steps.Count >= 16) throw new InvalidOperationException("Plan exceeds 16 steps.");
            steps.Add(new(node.GetProperty("Node Type").GetString()!,
                node.TryGetProperty("Index Name", out var index) ? index.GetString() : null,
                node.GetProperty("Plan Rows").GetInt64()));
            if (node.TryGetProperty("Plans", out var children))
                foreach (var child in children.EnumerateArray()) Visit(child);
        }
        Visit(document.RootElement[0].GetProperty("Plan"));
        return steps.ToArray();
    }
}

internal sealed record ClonePrerequisites(bool CanCreateDatabase, bool CanUseAsTemplate, bool OtherSessions,
    bool PreparedTransactions, bool ReadOnlyByDefault, string Scope);
