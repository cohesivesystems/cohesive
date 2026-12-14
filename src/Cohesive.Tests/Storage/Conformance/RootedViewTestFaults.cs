using Npgsql;

namespace Cohesive.Adapters.Postgres.Testing;

/// <summary>Test-only corruption of an isolated rooted view. Never use with live data.
/// A missing target, ambiguous route, unexpected state or unsupported schema aborts injection.</summary>
public sealed class RootedViewTestFaults(NpgsqlConnection sql, string schema = "public")
{
    readonly string store = new NpgsqlCommandBuilder().QuoteIdentifier(schema);

    /// <summary>Leave only the first page of a single lookup in the published generation.
    /// Return removed root IDs. A lookup with fewer than two pages is an invalid fixture.</summary>
    public async Task<string[]> TruncateOwnersAsync(string view, string lookup, int pageSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);
        await using var tx = await sql.BeginTransactionAsync();
        await RequireVersion();
        await using var command = new NpgsqlCommand($"""
            with owners as (
                select d.scope,token,d.root from {store}.cohesive_root_dependencies d
                join {store}.cohesive_root_generations g on g.id=d.scope
                cross join lateral unnest(d.keys) k(token)
                where g.name=$1 and g.last_root is null
                    and substr(token, strpos(token, ':') + 1 + split_part(token, ':', 1)::int)=$2
            ), excess as (
                select * from owners where (select count(distinct token) from owners)=1
                order by root offset $3
            )
            update {store}.cohesive_root_dependencies d set keys=array_remove(d.keys,e.token) from excess e
            where d.scope=e.scope and d.root=e.root
            returning d.root
            """, sql, tx);
        command.Parameters.AddWithValue(view);
        command.Parameters.AddWithValue(lookup);
        command.Parameters.AddWithValue(pageSize);
        List<string> removed = [];
        await using (var rows = await command.ExecuteReaderAsync())
            while (await rows.ReadAsync())
                removed.Add(rows.GetString(0));
        if (removed.Count == 0)
            throw new InvalidOperationException("Expected one published lookup with more than one page of owners.");
        await tx.CommitAsync();
        return removed.ToArray();
    }

    /// <summary>Simulate progress surviving a failed page. Require a single build at the expected cursor.</summary>
    public async Task AdvanceCursorAsync(string view, string expected, string next)
    {
        await using var tx = await sql.BeginTransactionAsync();
        await RequireVersion();
        await using var command = new NpgsqlCommand($"""
            update {store}.cohesive_root_generations set last_root=$3
            where name=$1 and last_root=$2 and last_root collate "C" < $3
            """, sql, tx);
        command.Parameters.AddWithValue(view);
        command.Parameters.AddWithValue(expected);
        command.Parameters.AddWithValue(next);
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("Expected one unfinished generation at the supplied cursor and a later root.");
        await tx.CommitAsync();
    }

    async Task RequireVersion()
    {
        await using var command = new NpgsqlCommand($"select version from {store}.cohesive_root_schema where singleton", sql);
        if (await command.ExecuteScalarAsync() is not 4)
            throw new NotSupportedException("Rooted view faults require store version 4.");
    }
}
