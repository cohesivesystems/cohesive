using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Sql;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Bind a PostgreSQL rooted view over flat records with snake_case columns.</summary>
/// <remarks>See docs/PostgresRootedView.cs in the package for a complete typed binding.</remarks>
public static class PostgresRootedView
{
    /// <summary>Infer the root identity at Open. Uses the same grouped storage and indexed
    /// lookup requirements as the explicit key overload. Use an explicit key for manual Compose.</summary>
    public static PostgresRootedTables<T> ForIndexedSources<T>(NpgsqlConnection sql, string table,
        int roots, int sourceRows = 100, int concurrentReads = 4, int? dependencies = null,
        string schema = "public") where T : class
        => Indexed<T>(sql, table, null, roots, sourceRows, concurrentReads, dependencies, schema);

    /// <summary>Use grouped dependencies and indexed owner lookups. Requires a grouped store,
    /// indexed source keys and reliable delivery of both images of moves. Use For for other layouts.
    /// The default dependency budget is 32 times the larger of the root and source row limits.</summary>
    public static PostgresRootedTables<T> ForIndexedSources<T>(NpgsqlConnection sql, string table,
        Expression<Func<T, string>> key, int roots, int sourceRows = 100, int concurrentReads = 4,
        int? dependencies = null, string schema = "public") where T : class
    {
        ArgumentNullException.ThrowIfNull(key);
        return Indexed(sql, table, key, roots, sourceRows, concurrentReads, dependencies, schema);
    }

    static PostgresRootedTables<T> Indexed<T>(NpgsqlConnection sql, string table,
        Expression<Func<T, string>>? key, int roots, int sourceRows, int concurrentReads,
        int? dependencies, string schema) where T : class
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(roots);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceRows);
        var budget = dependencies ?? checked(32 * Math.Max(roots, sourceRows));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(budget);
        return new PostgresRootedTables<T>(sql, table, key, new(roots, sourceRows, budget, ConcurrentReads: concurrentReads), schema)
            .GroupDependenciesByRoot().UseSourceLookups();
    }

    /// <summary>Start a single-session table reader. The root key must be unique C-collated text.
    /// Ready tables share one batch. ConcurrentReads above one allows independent external providers to overlap it.</summary>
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
public sealed partial class PostgresRootedTables<TRoot> where TRoot : class
{
    readonly NpgsqlConnection sql;
    readonly string table;
    readonly string schema;
    string key => Column(rootIdentity ?? throw new InvalidOperationException("Open the view to resolve its root key."));
    Expression<Func<TRoot, string>>? rootIdentity;
    readonly RootedPageLimits limits;
    readonly RootedPageSources sources = new();
    delegate Task<Action<RelationQueryInMemorySources>> ReadResult(NpgsqlDataReader? rows, int limit, CancellationToken ct);
    sealed record TableRead(string Sql, ReadResult Read, TableBinding Binding);
    readonly Dictionary<Type, TableRead> tables = [];
    bool built;
    bool grouped;
    RootedChangeSource? changeSource;

    /// <summary>Declare how changes arrive across all bound inputs before opening the view.</summary>
    /// <param name="source">Invalidations or a complete source-ordered stream.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">Already declared or opened.</exception>
    /// <exception cref="ArgumentNullException">No source was supplied.</exception>
    public PostgresRootedTables<TRoot> ChangesFrom(RootedChangeSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (built || changeSource is not null)
            throw new InvalidOperationException("Declare the change source once before opening the view.");
        changeSource = source;
        return this;
    }

    /// <summary>Use one indexed dependency set per root. All views sharing the storage schema
    /// must use this layout. Existing stores require an explicit offline migration.</summary>
    public PostgresRootedTables<TRoot> GroupDependenciesByRoot()
    {
        if (built) throw new InvalidOperationException("The view is already bound.");
        grouped = true;
        return this;
    }

    internal PostgresRootedTables(NpgsqlConnection sql, string table, Expression<Func<TRoot, string>>? key,
        RootedPageLimits limits, string schema)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.ConcurrentReads);
        if (limits.SourceRows is <= 0 or int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(limits), "Allow room for one overflow row.");
        this.sql = sql;
        this.schema = schema;
        this.table = table;
        if (key != null) _ = Column(key);
        rootIdentity = key;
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

    /// <summary>Register a PostgreSQL input with a relation-inferred lookup.</summary>
    public PostgresRootedTables<TRoot> Table<T>(string table) where T : class => Input<T>(table);

    /// <summary>Register a table and check its single-key lookup at Open. A composite
    /// relation supplies both columns and supersedes this single-key selector.</summary>
    public PostgresRootedTables<TRoot> Table<T>(string table, Expression<Func<T, string>> lookup) where T : class
        => Register(new PhysicalInput<T>(table, null, null, Column(lookup)));

    PostgresRootedTables<TRoot> RegisterTable<T>(string table, string column) where T : class
    {
        var read = RecordReader<T>.Create();
        var query = $"select {string.Join(",", read.Columns.Select(Quote))} from {Quote(schema)}.{Quote(table)} " +
            $"where {Quote(column)}=any($1) limit $2";
        if (built) throw new InvalidOperationException("The view is already bound.");
        // Equal method-group delegates form a single provider group even when
        // independent Bind callbacks may run concurrently with this session.
        sources.Readers.Add(typeof(T), ReadTables);
        tables.Add(typeof(T), new(query, async (rows, limit, ct) =>
        {
            List<T> result = [];
            while (rows is not null && await rows.ReadAsync(ct).ConfigureAwait(false))
            {
                if (result.Count == limit)
                    throw new InvalidOperationException($"Reader for {typeof(T)} exceeded the source row limit.");
                result.Add(read.Map(rows));
            }
            return sources => sources.Bind(result);
        }, new TableBinding(table, column, read.Fields)));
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
    /// Derived reads require a unique traversal ID. Use a named Input for other sources.
    /// Page admission rejects over-budget results before publication. When ConcurrentReads
    /// exceeds one, callbacks must be independent of each other and the view connection.</summary>
    public PostgresRootedTables<TRoot> Bind<T>(Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> read)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(read);
        if (built) throw new InvalidOperationException("The view is already bound.");
        inputBindings.Add(typeof(T), new Callback<T>(read));
        return this;
    }

    /// <summary>Bind the relation and projected document identity to the configured providers.</summary>
    public PostgresRootedView<TRoot, TDocument> Open<TDocument>(string name, RootedRelation<TDocument> relation,
        Func<TDocument, string> documentId, NpgsqlDataSource? operatorDataSource = null,
        string? storageSchema = null) where TDocument : class
    {
        if (built) throw new InvalidOperationException("The view is already bound.");
        rootIdentity ??= RootedJoinCompiler<TRoot>.Field<TRoot>(relation.ChangeRoute<TRoot>().Key);
        BindInputs(relation);
        composition?.Validate();
        var reader = RecordReader<TRoot>.Create();
        var view = new PostgresRootedView<TRoot, TDocument>(sql, name, relation, sources, table, key,
            reader.Map, documentId, limits, schema, storageSchema, operatorDataSource: operatorDataSource)
        {
            ChangeSource = changeSource ?? RootedChangeSource.Invalidations,
            GroupDependenciesByRoot = grouped,
            Composition = composition,
            SourceStorage = (CompileSourceQueries(relation, reader.Fields), separateDocuments)
        };
        built = true;
        return view;
    }

    sealed record RecordReader<T>(string[] Columns, Dictionary<string, string> Fields, Func<NpgsqlDataReader, T> Map)
    {
        // Compile once per record type. Resolve names on the current result because root tables
        // can have additional columns and PostgreSQL column order need not match the constructor.
        static readonly Lazy<RecordReader<T>> Cached = new(Compile);
        internal static RecordReader<T> Create() => Cached.Value;

        static RecordReader<T> Compile()
        {
            if (typeof(T).GetConstructors() is not [var ctor] || ctor.GetParameters().Length == 0)
                throw new ArgumentException($"{typeof(T)} needs one public record constructor.");
            var row = Expression.Parameter(typeof(NpgsqlDataReader));
            var names = new List<string>();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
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
                if (property.PropertyType == typeof(string))
                {
                    var field = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;
                    if (!fields.TryAdd(field, name)) fields[field] = ""; // Ambiguous semantic name.
                }
                var ordinal = Expression.Call(row, nameof(NpgsqlDataReader.GetOrdinal), null, Expression.Constant(name));
                Expression value = Expression.Call(row, nameof(NpgsqlDataReader.GetFieldValue), [parameter.ParameterType], ordinal);
                if (nullability.Create(parameter).ReadState == NullabilityState.Nullable)
                    value = Expression.Condition(Expression.Call(row, nameof(NpgsqlDataReader.IsDBNull), null, ordinal),
                        Expression.Default(parameter.ParameterType), value);
                args.Add(value);
            }
            return new(names.ToArray(), fields, Expression.Lambda<Func<NpgsqlDataReader, T>>(Expression.New(ctor, args), row).Compile());
        }
    }
}
