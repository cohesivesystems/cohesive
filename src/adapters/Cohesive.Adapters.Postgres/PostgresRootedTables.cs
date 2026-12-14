using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Cohesive.Adapters.Sql;
using Cohesive.Model.Authoring;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Bind a PostgreSQL rooted view over flat records with snake_case columns.</summary>
public static class PostgresRootedView
{
    /// <summary>Start a single-session, sequential reader. The root key must be unique C-collated text.
    /// Use the explicit PostgresRootedView constructor for other mappings or parallel providers.</summary>
    public static PostgresRootedTables<T> For<T>(NpgsqlConnection sql, string table,
        Expression<Func<T, string>> key, RootedPageLimits limits, string schema = "public") where T : class =>
        new(sql, table, key ?? throw new ArgumentNullException(nameof(key)), limits, schema);

    /// <summary>Infer the unique C-collated text root column from the relation when opening the view.</summary>
    public static PostgresRootedTables<T> For<T>(NpgsqlConnection sql, string table,
        RootedPageLimits limits, string schema = "public") where T : class =>
        new(sql, table, null, limits, schema);
}

/// <summary>Single-use binding for one view. Record constructor parameters map by CLR property name.
/// Each table lookup consumes the page budget, including one extra row to detect incomplete input.</summary>
public sealed class PostgresRootedTables<TRoot> where TRoot : class
{
    readonly NpgsqlConnection sql;
    readonly string table;
    readonly string schema;
    readonly string? key;
    readonly RootedPageLimits limits;
    readonly RootedPageSources sources = new();
    delegate Task<Action<RelationQueryInMemorySources>> ReadResult(NpgsqlDataReader? rows, int limit, CancellationToken ct);
    sealed record TableRead(string Sql, Func<RootedChangeRoute, string>? Infer, ReadResult Read);
    readonly Dictionary<Type, TableRead> tables = [];
    bool built;

    internal PostgresRootedTables(NpgsqlConnection sql, string table, Expression<Func<TRoot, string>>? key,
        RootedPageLimits limits, string schema)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.ConcurrentReads != 1)
            throw new ArgumentException("Readers on a shared PostgreSQL session must run sequentially.", nameof(limits));
        if (limits.SourceRows is <= 0 or int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(limits), "Allow room for one overflow row.");
        this.sql = sql;
        this.schema = schema;
        this.table = table;
        this.key = key is null ? null : Column(key);
        this.limits = limits;
    }

    static string Column<T>(Expression<Func<T, string>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Body is not MemberExpression { Member: PropertyInfo property } member ||
            member.Expression != selector.Parameters[0])
            throw new ArgumentException("Select one direct string property.", nameof(selector));
        return JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name);
    }

    static string Quote(string value) => PostgresSqlDialect.Identifier(value).ToSql(PostgresSqlDialect.Instance);

    /// <summary>Read records by target ID or inverse owner ID in a single bounded array lookup.</summary>
    public PostgresRootedTables<TRoot> Table<T>(string table, Expression<Func<T, string>> lookup) where T : class =>
        AddTable<T>(table, Column(lookup));

    /// <summary>Infer the target identity or inverse owner column from the traversal at Open.</summary>
    public PostgresRootedTables<TRoot> Table<T>(string table) where T : class => AddTable<T>(table, null);

    PostgresRootedTables<TRoot> AddTable<T>(string table, string? column) where T : class
    {
        var read = RecordReader<T>.Create();
        var select = $"select {string.Join(",", read.Columns.Select(Quote))} from {Quote(schema)}.{Quote(table)} ";
        string Query(string key) => $"{select}where {Quote(key)}=any($1) limit $2";
        if (built) throw new InvalidOperationException("The view is already bound.");
        sources.Readers.Add(typeof(T), ReadTables);
        tables.Add(typeof(T), new(column is null ? "" : Query(column),
            column is null ? route => Query(read.LookupColumn(route, root: false)) : null, async (rows, limit, ct) =>
        {
            List<T> result = [];
            while (rows is not null && await rows.ReadAsync(ct).ConfigureAwait(false))
            {
                if (result.Count == limit)
                    throw new InvalidOperationException($"Reader for {typeof(T)} exceeded the source row limit.");
                result.Add(read.Map(rows));
            }
            return sources => sources.Bind(result);
        }));
        return this;
    }

    async Task<Action<RelationQueryInMemorySources>[]> ReadTables(int limit, RootedPageSources.Lookup[] requests,
        CancellationToken ct)
    {
        await using var batch = new NpgsqlBatch(sql);
        foreach (var request in requests)
        {
            if (request.Keys.Length == 0) continue;
            var command = new NpgsqlBatchCommand(tables[request.Type].Sql);
            command.Parameters.AddWithValue(request.Keys);
            command.Parameters.AddWithValue(checked(limit + 1));
            batch.BatchCommands.Add(command);
        }
        await using var rows = batch.BatchCommands.Count == 0 ? null : await batch.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var admissions = new Action<RelationQueryInMemorySources>[requests.Length];
        // Empty key sets admit empty typed sources without consuming a result set.
        var first = true;
        for (var i = 0; i < requests.Length; i++)
        {
            var request = requests[i];
            var hasKeys = request.Keys.Length > 0;
            if (hasKeys)
            {
                if (!first && !await rows!.NextResultAsync(ct).ConfigureAwait(false))
                    throw new InvalidOperationException("Missing table lookup result.");
                first = false;
            }
            admissions[i] = await tables[request.Type].Read(hasKeys ? rows : null, limit, ct).ConfigureAwait(false);
        }
        return admissions;
    }

    /// <summary>Bind a non-table reader. Apply the supplied take value including the overflow row.
    /// Page admission rejects over-budget results before publication.</summary>
    public PostgresRootedTables<TRoot> Bind<T>(Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> read)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(read);
        if (built) throw new InvalidOperationException("The view is already bound.");
        sources.Bind<T>((keys, ct) => read(keys, limits.SourceRows + 1, ct));
        return this;
    }

    /// <summary>Bind the relation and projected document identity to the configured providers.</summary>
    public PostgresRootedView<TRoot, TDocument> Open<TDocument>(string name, RootedRelation<TDocument> relation,
        Func<TDocument, string> documentId, NpgsqlDataSource? operatorDataSource = null,
        string? storageSchema = null) where TDocument : class
    {
        if (built) throw new InvalidOperationException("The view is already bound.");
        var reader = RecordReader<TRoot>.Create();
        ArgumentNullException.ThrowIfNull(relation);
        var rootKey = key ?? reader.LookupColumn(relation.ChangeRoute<TRoot>(), root: true);
        foreach (var (type, lookup) in tables)
            if (lookup.Infer is { } infer)
                tables[type] = lookup with { Sql = infer(relation.ChangeRoute(type)) };
        var view = new PostgresRootedView<TRoot, TDocument>(sql, name, relation, sources, table, rootKey,
            reader.Map, documentId, limits, schema, storageSchema, operatorDataSource: operatorDataSource);
        built = true;
        return view;
    }

    sealed record RecordReader<T>(string[] Columns, Func<NpgsqlDataReader, T> Map)
    {
        // Compile once per record type. Resolve names on the current result because root tables
        // can have additional columns and PostgreSQL column order need not match the constructor.
        static readonly Lazy<RecordReader<T>> Cached = new(Compile);
        internal static RecordReader<T> Create() => Cached.Value;

        internal string LookupColumn(RootedChangeRoute route, bool root)
        {
            if ((route.Direction is null) != root || !route.Key.TryGetDirectFieldName(out var field))
                throw new ArgumentException($"Expected a direct {(root ? "root" : "traversal")} key for {typeof(T)}.");
            // Semantic field names may be renamed in JSON. SQL follows the record constructor.
            var matches = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => DefaultClrTypeRefMapper.GetSerializedMemberName(p) == field).ToArray();
            if (matches is [var property] && property.PropertyType == typeof(string))
            {
                var column = JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name);
                if (Columns.Contains(column)) return column;
            }
            throw new ArgumentException($"Cannot infer a string column for {typeof(T)} field '{field}'. Supply a selector.");
        }

        static RecordReader<T> Compile()
        {
            if (typeof(T).GetConstructors() is not [var ctor] || ctor.GetParameters().Length == 0)
                throw new ArgumentException($"{typeof(T)} needs one public record constructor.");
            var row = Expression.Parameter(typeof(NpgsqlDataReader));
            var names = new List<string>();
            var args = new List<Expression>();
            var nullability = new NullabilityInfoContext();
            foreach (var parameter in ctor.GetParameters())
            {
                var property = typeof(T).GetProperty(parameter.Name!, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (property?.PropertyType != parameter.ParameterType)
                    throw new ArgumentException($"{typeof(T)} needs a matching property for {parameter.Name}.");
                var name = JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name);
                if (names.Contains(name))
                    throw new ArgumentException($"Duplicate PostgreSQL column '{name}' for {typeof(T)}.");
                names.Add(name);
                var ordinal = Expression.Call(row, nameof(NpgsqlDataReader.GetOrdinal), null, Expression.Constant(name));
                Expression value = Expression.Call(row, nameof(NpgsqlDataReader.GetFieldValue), [parameter.ParameterType], ordinal);
                if (nullability.Create(parameter).ReadState == NullabilityState.Nullable)
                    value = Expression.Condition(Expression.Call(row, nameof(NpgsqlDataReader.IsDBNull), null, ordinal),
                        Expression.Default(parameter.ParameterType), value);
                args.Add(value);
            }
            return new(names.ToArray(), Expression.Lambda<Func<NpgsqlDataReader, T>>(Expression.New(ctor, args), row).Compile());
        }
    }
}
