using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text;
using Cohesive.Adapters.Sql;
using Cohesive.Authoring;
using Cohesive.Model;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPerInputIndex<TResult>
{
    sealed record MappedCapture(string Relation, string Column, string? Owner = null, string? ParentKey = null);
    sealed record Writer(string Table, string[] Columns);
    readonly SortedDictionary<string, MappedCapture> mapped = new(StringComparer.Ordinal);

    PostgresReadTable ReadMapping<T>() where T : class
    {
        if (binding.Reader is not PostgresQueryReader<string, TResult> reader ||
            !ReferenceEquals(reader.Registration.Runtime.DataSource, db))
            throw new InvalidOperationException("Mapped capture requires the PostgreSQL reader on this data source.");
        return reader.Registration.Bindings.ReadMapping(binding.Source<T>());
    }

    static string Relation(PostgresReadTable table) =>
        new SqlQualifiedTable(table.Schema, table.Name).ToSql(PostgresSqlDialect.Instance);

    static string Column(PostgresReadTable table, FieldPath path) =>
        table.Columns.TryGetValue(path, out var column) ? column.Name : PostgresReadTable.DefaultColumn(path);

    /// <summary>Watch the writer of a mapped table or single-table view using its stored page key.</summary>
    /// <typeparam name="TSource">Query source with a direct input route.</typeparam>
    /// <returns>The same index for further configuration.</returns>
    /// <exception cref="InvalidOperationException">Missing reader mapping or already configured.</exception>
    /// <exception cref="NotSupportedException">No direct input route.</exception>
    public PostgresPerInputIndex<TResult> WatchMapped<TSource>() where TSource : class
    {
        var read = ReadMapping<TSource>();
        var column = Column(read, FieldPath.FromField(binding.DirectKey<TSource>()));
        Register<TSource>(null); // Reserve the shape until the live catalog resolves the writer.
        mapped.Add(binding.Source<TSource>().ToString(), new(Relation(read), column));
        return this;
    }

    /// <summary>Watch a mapped child and its mutable parent, including physical writers behind their views.</summary>
    /// <remarks>The selector asserts that every use routes through the parent's single identity. A view
    /// must preserve the selected columns and all additional writers must use the same child key.</remarks>
    /// <typeparam name="TSource">Dependent query source.</typeparam>
    /// <typeparam name="TParent">Page owner with a direct input route and single identity.</typeparam>
    /// <param name="foreignKey">Stored text field. Omit only for an unambiguous query-proven inner join.</param>
    /// <param name="parentKeyColumn">Physical override when the parent view renames its identity.</param>
    /// <returns>The same index for further configuration.</returns>
    /// <exception cref="ArgumentException">Invalid selector or duplicate registration.</exception>
    /// <exception cref="NotSupportedException">Unsupported identity, page route or inferred join.</exception>
    /// <exception cref="InvalidOperationException">Missing reader mapping or already configured.</exception>
    public PostgresPerInputIndex<TResult> WatchMappedThrough<TSource, TParent>(
        Expression<Func<TSource, string>>? foreignKey = null, string? parentKeyColumn = null)
        where TSource : class where TParent : class
    {
        var child = ReadMapping<TSource>();
        var parent = ReadMapping<TParent>();
        var source = binding.Source<TSource>().ToString();
        var owner = binding.Source<TParent>().ToString();
        if (parent.Key.Length != 1 || !parent.Key[0].TryGetDirectFieldName(out var identity))
            throw new NotSupportedException("Mapped capture requires a single direct parent identity.");
        FieldPath path;
        if (foreignKey is null)
        {
            var join = binding.JoinKey<TSource, TParent>();
            if (join.ParentKey != identity)
                throw new NotSupportedException("The inferred join must target the mapped parent identity.");
            path = FieldPath.FromField(join.ForeignKey);
        }
        else
        {
            path = FieldPath.Capture(foreignKey, new ClrAuthoringContext().Shape<TSource>().ResolveMemberPath);
            if (!path.TryGetDirectFieldName(out _)) throw new ArgumentException("Select a direct lookup field.", nameof(foreignKey));
        }
        var key = parentKeyColumn ?? Column(parent, parent.Key[0]);
        _ = QuoteColumn(key);
        if (source == owner || sources.ContainsKey(source))
            throw new ArgumentException($"Duplicate capture source '{source}'.");
        WatchMapped<TParent>();
        Register<TSource>(null);
        mapped.Add(source, new(Relation(child), Column(child, path), owner, key));
        return this;
    }

    // Read column dependencies of ordinary views without parsing SQL or guessing from table names.
    // Hold the relation lock through trigger installation so a concurrent view rewrite cannot slip in.
    static async Task<(Writer[] Writers, string Fingerprint)> Discover(
        NpgsqlTransaction tx, MappedCapture capture, CancellationToken ct)
    {
        await using var guard = new NpgsqlCommand($"LOCK TABLE {capture.Relation} IN ACCESS SHARE MODE", tx.Connection, tx);
        await guard.ExecuteNonQueryAsync(ct);
        await using var query = new NpgsqlCommand("""
            WITH root AS (SELECT oid,relkind FROM pg_catalog.pg_class WHERE oid=pg_catalog.to_regclass($1)),
            dependencies AS (
                SELECT d.refclassid, d.refobjid, d.refobjsubid FROM root
                JOIN pg_catalog.pg_rewrite r ON r.ev_class=root.oid AND r.rulename='_RETURN'
                JOIN pg_catalog.pg_depend d ON d.classid='pg_rewrite'::regclass AND d.objid=r.oid
                WHERE root.relkind='v'
            ), refs AS (
                SELECT oid AS writer, 0 AS col FROM root WHERE relkind='r'
                UNION ALL
                SELECT refobjid, refobjsubid FROM dependencies CROSS JOIN root
                WHERE refclassid='pg_class'::regclass AND refobjid<>root.oid
            )
            SELECT n.nspname,c.relname,c.relkind::text,c.relhassubclass OR c.relrowsecurity,
                   array_agg(DISTINCT a.attname::text) FILTER (WHERE a.attnum IS NOT NULL),
                   CASE WHEN root.relkind='v' THEN pg_catalog.pg_get_viewdef(root.oid) ELSE '' END,
                   EXISTS (SELECT FROM dependencies WHERE refclassid='pg_proc'::regclass)
            FROM root CROSS JOIN refs JOIN pg_catalog.pg_class c ON c.oid=refs.writer
            JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                AND (a.attnum=refs.col OR root.relkind='r')
            GROUP BY n.nspname,c.relname,c.relkind,c.relhassubclass,c.relrowsecurity,root.oid,root.relkind
            ORDER BY n.nspname,c.relname
            """, tx.Connection, tx);
        query.Parameters.AddWithValue(capture.Relation);
        await using var reader = await query.ExecuteReaderAsync(ct);
        var writers = new List<Writer>();
        string definition = "";
        while (await reader.ReadAsync(ct))
        {
            var table = new SqlQualifiedTable(reader.GetString(0), reader.GetString(1)).ToSql(PostgresSqlDialect.Instance);
            if (reader.GetBoolean(6))
                throw new NotSupportedException($"View {capture.Relation} references a function with unverified dependencies. Bind physical watches explicitly.");
            if (reader.GetString(2) != "r" || reader.GetBoolean(3) || reader.IsDBNull(4))
                throw new NotSupportedException($"Unsupported dependency {table} of {capture.Relation}. Bind physical watches explicitly.");
            writers.Add(new(table, reader.GetFieldValue<string[]>(4)));
            definition = reader.GetString(5);
        }
        if (writers.Count == 0)
            throw new NotSupportedException($"No ordinary writer found for {capture.Relation}.");
        return (writers.ToArray(), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(definition))));
    }

    async Task<SortedDictionary<string, string>> ResolveMapped(NpgsqlTransaction tx, CancellationToken ct)
    {
        var definitions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var writers = new Dictionary<string, Writer[]>();
        foreach (var (shape, capture) in mapped)
        {
            var result = await Discover(tx, capture, ct);
            definitions.Add(shape, result.Fingerprint);
            writers.Add(shape, result.Writers);
        }
        foreach (var (shape, capture) in mapped)
        {
            if (capture.Owner is null)
            {
                if (mapped.Values.Any(m => m.Owner == shape)) continue;
                if (writers[shape] is not [var direct] || !direct.Columns.Contains(capture.Column))
                    throw new NotSupportedException($"Expected one writer of {capture.Relation} carrying '{capture.Column}'.");
                var required = new PostgresCatalogSchema([new(direct.Table,
                    [new(capture.Column, "text", true)], [], RequireDeterministicText: true)]);
                await required.ValidateProjectionAsync(tx, ct);
                sources[shape] = new(direct.Table, QuoteColumn(capture.Column));
                continue;
            }
            var parent = mapped[capture.Owner];
            var parentKey = capture.ParentKey ?? throw new InvalidOperationException("Missing owner key.");
            var candidates = writers[capture.Owner].Where(w => w.Columns.Contains(parent.Column)
                && w.Columns.Contains(parentKey)).ToArray();
            if (candidates is not [var owner])
                throw new NotSupportedException($"Expected one writer of {parent.Relation} carrying '{parent.Column}' and '{parentKey}'.");
            var dependencies = writers[shape].Concat(writers[capture.Owner].Where(w => w.Table != owner.Table)).ToArray();
            foreach (var writer in dependencies)
                if (!writer.Columns.Contains(capture.Column))
                    throw new NotSupportedException($"Dependency {writer.Table} needs '{capture.Column}'. Bind physical watches explicitly.");
            var tables = dependencies.Select(w => w.Table).ToArray();
            sources[capture.Owner] = new(owner.Table, QuoteColumn(parent.Column));
            sources[shape] = new(tables[0], QuoteColumn(capture.Column));
            mutable[shape] = new(capture.Owner, owner.Table, parentKey, parent.Column, capture.Column, tables);
        }
        var duplicates = WatchedTables().GroupBy(t => t).FirstOrDefault(group => group.Count() > 1);
        if (duplicates != null) throw new ArgumentException($"Multiple capture paths for {duplicates.Key}.");
        return definitions;
    }
}
