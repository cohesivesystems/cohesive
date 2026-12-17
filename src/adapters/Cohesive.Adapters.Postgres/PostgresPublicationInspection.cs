using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Committed per-input publication metadata. Pending inputs and unresolved changes are separate queues.</summary>
public sealed record PublicationRuntime(string Publication, string Target, string State, string? ActiveGeneration,
    string? BuildingGeneration, long Completed, int PagesPerSecond, int PendingInputs, int PendingChanges,
    bool InputsTruncated, bool ChangesTruncated, string[] DirectSources, string[] IndirectSources);

/// <summary>Read an existing target without installing triggers or starting a worker.</summary>
public static class PostgresPublicationInspection
{
    internal static string Schema(ReadOnlySpan<byte> hash) => "cpi_" + Convert.ToHexStringLower(hash[..16]);

    /// <summary>Inspect a configured physical target in a read-only repeatable-read transaction.
    /// Counts stop at 1,000. Throws if the publication is absent or its retained format is unsupported.</summary>
    public static async Task<PublicationRuntime> ReadAsync(NpgsqlDataSource db, string target, CancellationToken ct = default)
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
                        indirect.Add(table.GetString()!);
                }
            }
            if (definition.TryGetProperty("joinedSources", out var joined))
                foreach (var feed in joined.EnumerateArray())
                    indirect.Add(feed.GetProperty("Table").GetString()!);
            var nested = definition.TryGetProperty("definition", out var inner)
                ? inner : definition.GetProperty("directConfiguration");
            definition = JsonSerializer.Deserialize<JsonElement>(nested.GetString()!);
        }
        foreach (var source in definition.GetProperty("sources").EnumerateArray())
            if (source.GetProperty("table").GetString() is { } table && !indirect.Contains(table))
                direct.Add(table);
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
        await tx.CommitAsync(ct);
        return new(definition.GetProperty("id").GetString()!, target, state,
            active == 0 ? null : $"g{active}", building is null ? null : $"g{building}",
            completed, rate, Math.Min(inputs, 1000), Math.Min(pending, 1000), inputs > 1000, pending > 1000,
            direct.Order(StringComparer.Ordinal).ToArray(), indirect.Order(StringComparer.Ordinal).ToArray());
    }
}
