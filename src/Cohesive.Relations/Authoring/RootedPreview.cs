using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using LookupKey = (string First, string? Second);

namespace Cohesive.Relations.Authoring;

/// <summary>Sample tables shared across plans by default. Opt in to empty defaults for omitted inputs.</summary>
public sealed class RootedSamples
{
    internal readonly Dictionary<Type, ITable> Tables = [];
    internal bool IsShared { get; private init; } = true;

    /// <summary>Create a dataset for multiple plans. Each preview selects its own physical
    /// inputs. Register each table once, including explicit empty tables for required inputs.
    /// Equivalent to the default constructor.</summary>
    /// <returns>A sample set that accepts the union of the plans' inputs.</returns>
    public static RootedSamples Shared() => new();

    /// <summary>Reject sample tables unrelated to the plan, as in the original preview API.</summary>
    /// <returns>A sample set for checking an exact table inventory.</returns>
    public static RootedSamples Strict() => new() { IsShared = false };

    internal bool FillMissing { get; private set; }

    /// <summary>Treat omitted physical inputs as empty for each preview. Explicit tables
    /// still take precedence. No inferred tables are added to the shared dataset.</summary>
    /// <returns>This sample set.</returns>
    public RootedSamples EmptyRemaining()
    {
        FillMissing = true;
        return this;
    }

    internal RootedPageLimits InferLimits(int roots)
    {
        // Allow a parent to contribute a row even for a miss. Leave headroom for
        // small samples with many traversals, but bound unexpected fan-out.
        const int ceiling = 100_000;
        long size = Math.Min(ceiling, roots + Tables.Values.Sum(table => (long)table.Count));
        int budget = (int)Math.Clamp(size * size, 1024, ceiling);
        return new(Math.Max(1, roots), budget, budget);
    }

    /// <summary>Register one table of immutable sample rows, including any unrelated rows.</summary>
    /// <typeparam name="T">Physical row type.</typeparam>
    /// <param name="rows">Complete sample data. Only matching rows count toward read limits.</param>
    /// <returns>This sample set.</returns>
    /// <exception cref="ArgumentException">The type was already registered.</exception>
    public RootedSamples Add<T>(params T[] rows) where T : class
    {
        ArgumentNullException.ThrowIfNull(rows);
        Tables.Add(typeof(T), new Table<T>([.. rows]));
        return this;
    }

    internal interface ITable
    {
        int Count { get; }
        Func<object, LookupKey?> Bind(RootedPageSources sources, RootedChangeRoute route);
    }

    internal sealed class Table<T>(T[] rows) : ITable where T : class
    {
        public int Count => rows.Length;
        internal T[] Rows => rows;

        public Func<object, LookupKey?> Bind(RootedPageSources sources, RootedChangeRoute route)
        {
            var key = RootedJoinCompiler<T>.Field<T>(route.Key).Compile();
            sources.Bind<T>((keys, token) =>
            {
                var requested = keys.ToHashSet(StringComparer.Ordinal);
                return Task.FromResult(rows.Where(row => requested.Contains(key(row))).ToArray());
            });
            return row => (key((T)row), null);
        }
    }
}

/// <summary>One distinct physical lookup per root, including absent targets.</summary>
/// <param name="Root">Root identity within this page.</param>
/// <param name="Source">Physical input type.</param>
/// <param name="Key">First field and optional second field in declaration order.</param>
public sealed record RootedLookup(string Root, Type Source, LookupKey Key)
{
    /// <summary>Requested instant for an effective-dated lookup.</summary>
    public long? AsOf { get; init; }
    /// <summary>Start of the current winner, absent for a miss or an ordinary lookup.</summary>
    public long? EffectiveFrom { get; init; }
}

/// <summary>Documents and physical dependencies for a single offline sample page.</summary>
/// <typeparam name="TResult">Projected document type.</typeparam>
public sealed class RootedPreview<TResult> where TResult : class
{
    readonly Dictionary<Type, Func<object, LookupKey?>> selectors;
    readonly Dictionary<Type, Func<object, HistoryKey>> histories;
    readonly Type rootType;
    readonly bool shared;

    internal RootedPreview(Type rootType, bool shared, IReadOnlyList<TResult> rows, HashSet<RootedLookup> lookups,
        Dictionary<Type, Func<object, LookupKey?>> selectors, Dictionary<Type, Func<object, HistoryKey>> histories)
    {
        this.rootType = rootType;
        this.shared = shared;
        Rows = rows;
        Lookups = lookups.ToArray();
        this.selectors = selectors;
        this.histories = histories;
    }

    /// <summary>Projected documents from the compiled page reader.</summary>
    public IReadOnlyList<TResult> Rows { get; }
    /// <summary>Physical requests before deduplication across roots.</summary>
    public IReadOnlyList<RootedLookup> Lookups { get; }

    /// <summary>Match both change images against this page's physical requests, including misses.
    /// Shared previews return no roots for unrelated physical inputs, even without a sample table.
    /// This does not query other pages or simulate a persistent index.</summary>
    /// <typeparam name="T">Physical lookup input type.</typeparam>
    /// <param name="before">Old row, or null for insertion.</param>
    /// <param name="after">New row, or null for deletion.</param>
    /// <returns>Distinct matching root IDs in ordinal order.</returns>
    /// <exception cref="ArgumentException">Both images are absent, the change is a root row,
    /// or a strict preview received an unrelated type.</exception>
    public string[] AffectedRoots<T>(T? before, T? after) where T : class
    {
        if (before == null && after == null) throw new ArgumentException("Supply a change image.");
        if (!selectors.TryGetValue(typeof(T), out var key))
        {
            if (typeof(T) == rootType)
                throw new ArgumentException("AffectedRoots requires a lookup change, not a root row.");
            // Preview has already bound every required physical input, including empty tables.
            if (shared) return [];
            throw new ArgumentException($"No sample table for {typeof(T)}.");
        }
        if (histories.TryGetValue(typeof(T), out var version))
        {
            // A later current winner closes the changed interval before the requested instant.
            var changes = HistoryKey.Windows(before, after, version);
            return Lookups.Where(l => l.Source == typeof(T) && changes.Any(v =>
                l.Key == (v.First, v.Second) && l.AsOf >= v.At && !(l.AsOf >= v.End) && !(l.EffectiveFrom > v.At)))
                .Select(l => l.Root).Distinct().Order(StringComparer.Ordinal).ToArray();
        }
        var oldKey = before == null ? null : key(before);
        var newKey = after == null ? null : key(after);
        return Lookups.Where(l => l.Source == typeof(T) && (l.Key == oldKey || l.Key == newKey))
            .Select(l => l.Root).Distinct().Order(StringComparer.Ordinal).ToArray();
    }
}

public sealed partial class RootedRelation<TResult>
{
    /// <summary>Preview a small sample with inferred bounds. Use explicit limits for
    /// large fan-outs or to check production budgets.</summary>
    /// <typeparam name="TRoot">Declared root type.</typeparam>
    /// <param name="roots">Selected root rows.</param>
    /// <param name="samples">Physical sample tables.</param>
    /// <returns>Projected documents and physical lookups.</returns>
    public Task<RootedPreview<TResult>> PreviewAsync<TRoot>(IReadOnlyList<TRoot> roots,
        RootedSamples samples) where TRoot : class
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(samples);
        return PreviewAsync(roots, samples, samples.InferLimits(roots.Count));
    }

    /// <summary>Run derived acquisition, correlation and projection offline. Supply one immutable
    /// page and one sample table per physical input. No provider, SQL or persistence is exercised.</summary>
    /// <typeparam name="TRoot">Declared root type.</typeparam>
    /// <param name="roots">Selected root rows.</param>
    /// <param name="samples">Physical rows keyed by their CLR type. Use <see cref="RootedSamples.Strict"/> to reject unrelated inputs.</param>
    /// <param name="limits">Bounds for the sample page and its evaluation.</param>
    /// <param name="cancellationToken">Cancels acquisition or evaluation.</param>
    /// <returns>Documents, requested keys and page-local change matching.</returns>
    /// <exception cref="ArgumentException">Invalid bindings, roots or limits.</exception>
    /// <exception cref="InvalidOperationException">Nonunique lookup or page budget exceeded.</exception>
    public async Task<RootedPreview<TResult>> PreviewAsync<TRoot>(IReadOnlyList<TRoot> roots,
        RootedSamples samples, RootedPageLimits limits, CancellationToken cancellationToken = default)
        where TRoot : class
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(limits);
        cancellationToken.ThrowIfCancellationRequested();
        if (roots.Count > limits.Roots)
            throw new ArgumentException($"Preview received {roots.Count} roots. RootedPageLimits.Roots is {limits.Roots}.", nameof(roots));
        var page = new SamplePage<TRoot>(roots, samples, limits, cancellationToken)
        { Identity = RootedJoinCompiler<TRoot>.Field<TRoot>(ChangeRoute<TRoot>().Key).Compile() };
        var graph = Operations.IsEmpty ? null : CompileInputs<TRoot>();
        if (graph != null) await graph.Compile(page)(page);
        Dictionary<RelationQueryInputId, Type> direct = [];
        foreach (var (type, table) in samples.Tables)
        {
            if (page.Selectors.ContainsKey(type)) continue;
            // Derived inputs were bound by the graph above. Only direct traversals remain.
            if (samples.IsShared && (!sourceTypes.TryGetValue(type, out var shape)
                || !PageTraversals.Any(edge => edge.ResultShape == shape)))
                continue;
            BindDirect(type, table);
        }
        if (samples.FillMissing)
        {
            // Derived paths have already installed their own readers. Only direct
            // traversal types lack a generic binder at this point.
            foreach (var (type, shape) in sourceTypes)
                if (!page.Sources.Readers.ContainsKey(type) && PageTraversals.Any(t => t.ResultShape == shape))
                    BindDirect(type, (RootedSamples.ITable)Activator.CreateInstance(
                        typeof(RootedSamples.Table<>).MakeGenericType(type), [Array.CreateInstance(type, 0)])!);
        }

        void BindDirect(Type type, RootedSamples.ITable table)
        {
            var route = ChangeRoute(type);
            direct.Add(route.Input, type);
            page.Selectors.Add(type, table.Bind(page.Sources, route));
        }
        if (graph != null) ValidateDerivedBindings(page.Sources.Readers.Keys, graph.Correlated);
        if (page.Requests.Count >= limits.Dependencies)
            throw new InvalidOperationException("Page dependency limit exceeded.");
        var result = await ReadPageAsync(roots, page.Sources,
            limits with { Dependencies = limits.Dependencies - page.Requests.Count },
            direct.ContainsKey, cancellationToken);
        foreach (var dep in result.Dependencies)
            page.Requests.Add(new(dep.Root, direct[dep.Input], (dep.Key, null)));
        return new(typeof(TRoot), samples.IsShared, result.Rows, page.Requests, page.Selectors, page.Histories);
    }

    sealed class SamplePage<R>(IReadOnlyList<R> roots, RootedSamples samples, RootedPageLimits limits,
        CancellationToken token) : IRootedInputPage<R>, IRootedInputBinder<R> where R : class
    {
        internal readonly RootedPageSources Sources = new();
        internal readonly HashSet<RootedLookup> Requests = [];
        internal readonly Dictionary<Type, Func<object, LookupKey?>> Selectors = [];
        public IReadOnlyList<R> Roots => roots;
        public int PathRowLimit => limits.ExecutionRows;

        public void BindDerived<T>(IEnumerable<T> rows) where T : class =>
            Sources.BindDerived(rows);

        public void Bind<T>(IEnumerable<T> rows) where T : class
        {
            var snapshot = rows.ToArray();
            Sources.Bind<T>((_, _) => Task.FromResult(snapshot));
        }

        public void BindMatches<T>(ChildMatch<T>[] matches) where T : class =>
            Sources.Readers.Add(typeof(T), (_, _, _) =>
                Task.FromResult<Action<RelationQueryInMemorySources>[]>([s => s.BindMatches(matches)]));

        internal readonly Dictionary<Type, Func<object, HistoryKey>> Histories = [];

        public ReadHistory<R, T> BindHistory<C, T>(History<C, T> history, RootedInputs<R>.Source<C, string> children)
            where C : class where T : class
        {
            if (!samples.Tables.TryGetValue(typeof(T), out var table) && !samples.FillMissing)
                throw new ArgumentException($"Missing sample table for {typeof(T)}.");
            Selectors.Add(typeof(T), static _ => null);
            Histories.Add(typeof(T), row => history.Version((T)row));
            return (_, requests) =>
            {
                var timelines = new Dictionary<LookupKey, SortedList<long, T>>();
                foreach (var row in (table as RootedSamples.Table<T>)?.Rows ?? [])
                {
                    token.ThrowIfCancellationRequested();
                    var v = history.Version(row);
                    if (!timelines.TryGetValue((v.First, v.Second), out var entries))
                        timelines[(v.First, v.Second)] = entries = new();
                    if (!entries.TryAdd(v.At, row))
                        throw new InvalidOperationException($"Duplicate effective start for {typeof(T)}.");
                }
                Dictionary<HistoryKey, T> winners = [];
                foreach (var (root, key) in requests)
                {
                    token.ThrowIfCancellationRequested();
                    long? start = null;
                    if (timelines.TryGetValue((key.First, key.Second), out var entries))
                    {
                        int lo = 0, hi = entries.Count;
                        while (lo < hi)
                        {
                            int mid = lo + (hi - lo) / 2;
                            if (entries.Keys[mid] <= key.At) lo = mid + 1;
                            else hi = mid;
                        }
                        if (lo > 0)
                        {
                            start = entries.Keys[lo - 1];
                            // Keep the predecessor start even for a gap so it still masks older changes.
                            var candidate = entries.Values[lo - 1];
                            if (!(key.At >= history.Version(candidate).End))
                                winners[key] = candidate;
                        }
                    }
                    Requests.Add(new(Identity(root), typeof(T), (key.First, key.Second))
                        { AsOf = key.At, EffectiveFrom = start });
                }
                if (winners.Count > limits.SourceRows)
                    throw RootedPageLimits.SourceOverflow(typeof(T), winners.Count, limits.SourceRows);
                return Task.FromResult(winners);
            };
        }

        public ReadInput<R, T, K> Bind<T, K>(RootedInputs<R>.Source<T, K> source)
            where T : class where K : notnull
        {
            if (!samples.Tables.TryGetValue(typeof(T), out var table))
            {
                if (!samples.FillMissing)
                    throw new ArgumentException($"Missing sample table for {typeof(T)}.");
                table = new RootedSamples.Table<T>([]);
            }
            var exclude = source.Exclude?.Compile();
            static LookupKey Lookup(K key) => key switch
            {
                string single => (single, null),
                ValueTuple<string, string> pair => pair,
                _ => throw new ArgumentException($"Invalid key for {typeof(T)}.")
            };
            Selectors.Add(typeof(T), row => exclude?.Invoke((T)row) == true ? null : Lookup(source.identify((T)row)));
            return (_, keys) =>
            {
                token.ThrowIfCancellationRequested();
                HashSet<K> requested = [];
                foreach (var root in roots)
                foreach (var key in keys(root))
                {
                    requested.Add(key);
                    Requests.Add(new(Identity(root), typeof(T), Lookup(key)));
                    if (Requests.Count > limits.Dependencies)
                        throw new InvalidOperationException("Page dependency limit exceeded.");
                }
                var rows = ((RootedSamples.Table<T>)table).Rows.Where(row =>
                    exclude?.Invoke(row) != true && requested.Contains(source.identify(row))).ToArray();
                if (rows.Length > limits.SourceRows)
                    throw RootedPageLimits.SourceOverflow(typeof(T), rows.Length, limits.SourceRows);
                return Task.FromResult(rows);
            };
        }

        internal required Func<R, string> Identity { get; init; }
    }
}
