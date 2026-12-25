using Cohesive.Relations.Execution;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

internal sealed record PageRoute(string Id, Func<object, string?> ChangeKey)
{
    internal Func<object, HistoryKey>? History { get; init; }
}

/// <summary>A source whose lookup and change keys have the same meaning. Created by a page plan.</summary>
public sealed class PostgresPageInput<T, TKey> where T : class where TKey : notnull
{
    internal readonly PageRoute Route;
    internal readonly Func<T, TKey> Key;
    internal readonly Func<TKey, string> Encode;
    internal readonly Func<NpgsqlConnection, TKey[], int, CancellationToken, Task<T[]>> Read;

    internal PostgresPageInput(PageRoute route, Func<T, TKey> key, Func<TKey, string> encode,
        Func<NpgsqlConnection, TKey[], int, CancellationToken, Task<T[]>> read)
        => (Route, Key, Encode, Read) = (route, key, encode, read);
}

/// <summary>One bounded root page. Await reads in dependency order. Every requested
/// key is tracked for its root, including keys with no matching row.</summary>
public sealed partial class PostgresRootPage<TRoot> : IRootedInputPage<TRoot> where TRoot : class
{
    readonly NpgsqlConnection sql;
    readonly RootedPageLimits limits;
    readonly CancellationToken token;
    readonly HashSet<PageRoute> pending;
    readonly Func<TRoot, string> identity;
    internal readonly RootedPageSources Sources = new();
    internal readonly HashSet<RootDependency> Dependencies = [];
    // History requests consume page capacity but reverse lookup uses current indexed sources.
    int historyRequests;
    internal int DependencyCount => Dependencies.Count + historyRequests;

    /// <summary>The current page's root records, in reader order.</summary>
    public IReadOnlyList<TRoot> Roots { get; }

    internal PostgresRootPage(NpgsqlConnection sql, IReadOnlyList<TRoot> roots, RootedPageSources sources,
        IEnumerable<PageRoute> routes, Func<TRoot, string> identity, RootedPageLimits limits, CancellationToken token)
    {
        this.sql = sql;
        Roots = roots;
        this.identity = identity;
        this.limits = limits;
        this.token = token;
        pending = [.. routes];
        foreach (var reader in sources.Readers) Sources.Readers.Add(reader.Key, reader.Value);
    }

    internal void Complete()
    {
        if (pending.Count != 0)
            throw new InvalidOperationException("Request every registered page input once. Use an empty key set for unused inputs.");
    }

    /// <summary>Read a unique lookup over the union of all paths. Duplicate result keys fail the page.</summary>
    public async Task<Dictionary<TKey, T>> Lookup<T, TKey>(PostgresPageInput<T, TKey> input,
        Func<TRoot, IEnumerable<TKey?>> keys) where T : class where TKey : notnull =>
        (await Fetch(input, keys)).ToDictionary(input.Key);

    /// <summary>Read children once and group by their owner key. Request every potential owner even when empty.</summary>
    public async Task<ILookup<TKey, T>> Children<T, TKey>(PostgresPageInput<T, TKey> input,
        Func<TRoot, IEnumerable<TKey?>> keys) where T : class where TKey : notnull =>
        (await Fetch(input, keys)).ToLookup(input.Key);

    int IRootedInputPage<TRoot>.PathRowLimit => limits.ExecutionRows;

    void IRootedInputPage<TRoot>.BindDerived<T>(IEnumerable<T> rows) =>
        Sources.BindDerived(rows);

    internal async Task<T[]> Fetch<T, TKey>(PostgresPageInput<T, TKey> input, Func<TRoot, IEnumerable<TKey?>> keys)
        where T : class where TKey : notnull
    {
        if (!pending.Remove(input.Route))
            throw new InvalidOperationException("Unregistered or repeated page input. Combine all paths in one read.");
        var requested = new HashSet<TKey>();
        var id = new RelationQueryInputId(input.Route.Id);
        foreach (var root in Roots)
        {
            var owner = identity(root);
            foreach (var key in keys(root))
            {
                token.ThrowIfCancellationRequested();
                if (key is null) continue;
                requested.Add(key);
                Dependencies.Add(new(owner, id, input.Encode(key)));
                if (DependencyCount > limits.Dependencies)
                    throw new InvalidOperationException("Page dependency limit exceeded.");
            }
        }
        if (requested.Count == 0) return [];
        var ordered = requested.OrderBy(input.Encode, StringComparer.Ordinal).ToArray();
        var rows = await input.Read(sql, ordered, checked(limits.SourceRows + 1), token);
        if (rows.Length > limits.SourceRows)
            throw new InvalidOperationException($"Reader for {typeof(T)} exceeded the source row limit.");
        if (rows.Any(row => !requested.Contains(input.Key(row))))
            throw new InvalidOperationException("Page reader returned a row outside the requested keys.");
        return rows;
    }

    /// <summary>Bind a shared lookup keyed by string row identity to a forward traversal.
    /// Only requested keys are exposed. The complete physical lookup retains its change routes.</summary>
    public void BindLookup<T>(IReadOnlyDictionary<string, T> rows) where T : class
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count > limits.SourceRows)
            throw new InvalidOperationException($"Reader for {typeof(T)} exceeded the source row limit.");
        var snapshot = rows.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        Sources.Bind<T>((keys, _) => Task.FromResult(keys.Where(snapshot.ContainsKey).Select(key => snapshot[key]).ToArray()));
    }

    void IRootedInputPage<TRoot>.BindMatches<T>(ChildMatch<T>[] matches)
    {
        Sources.Readers.Add(typeof(T), (_, _, _) =>
            Task.FromResult<Action<RelationQueryInMemorySources>[]>([sources => sources.BindMatches(matches)]));
    }

    /// <summary>Supply exactly one traversal's rows. Use BindLookup for a union of forward lookup keys.</summary>
    public void Bind<T>(IEnumerable<T> rows) where T : class
    {
        var snapshot = rows.Take(checked(limits.SourceRows + 1)).ToArray();
        if (snapshot.Length > limits.SourceRows)
            throw new InvalidOperationException($"Reader for {typeof(T)} exceeded the source row limit.");
        Sources.Bind<T>((_, _) => Task.FromResult(snapshot));
    }
}

public sealed partial class PostgresRootedTables<TRoot>
{
    PagePlan? composition;

    /// <summary>Compose typed sources before ordinary traversal evaluation. Change the version
    /// whenever application selectors, external providers or projection semantics change.</summary>
    public PagePlan Compose(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        if (built || composition != null || derived != null) throw new InvalidOperationException("The page plan is already bound.");
        return composition = new(this, version);
    }

    /// <summary>Registers physical inputs once per view. Each page receives isolated results and dependencies.</summary>
    public sealed partial class PagePlan
    {
        readonly PostgresRootedTables<TRoot> tables;
        readonly string version;
        readonly Func<TRoot, string> identity;
        readonly Dictionary<Type, PageRoute> routes = [];
        Func<PostgresRootPage<TRoot>, Task>? compose;
        internal IReadOnlyDictionary<Type, PageRoute> Routes => routes;
        internal string Fingerprint => JsonSerializer.Serialize(new[] { version, tables.schema, tables.table, tables.key }
            .Concat(routes.Values.Select(r => r.Id).Order(StringComparer.Ordinal)));

        internal PagePlan(PostgresRootedTables<TRoot> tables, string version)
        {
            this.tables = tables;
            this.version = version;
            identity = tables.rootIdentity?.Compile()
                ?? throw new InvalidOperationException("Manual Compose requires an explicit root key before Open.");
        }

        /// <summary>Supply a page function. Do not capture a session or cache results across calls.</summary>
        public void Read(Func<PostgresRootPage<TRoot>, Task> reader)
        {
            ArgumentNullException.ThrowIfNull(reader);
            if (tables.built || compose != null) throw new InvalidOperationException("Page reader already configured.");
            compose = reader;
        }

        internal void Validate()
        {
            if (compose == null || routes.Count == 0)
                throw new InvalidOperationException("A composed plan requires inputs and a page reader.");
            if (routes.Keys.Any(tables.sources.Readers.ContainsKey))
                throw new InvalidOperationException("Use one change route per physical input type.");
        }

        internal async Task<PostgresRootPage<TRoot>> Prepare(NpgsqlConnection sql, IReadOnlyList<TRoot> roots,
            RootedPageSources sources, CancellationToken token)
        {
            var page = new PostgresRootPage<TRoot>(sql, roots, sources, routes.Values, identity, tables.limits, token);
            await compose!(page);
            page.Complete();
            return page;
        }

        /// <summary>Read a SQL table by a direct key. An optional exclusion flag applies
        /// before the row limit and separately to both images of each change.</summary>
        public PostgresPageInput<T, string> Table<T>(string table, Expression<Func<T, string>> key,
            Expression<Func<T, bool>>? exclude = null) where T : class
        {
            var column = Column(key);
            var (positive, flag) = Exclusion(exclude);
            var predicate = $"{Quote(column)}=any($1)" + (flag == null ? "" : positive ? $" and {Quote(flag)}" : $" and not {Quote(flag)}");
            return Register<T, string>([positive ? "include" : "table", table, column, flag], key.Compile(), Text,
                Sql<T, string>(table, predicate, 2, keys => [keys]), exclude?.Compile());
        }

        static (bool Positive, string? Flag) Exclusion<T>(Expression<Func<T, bool>>? exclude)
        {
            string? flag = null;
            bool positive = false;
            if (exclude != null)
            {
                positive = exclude.Body is UnaryExpression { NodeType: ExpressionType.Not };
                var body = positive ? ((UnaryExpression)exclude.Body).Operand : exclude.Body;
                if (body is not MemberExpression { Member: PropertyInfo property } member ||
                    member.Expression != exclude.Parameters[0])
                    throw new ArgumentException("Select a direct Boolean flag.", nameof(exclude));
                flag = JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name);
            }
            return (positive, flag);
        }

        /// <summary>Read exact pairs of text keys. The two arrays are zipped in PostgreSQL.</summary>
        public PostgresPageInput<T, (string, string)> Pairs<T>(string table, Expression<Func<T, string>> first,
            Expression<Func<T, string>> second) where T : class
        {
            var left = Column(first);
            var right = Column(second);
            var a = first.Compile();
            var b = second.Compile();
            var predicate = $"({Quote(left)},{Quote(right)}) in (select * from unnest($1::text[], $2::text[]))";
            return Register<T, (string, string)>(["pair", table, left, right], row => (a(row), b(row)),
                pair => JsonSerializer.Serialize(new[] { Text(pair.Item1), Text(pair.Item2) }),
                Sql<T, (string, string)>(table, predicate, 3,
                    keys => [keys.Select(k => k.Item1).ToArray(), keys.Select(k => k.Item2).ToArray()]));
        }

        /// <summary>Bind an external provider with a durable source name and an overflow-inclusive take.</summary>
        public PostgresPageInput<T, string> External<T>(string name, Func<T, string> key,
            Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> read) where T : class
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentNullException.ThrowIfNull(read);
            return Register<T, string>(["external", name], key, Text, (_, keys, take, token) => read(keys, take, token));
        }

        // Separate descriptors prevent a user-supplied provider name colliding with an inferred ID.
        internal PostgresPageInput<T, string> Callback<T>(string id, Func<T, string> key,
            Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> read) where T : class =>
            Register<T, string>(["traversal", id], key, Text, (_, keys, take, token) => read(keys, take, token));

        static string Text(string key) => !string.IsNullOrEmpty(key) ? key :
            throw new InvalidOperationException("Expected a nonempty page lookup key.");

        PostgresPageInput<T, TKey> Register<T, TKey>(string?[] descriptor, Func<T, TKey> key, Func<TKey, string> encode,
            Func<NpgsqlConnection, TKey[], int, CancellationToken, Task<T[]>> read, Func<T, bool>? exclude = null)
            where T : class where TKey : notnull
        {
            ArgumentNullException.ThrowIfNull(key);
            if (tables.built || typeof(T) == typeof(TRoot)) throw new InvalidOperationException("Invalid page input.");
            var id = "page/" + JsonSerializer.Serialize(descriptor);
            if (routes.Values.Any(r => r.Id == id)) throw new ArgumentException("Duplicate page source.");
            var route = new PageRoute(id, image => exclude?.Invoke((T)image) == true ? null : encode(key((T)image)));
            routes.Add(typeof(T), route);
            return new(route, key, encode, read);
        }

        Func<NpgsqlConnection, TKey[], int, CancellationToken, Task<T[]>> Sql<T, TKey>(
            string table, string predicate, int limit, Func<TKey[], string[][]> parameters) where T : class
        {
            var reader = RecordReader<T>.Create();
            var query = $"select {string.Join(",", reader.Columns.Select(Quote))} from {Quote(tables.schema)}.{Quote(table)} " +
                $"where {predicate} limit ${limit}";
            return async (sql, keys, take, ct) =>
            {
                await using var command = new NpgsqlCommand(query, sql);
                foreach (var values in parameters(keys)) command.Parameters.AddWithValue(values);
                command.Parameters.AddWithValue(take);
                await using var rows = await command.ExecuteReaderAsync(ct);
                List<T> result = [];
                while (await rows.ReadAsync(ct)) result.Add(reader.Map(rows));
                return result.ToArray();
            };
        }
    }
}
