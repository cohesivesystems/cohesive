using Npgsql;

namespace Cohesive.Adapters.Postgres.Testing;

/// <summary>Sequential rows and index entries read for one physical table during a test.</summary>
public sealed record PublicationTableReads(string Schema, string Table, long Sequential, long Index)
{
    /// <summary>Total entries, including index-only reads.</summary>
    public long Total => checked(Sequential + Index);
}

/// <summary>Test-only delta across all user tables in an isolated PostgreSQL database.
/// Start after setup. Stop the application and close its connections before reading so statistics flush.
/// Counts include other sessions. A database reset, missing table or decreasing counter invalidates the sample.</summary>
public sealed class PublicationScanMeter
{
    sealed record Snapshot(uint Database, DateTime? Reset, Dictionary<uint, PublicationTableReads> Tables);

    readonly NpgsqlDataSource db;
    readonly Snapshot baseline;

    PublicationScanMeter(NpgsqlDataSource db, Snapshot baseline) => (this.db, this.baseline) = (db, baseline);

    /// <summary>Sample immediately before starting the host. The caller owns the data source.</summary>
    public static async Task<PublicationScanMeter> StartAsync(NpgsqlDataSource db, CancellationToken ct = default) =>
        new(db, await SampleAsync(db, ct));

    /// <summary>Return sequential rows plus index entries read since StartAsync, including newly created tables.</summary>
    public async Task<long> ReadAsync(CancellationToken ct = default) =>
        (await ReadByTableAsync(ct)).Sum(row => row.Total);

    /// <summary>Return nonzero deltas in descending cost order. Sum Total on this same result for a consistent budget.</summary>
    public async Task<IReadOnlyList<PublicationTableReads>> ReadByTableAsync(CancellationToken ct = default)
    {
        var current = await SampleAsync(db, ct);
        if (baseline.Database != current.Database || baseline.Reset != current.Reset ||
            baseline.Tables.Keys.Any(id => !current.Tables.ContainsKey(id)))
            throw new InvalidOperationException("Database, statistics epoch or table inventory changed during measurement.");

        var changes = new List<PublicationTableReads>();
        foreach (var (id, counts) in current.Tables)
        {
            var previous = baseline.Tables.GetValueOrDefault(id);
            var sequential = counts.Sequential - (previous?.Sequential ?? 0);
            var index = counts.Index - (previous?.Index ?? 0);
            if (sequential < 0 || index < 0)
                throw new InvalidOperationException("PostgreSQL scan counters decreased.");
            if (sequential != 0 || index != 0)
                changes.Add(counts with { Sequential = sequential, Index = index });
        }
        return changes.OrderByDescending(row => row.Total).ThenBy(row => row.Schema, StringComparer.Ordinal)
            .ThenBy(row => row.Table, StringComparer.Ordinal).ToArray();
    }

    static async Task<Snapshot> SampleAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            SELECT d.datid, d.stats_reset, current_setting('track_counts') = 'on',
                   t.relid, t.seq_tup_read, coalesce(sum(i.idx_tup_read), 0)::bigint, t.schemaname, t.relname
            FROM pg_catalog.pg_stat_database d
            LEFT JOIN pg_catalog.pg_stat_user_tables t ON true
            LEFT JOIN pg_catalog.pg_stat_user_indexes i ON i.relid = t.relid
            WHERE d.datname = current_database()
            GROUP BY d.datid, d.stats_reset, t.relid, t.seq_tup_read, t.schemaname, t.relname
            """);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || !reader.GetBoolean(2))
            throw new InvalidOperationException("PostgreSQL track_counts must be enabled.");
        var sample = new Snapshot(reader.GetFieldValue<uint>(0), reader.IsDBNull(1) ? null : reader.GetDateTime(1), new());
        do
        {
            if (!reader.IsDBNull(3))
                sample.Tables.Add(reader.GetFieldValue<uint>(3), new(reader.GetString(6), reader.GetString(7), reader.GetInt64(4), reader.GetInt64(5)));
        } while (await reader.ReadAsync(ct));
        return sample;
    }
}
