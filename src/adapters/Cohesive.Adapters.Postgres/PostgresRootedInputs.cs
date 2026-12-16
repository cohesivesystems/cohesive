using Cohesive.Relations.Authoring;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresRootedTables<TRoot>
{
    Type[]? supplied;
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

    /// <summary>Lower a rooted input graph to the same bounded reads and change routes as Compose.</summary>
    public PostgresRootedTables<TRoot> Derive(RootedInputs<TRoot> inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var steps = inputs.Plan();
        if (!inputBindings.Keys.ToHashSet().SetEquals(steps.Select(step => step.Source)))
            throw new ArgumentException("Bind exactly the declared physical inputs before deriving the page plan.");
        var plan = Compose(inputs.Version);
        var execute = inputs.Compile(new InputBinder(this, plan));
        plan.Read(page => execute(page));
        supplied = inputs.Outputs.ToArray();
        return this;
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
