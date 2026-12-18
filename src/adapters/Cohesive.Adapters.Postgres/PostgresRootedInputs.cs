using System.Linq.Expressions;
using Cohesive.Relations.Authoring;

namespace Cohesive.Adapters.Postgres;

/// <summary>Create a bounded reader for the relation's single string lookup property at Open.</summary>
public delegate Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> RootedLookupProvider<T>(
    string name, Expression<Func<T, string>> key) where T : class;

public sealed partial class PostgresRootedTables<TRoot>
{
    RootedInputs<TRoot>? derived;
    readonly Dictionary<Type, IPhysicalInput> inputBindings = [];

    /// <summary>Register a SQL table or a preconfigured bounded reader. Open selects the direct,
    /// filtered or composite lookup from the relation. External readers support single keys only.</summary>
    public PostgresRootedTables<TRoot> Input<T>(string name,
        Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>>? read = null) where T : class
        => Register(new PhysicalInput<T>(name, read, null));

    /// <summary>Register an external provider that receives the inferred string key at Open.</summary>
    public PostgresRootedTables<TRoot> Input<T>(string name, RootedLookupProvider<T> provider) where T : class
        => Register(new PhysicalInput<T>(name, null, provider ?? throw new ArgumentNullException(nameof(provider))));

    PostgresRootedTables<TRoot> Register<T>(PhysicalInput<T> input) where T : class
    {
        if (built) throw new InvalidOperationException("The view is already bound.");
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Name);
        inputBindings.Add(typeof(T), input);
        return this;
    }

    void BindReader<T>(Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> read) where T : notnull
        => sources.Bind<T>((keys, ct) => read(keys, limits.SourceRows + 1, ct));

    interface IPhysicalInput
    {
        void BindDirect(PostgresRootedTables<TRoot> tables, RootedChangeRoute route);
    }

    // Bind also accepts value types. Only a class can participate in a derived page.
    sealed record Callback<T>(Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> Read)
        : IPhysicalInput where T : notnull
    {
        public void BindDirect(PostgresRootedTables<TRoot> tables, RootedChangeRoute route)
            => tables.BindReader(Read);
    }

    sealed record PhysicalInput<T>(string Name, Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>>? Read,
        RootedLookupProvider<T>? Provider, string? ExpectedColumn = null) : IPhysicalInput where T : class
    {
        public bool External => Read != null || Provider != null;

        public Func<IReadOnlyList<string>, int, CancellationToken, Task<T[]>> Reader(Expression<Func<T, string>> key)
            => Read ?? Provider!(Name, key) ?? throw new InvalidOperationException($"No reader for {Name}.");

        public void BindDirect(PostgresRootedTables<TRoot> tables, RootedChangeRoute route)
        {
            if (External)
            {
                var read = Read ?? Reader(RootedJoinCompiler<TRoot>.Field<T>(route.Key));
                tables.BindReader(read);
                return;
            }
            var column = Column(RecordReader<T>.Create().Fields, route.Key)
                ?? throw new ArgumentException($"No direct lookup column for {typeof(T)} at {route.Key}.");
            CheckColumn(column);
            tables.RegisterTable<T>(Name, column);
        }

        public void CheckColumn(string column)
        {
            if (ExpectedColumn != null && ExpectedColumn != column)
                throw new ArgumentException($"Table '{Name}' selects '{ExpectedColumn}' but the relation requires '{column}'.");
        }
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
    void BindInputs<TDocument>(RootedRelation<TDocument> relation) where TDocument : class
    {
        var graph = derived;
        if (!relation.Operations.IsEmpty)
        {
            if (derived != null || composition != null)
                throw new InvalidOperationException("A filtered or composite relation supplies its own rooted inputs.");
            graph = relation.CompileInputs<TRoot>();
        }
        // Only inputs consumed by the graph use the page plan. Keep independent
        // traversals on the batched reader, including shared forward lookups.
        var required = graph?.Plan().Select(step => step.Source).ToHashSet() ?? [];
        var missing = required.Except(inputBindings.Keys).Select(t => t.Name).Order().ToArray();
        if (missing.Length != 0)
            throw new ArgumentException($"Missing Input<T> registrations [{string.Join(", ", missing)}].");
        var direct = inputBindings.Keys.Except(required).ToArray();
        if (direct.Any(sources.Readers.ContainsKey))
            throw new ArgumentException("A physical input already has a direct reader.");
        if (graph != null)
        {
            if (graph.Outputs.Any(t => sources.Readers.ContainsKey(t) || direct.Contains(t)))
                throw new ArgumentException("A derived traversal cannot also have a direct provider.");
            relation.ValidateDerivedBindings([.. sources.Readers.Keys, .. direct, .. graph.Outputs], graph.Correlated);
        }
        else if (composition == null)
            relation.ValidatePageBindings([.. sources.Readers.Keys, .. direct]);

        foreach (var type in direct)
            inputBindings[type].BindDirect(this, relation.ChangeRoute(type));
        if (graph == null) return;
        var plan = new PagePlan(this, graph.Version);
        var execute = graph.Compile(new InputBinder<TDocument>(this, plan, relation));
        plan.Read(page => execute(page));
        composition = plan;
    }

    sealed class InputBinder<TDocument>(PostgresRootedTables<TRoot> tables, PagePlan plan,
        RootedRelation<TDocument> relation) : IRootedInputBinder<TRoot> where TDocument : class
    {
        public ReadHistory<TRoot, T> BindHistory<C, T>(History<C, T> history,
            RootedInputs<TRoot>.Source<C, string> children) where C : class where T : class
        {
            if (tables.inputBindings[typeof(C)] is not PhysicalInput<C> { External: false } child ||
                tables.inputBindings[typeof(T)] is not PhysicalInput<T> { External: false } versions)
                throw new NotSupportedException("AsOf requires PostgreSQL child and history tables.");
            if (versions.ExpectedColumn != null)
                throw new ArgumentException("Register a history table with Input<T>(name) to infer its partition.");
            return plan.HistoryReader(history, children, child.Name, versions.Name);
        }

        public ReadInput<TRoot, T, TKey> Bind<T, TKey>(RootedInputs<TRoot>.Source<T, TKey> source)
            where T : class where TKey : notnull
        {
            var registration = tables.inputBindings[typeof(T)];
            // Source constructors fix TKey to string or an exact pair. Resolve that distinction
            // once when binding, before reading any page or installing the store.
            object input;
            if (registration is Callback<T> callback)
            {
                RequireSingleKey();
                // Use the canonical traversal ID, never a CLR name or callback identity.
                string id;
                try
                {
                    id = relation.TraversalInput<T>().Value;
                }
                catch (ArgumentException error)
                {
                    throw new ArgumentException($"Use a named Input for {typeof(T)} without a unique traversal.", error);
                }
                input = plan.Callback(id, source.First.Compile(), callback.Read);
            }
            else
            {
                var binding = (PhysicalInput<T>)registration;
                if (binding.External)
                {
                    RequireSingleKey();
                    input = plan.External(binding.Name, source.First.Compile(), binding.Reader(source.First));
                }
                else if (source.Second != null)
                    input = plan.Pairs(binding.Name, source.First, source.Second);
                else
                {
                    binding.CheckColumn(Column(source.First));
                    input = plan.Table(binding.Name, source.First, source.Exclude);
                }
            }

            void RequireSingleKey()
            {
                if (source.Second != null || source.Exclude != null)
                    throw new NotSupportedException("External inputs require a single key without a SQL exclusion.");
            }

            var typed = (PostgresPageInput<T, TKey>)input;
            return (page, keys) => ((PostgresRootPage<TRoot>)page).Fetch(typed, root => keys(root));
        }
    }
}
