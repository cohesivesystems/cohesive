using System.Linq.Expressions;
using System.Text.Json;

namespace Cohesive.Relations.Authoring;

/// <summary>One physical read in dependency order. Multiple incoming paths share its key budget.</summary>
public sealed record RootedInputStep(Type Source, bool Many, IReadOnlyList<Type> Parents, int Paths);

internal sealed record ChildMatch<T>(string Id, T? Value) where T : class;

internal interface IRootedInputPage<TRoot> where TRoot : class
{
    IReadOnlyList<TRoot> Roots { get; }
    int PathRowLimit { get; }
    void Bind<T>(IEnumerable<T> rows) where T : class;
    void BindDerived<T>(IEnumerable<T> rows) where T : class;
    void BindMatches<T>(ChildMatch<T>[] matches) where T : class;
}

internal delegate Task<T[]> ReadInput<TRoot, T, TKey>(
    IRootedInputPage<TRoot> page, Func<TRoot, IEnumerable<TKey>> keys)
    where TRoot : class where T : class where TKey : notnull;

internal interface IRootedInputBinder<TRoot> where TRoot : class
{
    ReadHistory<TRoot, T> BindHistory<C, T>(History<C, T> history,
        RootedInputs<TRoot>.Source<C, string> children) where C : class where T : class;

    ReadInput<TRoot, T, TKey> Bind<T, TKey>(RootedInputs<TRoot>.Source<T, TKey> source)
        where T : class where TKey : notnull;
}

/// <summary>Declare rooted acquisition paths separately from physical bindings. Use pure selectors,
/// immutable rows and a new version whenever selector or projection semantics change.</summary>
public sealed partial class RootedInputs<TRoot> where TRoot : class
{
    readonly List<Node> nodes = [];
    readonly Dictionary<Type, Action<State>> outputs = [];
    readonly string version;
    Node[]? schedule;

    /// <summary>Start with one row per root.</summary>
    public RootedInputs(string version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        this.version = version;
        Root = new(this, null);
    }

    /// <summary>The starting point for independent paths.</summary>
    public Path<TRoot> Root { get; }

    internal sealed class State(IRootedInputPage<TRoot> page)
    {
        internal readonly IRootedInputPage<TRoot> Page = page;
        internal readonly Dictionary<object, object> Rows = [];
    }

    internal abstract class Node(Type type, bool many)
    {
        internal readonly Type Type = type;
        internal readonly bool Many = many;
        internal readonly List<Node?> Parents = [];
        internal abstract Func<State, Task> Compile(IRootedInputBinder<TRoot> binder);
        internal RootedInputStep Describe() => new(Type, Many,
            Parents.Select(p => p?.Type ?? typeof(TRoot)).Distinct().ToArray(), Parents.Count);
    }

    /// <summary>A typed row set retaining its root through every traversal.</summary>
    public sealed class Path<T> where T : class
    {
        internal readonly RootedInputs<TRoot> Graph;
        internal readonly Node? Producer;
        internal Path(RootedInputs<TRoot> graph, Node? producer) => (Graph, Producer) = (graph, producer);
        internal List<(TRoot Root, T Row)> Rows(State state) => (List<(TRoot, T)>)state.Rows[this];

        /// <summary>Left lookup. Missing references preserve the parent and yield a null target.</summary>
        public Path<R> Optional<U, R>(Source<U, string> target, Func<T, string?> key, Func<T, U?, R> select)
            where U : class where R : class =>
            target.Join(this, false, row => key(row) is { } id ? (true, id) : (false, ""), select);

        /// <summary>Left lookup on an exact pair. A missing component stops this path.</summary>
        public Path<R> Optional<U, R>(Source<U, (string, string)> target,
            Func<T, (string? First, string? Second)> key, Func<T, U?, R> select)
            where U : class where R : class =>
            target.Join(this, false, row => key(row) is (string a, string b)
                ? (true, (a, b)) : (false, default), select);

        /// <summary>Emit one row for each matching child, retaining the original root.</summary>
        public Path<R> Children<U, R>(Source<U, string> target, Func<T, string?> key, Func<T, U, R> select)
            where U : class where R : class =>
            target.Join(this, true, row => key(row) is { } id ? (true, id) : (false, ""),
                (parent, child) => select(parent, child!));
    }

    /// <summary>One physical relation, shared across all paths that refer to it.</summary>
    public sealed class Source<T, TKey> where T : class where TKey : notnull
    {
        internal readonly Expression<Func<T, string>> First;
        internal readonly Expression<Func<T, string>>? Second;
        internal readonly Expression<Func<T, bool>>? Exclude;
        readonly RootedInputs<TRoot> graph;
        readonly ReadNode node;
        internal readonly Func<T, TKey> identify;
        readonly List<Func<State, Dictionary<TRoot, List<TKey>>, Action<ILookup<TKey, T>>>> joins = [];

        internal Source(RootedInputs<TRoot> graph, bool many, Expression<Func<T, string>> first,
            Expression<Func<T, string>>? second, Expression<Func<T, bool>>? exclude, Func<T, TKey> identify)
        {
            (this.graph, First, Second, Exclude, this.identify) = (graph, first, second, exclude, identify);
            node = new(this, many);
            graph.CheckMutable();
            if (typeof(T) == typeof(TRoot) || graph.nodes.Any(n => n.Type == typeof(T)))
                throw new ArgumentException($"Declare {typeof(T)} only once and reuse its source.");
            graph.nodes.Add(node);
        }

        internal Path<R> Join<P, R>(Path<P> path, bool many, Func<P, (bool Present, TKey Key)> key,
            Func<P, T?, R> select) where P : class where R : class
        {
            graph.Check(path.Graph);
            if (many != node.Many) throw new ArgumentException($"Wrong cardinality for {typeof(T)}.");
            node.Parents.Add(path.Producer);
            var result = new Path<R>(graph, node);
            joins.Add((state, requests) =>
            {
                var parents = path.Rows(state);
                var keys = new (bool Present, TKey Key)[parents.Count];
                for (int i = 0; i < parents.Count; i++)
                {
                    var (root, row) = parents[i];
                    keys[i] = key(row);
                    if (keys[i].Present) requests[root].Add(keys[i].Key);
                }
                return matches =>
                {
                    List<(TRoot, R)> rows = [];
                    for (int i = 0; i < parents.Count; i++)
                    {
                        var (root, row) = parents[i];
                        var (present, id) = keys[i];
                        if (!many) Add(present ? matches[id].FirstOrDefault() : null);
                        else if (present)
                            foreach (var child in matches[id]) Add(child);

                        void Add(T? child)
                        {
                            if (rows.Count >= state.Page.PathRowLimit)
                                throw new InvalidOperationException(
                                    $"Path {typeof(P).Name} -> {typeof(T).Name} exceeded the derived row limit. " +
                                    $"Derived rows count per parent, including repeated keys and optional misses. " +
                                    $"Reduce the page or set RootedPageLimits.ExecutionRows to at least {rows.Count + 1} " +
                                    $"(currently {state.Page.PathRowLimit}).");
                            rows.Add((root, select(row, child)));
                        }
                    }
                    state.Rows.Add(result, rows);
                };
            });
            return result;
        }

        internal void Supply(RootedInputs<TRoot> owner)
        {
            graph.Check(owner);
            graph.outputs.Add(typeof(T), state => state.Page.Bind((T[])state.Rows[this]));
        }

        sealed class ReadNode(Source<T, TKey> source, bool many) : Node(typeof(T), many)
        {
            internal override Func<State, Task> Compile(IRootedInputBinder<TRoot> binder)
            {
                var read = binder.Bind(source);
                return async state =>
                {
                    var requests = new Dictionary<TRoot, List<TKey>>(ReferenceEqualityComparer.Instance);
                    foreach (var root in state.Page.Roots) requests.Add(root, []);
                    var project = source.joins.Select(join => join(state, requests)).ToArray();
                    var rows = await read(state.Page, root => requests[root]);
                    state.Rows.Add(source, rows);
                    var matches = rows.ToLookup(source.identify);
                    if (!Many && matches.Count != rows.Length)
                        throw new InvalidOperationException($"Duplicate lookup key in {typeof(T)}.");
                    foreach (var apply in project) apply(matches);
                };
            }
        }
    }

    /// <summary>Declare a unique text key.</summary>
    public Source<T, string> One<T>(Expression<Func<T, string>> key) where T : class =>
        new(this, false, key, null, null, key.Compile());

    /// <summary>Declare a unique pair of text fields.</summary>
    public Source<T, (string, string)> Pair<T>(Expression<Func<T, string>> first,
        Expression<Func<T, string>> second) where T : class
    {
        var a = first.Compile();
        var b = second.Compile();
        return new(this, false, first, second, null, row => (a(row), b(row)));
    }

    /// <summary>Declare child ownership and an optional exclusion flag applied to reads and change images.</summary>
    public Source<T, string> Many<T>(Expression<Func<T, string>> owner,
        Expression<Func<T, bool>>? exclude = null) where T : class =>
        new(this, true, owner, null, exclude, owner.Compile());

    /// <summary>Expose a path's projected rows to the rooted result relation.</summary>
    public void Supply<T>(Path<T> path) where T : class
    {
        Check(path.Graph);
        outputs.Add(typeof(T), state => state.Page.BindDerived(path.Rows(state).Select(pair => pair.Row)));
    }

    /// <summary>Expose the distinct fetched rows before path expansion.</summary>
    public void Supply<T, TKey>(Source<T, TKey> source) where T : class where TKey : notnull =>
        source.Supply(this);

    internal readonly HashSet<Type> Correlated = [];

    internal void SupplyMatches<T>(Path<ChildMatch<T>> path) where T : class
    {
        Check(path.Graph);
        Correlated.Add(typeof(T));
        outputs.Add(typeof(T), state => state.Page.BindMatches(
            path.Rows(state).Select(pair => pair.Row).Where(m => m.Value != null).ToArray()));
    }

    void Check(RootedInputs<TRoot> graph)
    {
        if (graph != this) throw new ArgumentException("Paths must belong to one rooted model.");
        CheckMutable();
    }

    void CheckMutable()
    {
        if (schedule != null) throw new InvalidOperationException("Rooted inputs are already compiled.");
    }

    /// <summary>Freeze the graph and inspect its batched read order. Reject cycles that would
    /// require multiple reads of a physical relation.</summary>
    public IReadOnlyList<RootedInputStep> Plan() => Order().Select(n => n.Describe()).ToArray();

    Node[] Order()
    {
        if (schedule != null) return schedule;
        if (nodes.Count == 0 || outputs.Count == 0 || nodes.Any(n => n.Parents.Count == 0))
            throw new InvalidOperationException("Declare outputs and a path to each input.");
        List<Node> ordered = [];
        while (ordered.Count != nodes.Count)
        {
            var next = nodes.FirstOrDefault(n => !ordered.Contains(n) &&
                n.Parents.All(p => p == null || ordered.Contains(p)));
            if (next == null) throw new InvalidOperationException("Cyclic input paths cannot share one bounded read.");
            ordered.Add(next);
        }
        return schedule = ordered.ToArray();
    }

    internal IEnumerable<Type> Outputs => outputs.Keys;
    internal string Version => JsonSerializer.Serialize(new { version,
        Steps = Order().Select(n => new { n.Type.FullName, n.Many, Parents = n.Parents.Select(p => p?.Type.FullName) }),
        Outputs = outputs.Keys.Select(t => t.FullName) });

    internal Func<IRootedInputPage<TRoot>, Task> Compile(IRootedInputBinder<TRoot> binder)
    {
        var reads = Order().Select(n => n.Compile(binder)).ToArray();
        return async page =>
        {
            var state = new State(page);
            state.Rows.Add(Root, page.Roots.Select(r => (r, r)).ToList());
            foreach (var read in reads) await read(state);
            foreach (var supply in outputs.Values) supply(state);
        };
    }
}
