using Cohesive.Relations.Authoring;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresRootedTables<TRoot>
{
    RootedInputs<TRoot>? derived;
    readonly Dictionary<Type, (string Name, Delegate? Read)> inputBindings = [];

    /// <summary>Locate a physical relation from the input graph in this view's schema.</summary>
    public PostgresRootedTables<TRoot> Input<T>(string name,
        Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>>? read = null) where T : class
    {
        if (built || composition != null) throw new InvalidOperationException("The view is already bound.");
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        inputBindings.Add(typeof(T), (name, read));
        return this;
    }

    /// <summary>Freeze the input graph. Register its physical inputs before or after Derive, up to Open.</summary>
    public PostgresRootedTables<TRoot> Derive(RootedInputs<TRoot> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (built || composition != null || derived != null)
            throw new InvalidOperationException("The page plan is already bound.");
        inputs.Plan();
        derived = inputs;
        return this;
    }

    // Freeze paths at Derive, but resolve physical providers only after all registrations.
    void BindDerived<TDocument>(RootedRelation<TDocument> relation) where TDocument : class
    {
        var graph = derived;
        if (relation.Pair != null)
        {
            if (relation.Pair is not IRootedPair<TRoot> pair || derived != null || composition != null)
                throw new InvalidOperationException("A contextual relation supplies its own rooted inputs.");
            graph = pair.Compile(relation.Plan);
        }
        if (graph == null)
        {
            if (inputBindings.Count != 0)
                throw new InvalidOperationException("Derive the rooted input plan before opening the view.");
            return;
        }
        var required = graph.Plan().Select(step => step.Source).ToHashSet();
        var missing = required.Except(inputBindings.Keys).Select(t => t.Name).Order().ToArray();
        var extra = inputBindings.Keys.Except(required).Select(t => t.Name).Order().ToArray();
        if (missing.Length != 0 || extra.Length != 0)
            throw new ArgumentException($"Check Input<T> registrations before Open. Missing [{string.Join(", ", missing)}], unexpected [{string.Join(", ", extra)}].");
        if (graph.Outputs.Any(sources.Readers.ContainsKey))
            throw new ArgumentException("A derived traversal cannot also have a direct provider.");
        relation.ValidateDerivedBindings([.. sources.Readers.Keys, .. graph.Outputs]);
        var plan = new PagePlan(this, graph.Version);
        var execute = graph.Compile(new InputBinder(this, plan));
        plan.Read(page => execute(page));
        composition = plan;
    }

    sealed class InputBinder(PostgresRootedTables<TRoot> tables, PagePlan plan) : IRootedInputBinder<TRoot>
    {
        public ReadInput<TRoot, T, TKey> Bind<T, TKey>(RootedInputs<TRoot>.Source<T, TKey> source)
            where T : class where TKey : notnull
        {
            var (name, read) = tables.inputBindings[typeof(T)];
            // Source constructors fix TKey to string or an exact pair. Resolve that distinction
            // once when binding, before reading any page or installing the store.
            object input;
            if (read != null)
            {
                if (source.Second != null || source.Exclude != null)
                    throw new NotSupportedException("External inputs require a single key without a SQL exclusion.");
                input = plan.External(name, source.First.Compile(),
                    (Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>>)read);
            }
            else if (source.Second != null)
                input = plan.Pairs(name, source.First, source.Second);
            else
                input = plan.Table(name, source.First, source.Exclude);
            var typed = (PostgresPageInput<T, TKey>)input;
            return (page, keys) => ((PostgresRootPage<TRoot>)page).Fetch(typed, root => keys(root));
        }
    }
}
