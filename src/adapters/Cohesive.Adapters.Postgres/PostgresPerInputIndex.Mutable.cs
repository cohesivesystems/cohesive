using Cohesive.Adapters.Sql;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPerInputIndex<TResult>
{
    sealed record MutableRoute(string ParentShape, string ParentTable, string ParentKey, string Page,
        string ForeignKey, string[] Tables);

    readonly SortedDictionary<string, MutableRoute> mutable = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> directColumns = new(StringComparer.Ordinal);

    /// <summary>Capture physical dependencies through a directly watched, mutable page owner.</summary>
    /// <remarks>Explicit contract for repeated sources and views. Every affected page must be determined
    /// by this equality. Each physical writer supplies the same non-null text key. The parent must have
    /// a unique text lookup column. Register its direct watch first. No join is inferred from the query.</remarks>
    /// <typeparam name="TSource">Query source covered by this declaration.</typeparam>
    /// <typeparam name="TParent">Directly watched query source carrying the page key.</typeparam>
    /// <param name="table">Schema-qualified source table.</param>
    /// <param name="foreignKeyColumn">Lookup column shared by the physical writers.</param>
    /// <param name="parentKeyColumn">Unique lookup column on the watched parent.</param>
    /// <param name="additionalTables">Additional physical dependencies, for example behind a view.</param>
    /// <returns>The same index for further configuration.</returns>
    /// <exception cref="ArgumentException">Unknown, duplicate or unqualified source or invalid column.</exception>
    /// <exception cref="InvalidOperationException">Parent has no direct watch or configuration is frozen.</exception>
    public PostgresPerInputIndex<TResult> WatchThroughMutable<TSource, TParent>(SqlQualifiedTable table,
        string foreignKeyColumn, string parentKeyColumn, params SqlQualifiedTable[] additionalTables)
        where TSource : class where TParent : class
    {
        var shape = binding.Source<TSource>().ToString();
        var owner = binding.Source<TParent>().ToString();
        if (!directColumns.TryGetValue(owner, out var page))
            throw new InvalidOperationException("Watch the mutable parent directly before binding its dependencies.");
        ArgumentNullException.ThrowIfNull(additionalTables);
        var tables = additionalTables.Prepend(table).Select(t => t?.SchemaName is null
            ? throw new ArgumentException("Use schema-qualified dependency tables.")
            : t.ToSql(PostgresSqlDialect.Instance)).ToArray();
        if (tables.Distinct().Count() != tables.Length || tables.Any(Registered))
            throw new ArgumentException("Each physical change table must be bound once.");
        var column = QuoteColumn(foreignKeyColumn);
        _ = QuoteColumn(parentKeyColumn);
        Register<TSource>(new(tables[0], column));
        mutable.Add(shape, new(owner, sources[owner]!.Table, parentKeyColumn, page, foreignKeyColumn, tables));
        return this;
    }

    static string QuoteColumn(string column) => new SqlQualifiedTable(column).ToSql(PostgresSqlDialect.Instance);

    bool Registered(string table) => sources.Values.Any(f => f?.Table == table) ||
        mutable.Values.Any(route => route.Tables.Contains(table));

    IEnumerable<string> WatchedTables() => sources.Values.OfType<Feed>().Select(f => f.Table)
        .Concat(mutable.Values.SelectMany(route => route.Tables.Skip(1))).Order(StringComparer.Ordinal);

    async Task InstallMutable(NpgsqlConnection conn, NpgsqlTransaction tx, MutableRoute route,
        int number, bool create, CancellationToken ct)
    {
        // A non-unique lookup could make one change fan out without a bound. Check before installing capture.
        var required = new PostgresCatalogSchema([
            new(route.ParentTable, [new(route.ParentKey, "text", true), new(route.Page, "text", true)],
                [new([route.ParentKey])], RequireDeterministicText: true),
            .. route.Tables.Select(t => new PostgresCatalogSchema.Table(t,
                [new(route.ForeignKey, "text", true)], [], RequireDeterministicText: true))]);
        await required.ValidateProjectionAsync(tx, ct);
        if (!create)
        {
            await using var queue = new NpgsqlCommand($"SELECT seq,key FROM {schema}.pending_{number} LIMIT 0", conn, tx);
            await queue.ExecuteNonQueryAsync(ct);
            return;
        }
        await using var ddl = new NpgsqlCommand($"""
            CREATE TABLE {schema}.pending_{number} (
                seq bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, key text COLLATE "C" NOT NULL)
            """, conn, tx);
        await ddl.ExecuteNonQueryAsync(ct);
    }

    // Append instead of taking a lock on a potentially missing assignment in a writer's snapshot.
    // Resolve committed keys in the worker. Parent edits independently invalidate both page images.
    async Task<bool> ResolveMutable(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        var worked = false;
        var number = 0;
        foreach (var route in mutable.Values)
        {
            var queue = $"{schema}.pending_{number++}";
            await using var resolve = new NpgsqlCommand($"""
                WITH changes AS (
                    DELETE FROM {queue} WHERE seq IN (SELECT seq FROM {queue} ORDER BY seq LIMIT 256)
                    RETURNING key{ExtraColumn}
                ), pages AS (
                    INSERT INTO {schema}.dirty(key,queued{ExtraColumn})
                    SELECT DISTINCT ON (p.{QuoteColumn(route.Page)} COLLATE "C")
                        p.{QuoteColumn(route.Page)} COLLATE "C", statement_timestamp(){ExtraColumn}
                    FROM changes c JOIN {route.ParentTable} p ON p.{QuoteColumn(route.ParentKey)} = c.key
                    ORDER BY 1{(contextPrefix == null ? "" : ", (c.edit->>'Sequence')::bigint DESC NULLS LAST")}
                    ON CONFLICT (key) DO UPDATE SET {MergeEdit}
                )
                SELECT EXISTS (SELECT FROM changes)
                """, conn, tx);
            worked |= await resolve.ExecuteScalarAsync(ct) is true;
        }
        return worked;
    }

    // Reinstalling a dropped trigger cannot reconstruct changes that occurred while it was absent.
    async Task VerifyCapture(NpgsqlConnection conn, NpgsqlTransaction tx, string table, int number, CancellationToken ct)
    {
        await using var check = new NpgsqlCommand($"""
            SELECT count(*) FROM pg_catalog.pg_trigger
            WHERE tgrelid=pg_catalog.to_regclass($1) AND tgfoid='{schema}.capture_{number}()'::regprocedure
              AND tgenabled IN ('O','A') AND tgqual IS NULL AND tgattr=''::int2vector
              AND ((tgname='{schema}_capture' AND tgtype=29) OR (tgname='{schema}_truncate' AND tgtype=34))
            """, conn, tx);
        check.Parameters.AddWithValue(table);
        // AFTER ROW INSERT/UPDATE/DELETE (29) and BEFORE STATEMENT TRUNCATE (34).
        if (await check.ExecuteScalarAsync(ct) is not 2L)
            throw new InvalidOperationException($"Capture triggers on {table} are incomplete. Rebuild the publication.");
    }
}
