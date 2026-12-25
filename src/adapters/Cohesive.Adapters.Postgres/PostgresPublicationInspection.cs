using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Committed per-input publication metadata. Pending inputs and unresolved changes are separate queues.</summary>
public sealed record PublicationRuntime(string Publication, string Target, string State, string? ActiveGeneration,
    string? BuildingGeneration, long Completed, int PagesPerSecond, int PendingInputs, int PendingChanges,
    bool InputsTruncated, bool ChangesTruncated, string[] DirectSources, string[] IndirectSources)
{
    /// <summary>Physical tables with one unambiguous capture column for key lookup.</summary>
    public IReadOnlyDictionary<string, string> CaptureColumns { get; init; } = new Dictionary<string, string>();

    /// <summary>Shared tables with multiple distinct capture columns, in ordinal order.</summary>
    public IReadOnlyDictionary<string, string[]> SharedCaptureColumns { get; init; } = new Dictionary<string, string[]>();

    /// <summary>Current routing for a supplied capture key, independent of worker progress.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PublicationExplanation? Explanation { get; init; }
}

/// <summary>Current routing, not a receipt. PendingChange is unknown for a truncated miss and absent
/// for synchronous routes. PagePending applies only to resolved pages in the dirty queue.</summary>
public sealed record PublicationExplanation(string Source, string CaptureColumn, string Key, string Route,
    string? Parent, string? ParentKey, string? PageColumn, string? Page, bool? PendingChange,
    bool? PagePending, string? ExpectedOperation);

/// <summary>Read an existing target without installing triggers or starting a worker.</summary>
public static class PostgresPublicationInspection
{
    sealed record Route(string Table, string Column, string? Parent = null, string? Match = null,
        string? Page = null, int? Queue = null);

    // Only canonical quoted identifiers emitted by the PostgreSQL adapter are accepted.
    // Requote each component independently. Never execute SQL text from the retained configuration.
    static string Identifier(string sql)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(sql, """\A"(?:[^"]|"")+"\z""",
                System.Text.RegularExpressions.RegexOptions.NonBacktracking))
            throw new InvalidDataException("Unsupported publication identifier.");
        return sql[1..^1].Replace("\"\"", "\"");
    }

    static (string Schema, string Name) TableName(string sql)
    {
        var parts = sql.Split("\".\"");
        if (parts.Length != 2) throw new InvalidDataException("Unsupported publication table.");
        return (Identifier(parts[0] + "\""), Identifier("\"" + parts[1]));
    }

    static async Task<PublicationExplanation> ExplainAsync(List<Route> routes, string source, string key,
        string schema, NpgsqlConnection db, NpgsqlTransaction tx, CancellationToken ct)
    {
        var matches = routes.Where(route =>
        {
            var (ns, name) = TableName(route.Table);
            return source == route.Table || source == $"{ns}.{name}" || source == name;
        }).Distinct().ToArray();
        if (matches.Length != 1)
            throw new ArgumentException("Unknown or ambiguous source. Use a qualified name from the publication.");
        var route = matches[0];
        string? page = key;
        if (route.Parent != null)
        {
            var (ns, name) = TableName(route.Parent);

            static string Quote(string column) => PostgresSqlDialect.Identifier(column).ToSql(PostgresSqlDialect.Instance);
            await using var lookup = new NpgsqlCommand($"""
                SELECT {Quote(route.Page!)} FROM {Quote(ns)}.{Quote(name)}
                WHERE {Quote(route.Match!)} = $1 LIMIT 2
                """, db, tx);
            lookup.Parameters.AddWithValue(key);
            await using var rows = await lookup.ExecuteReaderAsync(ct);
            page = await rows.ReadAsync(ct) && !rows.IsDBNull(0) ? rows.GetString(0) : null;
            if (await rows.ReadAsync(ct)) throw new InvalidDataException("Multiple publication parents.");
        }

        // Mutable queues are shared by physical writers and have no index on key.
        // Absence in the first 1,000 changes is inconclusive if more remain.
        bool? pending = null;
        if (route.Queue is int number)
        {
            await using var queue = new NpgsqlCommand($"""
                SELECT CASE WHEN bool_or(key = $1 AND position <= 1000) THEN true
                            WHEN count(*) > 1000 THEN NULL ELSE false END
                FROM (SELECT key, row_number() OVER (ORDER BY seq) AS position
                      FROM {schema}.pending_{number} ORDER BY seq LIMIT 1001) changes
                """, db, tx);
            queue.Parameters.AddWithValue(key);
            pending = await queue.ExecuteScalarAsync(ct) as bool?;
        }
        bool? dirty = null;
        if (page != null)
        {
            if (page.Length > 1024) throw new InvalidDataException("Oversized page key.");
            await using var check = new NpgsqlCommand($"SELECT EXISTS(SELECT FROM {schema}.dirty WHERE key=$1)", db, tx);
            check.Parameters.AddWithValue(page);
            dirty = (bool)(await check.ExecuteScalarAsync(ct))!;
        }
        var kind = route.Queue != null ? "Mutable" : route.Parent != null ? "Fixed" : "Direct";
        return new(route.Table, route.Column, key, kind,
            route.Parent, route.Match, route.Page, page, pending, dirty, page == null ? null : "Replace");
    }

    internal static string Schema(ReadOnlySpan<byte> hash) => "cpi_" + Convert.ToHexStringLower(hash[..16]);

    /// <summary>Inspect a configured physical target in a read-only repeatable-read transaction.
    /// Counts stop at 1,000. Throws if the publication is absent or its retained format is unsupported.</summary>
    public static Task<PublicationRuntime> ReadAsync(NpgsqlDataSource db, string target, CancellationToken ct = default) =>
        InspectAsync(db, target, null, null, ct);

    /// <summary>Explain a captured text key in the same snapshot as the publication counters.
    /// Requires trusted publication configuration and SELECT on the registered parent.</summary>
    public static Task<PublicationRuntime> ExplainAsync(NpgsqlDataSource db, string target, string source,
        string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length > 1024 || key.Contains('\0')) throw new ArgumentException("Invalid capture key.");
        return InspectAsync(db, target, source, key, ct);
    }

    static async Task<PublicationRuntime> InspectAsync(NpgsqlDataSource db, string target, string? selector,
        string? key, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var schema = Schema(SHA256.HashData(Encoding.UTF8.GetBytes(target)));
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using var setup = new NpgsqlCommand("SET TRANSACTION READ ONLY; SET LOCAL statement_timeout='2s'", connection, tx);
        await setup.ExecuteNonQueryAsync(ct);
        await using var command = new NpgsqlCommand($"""
            SELECT active,building,completed,rate,preparing,promoting,
                CASE WHEN octet_length(config) <= 1048576 THEN config END,
                (SELECT count(*)::int FROM (SELECT 1 FROM {schema}.dirty LIMIT 1001) d)
            FROM {schema}.control WHERE singleton
            """, connection, tx);
        int active, inputs, rate;
        int? building;
        long completed;
        string state, config;
        await using (var row = await command.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct) || row.IsDBNull(6))
                throw new InvalidOperationException("Missing or oversized publication control record.");
            active = row.GetInt32(0);
            building = row.IsDBNull(1) ? null : row.GetInt32(1);
            completed = row.GetInt64(2);
            rate = row.GetInt32(3);
            state = row.GetBoolean(5) ? "Promoting" : row.GetBoolean(4) ? "Preparing" :
                building.HasValue ? "Building" : active > 0 ? "Active" : "Idle";
            config = row.GetString(6);
            inputs = row.GetInt32(7);
        }

        // The retained configuration wraps the original source list once per optional feature.
        var indirect = new HashSet<string>(StringComparer.Ordinal);
        var direct = new HashSet<string>(StringComparer.Ordinal);
        var paths = new List<Route>();
        var lookups = 0;
        var definition = JsonSerializer.Deserialize<JsonElement>(config);
        for (var depth = 0; !definition.TryGetProperty("sources", out _); depth++)
        {
            if (depth >= 5) throw new InvalidDataException("Unsupported publication configuration.");
            if (definition.TryGetProperty("mutable", out var routes))
            {
                foreach (var route in routes.EnumerateObject())
                {
                    lookups++;
                    foreach (var table in route.Value.GetProperty("Tables").EnumerateArray())
                    {
                        indirect.Add(table.GetString()!);
                        var value = route.Value;
                        paths.Add(new(table.GetString()!, value.GetProperty("ForeignKey").GetString()!,
                            value.GetProperty("ParentTable").GetString(), value.GetProperty("ParentKey").GetString(),
                            value.GetProperty("Page").GetString(), lookups - 1));
                    }
                }
            }
            if (definition.TryGetProperty("joinedSources", out var joined))
                foreach (var feed in joined.EnumerateArray())
                {
                    var table = feed.GetProperty("Table").GetString()!;
                    indirect.Add(table);
                    var parent = feed.GetProperty("Lookup");
                    paths.Add(new(table, Identifier(feed.GetProperty("Column").GetString()!),
                        parent.GetProperty("Table").GetString(), Identifier(parent.GetProperty("Id").GetString()!),
                        Identifier(parent.GetProperty("Page").GetString()!)));
                }
            var nested = definition.TryGetProperty("definition", out var inner)
                ? inner : definition.GetProperty("directConfiguration");
            definition = JsonSerializer.Deserialize<JsonElement>(nested.GetString()!);
        }
        foreach (var source in definition.GetProperty("sources").EnumerateArray())
            if (source.GetProperty("table").GetString() is { } table && !indirect.Contains(table))
            {
                direct.Add(table);
                paths.Add(new(table, Identifier(source.GetProperty("column").GetString()!)));
            }
        if (lookups > 64 || direct.Count + indirect.Count > 128)
            throw new InvalidDataException("Too many publication dependencies to inspect.");

        var pending = 0;
        if (lookups > 0)
        {
            // Only numbered queues from this target. Never interpolate a retained SQL identifier.
            var union = string.Join(" UNION ALL ", Enumerable.Range(0, lookups)
                .Select(i => $"SELECT 1 FROM {schema}.pending_{i}"));
            await using var count = new NpgsqlCommand($"SELECT count(*)::int FROM ({union} LIMIT 1001) p", connection, tx);
            pending = (int)(await count.ExecuteScalarAsync(ct))!;
        }
        var explanation = selector == null ? null : await ExplainAsync(paths, selector, key!, schema, connection, tx, ct);
        await tx.CommitAsync(ct);
        var columns = paths.GroupBy(p => p.Table, StringComparer.Ordinal)
            .Select(group => (Table: group.Key, Names: group.Select(p => p.Column)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray())).ToArray();
        return new(definition.GetProperty("id").GetString()!, target, state,
            active == 0 ? null : $"g{active}", building is null ? null : $"g{building}",
            completed, rate, Math.Min(inputs, 1000), Math.Min(pending, 1000), inputs > 1000, pending > 1000,
            direct.Order(StringComparer.Ordinal).ToArray(), indirect.Order(StringComparer.Ordinal).ToArray())
        {
            CaptureColumns = columns.Where(c => c.Names.Length == 1).ToDictionary(c => c.Table, c => c.Names[0], StringComparer.Ordinal),
            SharedCaptureColumns = columns.Where(c => c.Names.Length > 1).ToDictionary(c => c.Table, c => c.Names, StringComparer.Ordinal),
            Explanation = explanation
        };
    }
}
