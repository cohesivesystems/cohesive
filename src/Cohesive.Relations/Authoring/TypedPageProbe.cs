using System.Linq.Expressions;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    // Benchmark only. Force the path or fail: no silent fallback that would contaminate measurements.
    // Assumes trusted immutable positional records with ordinary CLR names and string Id.
    internal bool ProbeTypedPages { get; set; } =
        AppContext.TryGetSwitch("Cohesive.Experiment.TypedPages", out var enabled) && enabled;
    readonly Lazy<TypedPlan> typedPlan;

    sealed class TypedPlan
    {
        readonly Dictionary<ValueBindingId, int> slots = [];
        readonly Dictionary<ValueBindingId, Func<object, string>> identities = [];
        readonly Dictionary<ValueBindingId, Func<object, string?>> references = [];
        readonly Branch parent;
        readonly Branch[] children;
        readonly Func<object?[], object> construct;
        readonly Child[] collections;
        sealed record Child(Type Element, Func<object?[], object> Create, Func<object, int>? Rank);

        internal TypedPlan(RootedRelation<TResult> relation, NestedQueryResultAssembly assembly,
            Branch parent, Branch[] children)
        {
            this.parent = parent;
            this.children = children;
            var types = new Dictionary<ValueBindingId, Type>();
            var contract = relation.Plan.InputContract;
            Register(parent.Start, contract.Sources.Single().Shape);
            foreach (var edge in contract.Traversals)
                Register(edge.Result, edge.ResultShape);
            foreach (var edge in contract.Traversals)
            {
                var source = edge.Input.Direction == RelationshipTraversalDirection.Inverse ? edge.Result : edge.From;
                references.Add(edge.Result, Getter<string?>(types[source], Name(edge.Definition.SourceReference)));
            }

            void Register(ValueBindingId binding, QualifiedShapeId shape)
            {
                var type = relation.sourceTypes.Single(p => p.Value == shape).Key;
                var graph = relation.Plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == shape.GraphId).Graph;
                if (!type.IsSealed || !type.IsClass ||
                    RelationQueryInMemorySources.DefaultStringIdentity(graph.GetShape(shape)) != "Id")
                    throw new NotSupportedException($"Probe requires a sealed row with string Id: {type}.");
                types.Add(binding, type);
                slots.Add(binding, slots.Count);
                identities.Add(binding, Getter<string>(type, "Id"));
            }

            var values = Expression.Parameter(typeof(object[]));
            var fields = new Dictionary<string, Expression>(StringComparer.OrdinalIgnoreCase);
            collections = new Child[children.Length];
            for (var i = 0; i < children.Length; i++)
            {
                var mapping = assembly.Collections[i];
                var name = Name(mapping.Target);
                var list = typeof(TResult).GetProperty(name)!.PropertyType;
                if (!list.IsGenericType || list.GetGenericTypeDefinition() != typeof(IReadOnlyList<>))
                    throw new NotSupportedException("Probe requires IReadOnlyList<T>.");
                var item = list.GenericTypeArguments[0];
                collections[i] = new(item, Factory(children[i], item, new(StringComparer.OrdinalIgnoreCase)),
                    mapping.OrderBy is { } order ? Getter<int>(item, Name(order)) : null);
                fields.Add(name, Expression.Convert(Expression.ArrayIndex(values, Expression.Constant(slots.Count + i)), list));
            }
            construct = Factory(parent, typeof(TResult), fields);

            Func<object?[], object> Factory(Branch branch, Type type, Dictionary<string, Expression> args)
            {
                if (Name(branch.Slots[branch.Identity].Path) != "Id")
                    throw new NotSupportedException("Probe requires source identities for grouping.");
                foreach (var (name, index) in branch.Outputs)
                {
                    var slot = branch.Slots[index];
                    var row = Expression.ArrayIndex(values, Expression.Constant(slots[slot.Binding]));
                    var field = Expression.Property(Expression.Convert(row, types[slot.Binding]), Name(slot.Path));
                    Expression value = field;
                    if (slot.Binding != branch.Start)
                    {
                        if (field.Type.IsValueType) throw new NotSupportedException("Nullable reference fields only.");
                        value = Expression.Condition(Expression.Equal(row, Expression.Constant(null)),
                            Expression.Default(field.Type), field);
                    }
                    args.Add(name, value);
                }
                var ctor = type.GetConstructors().Single();
                var parameters = ctor.GetParameters();
                if (parameters.Length != args.Count) throw new NotSupportedException("Incomplete constructor binding.");
                var body = Expression.New(ctor, parameters.Select(p => args[p.Name!]));
                return Expression.Lambda<Func<object?[], object>>(body, values).Compile();
            }
        }

        static string Name(FieldPath path) => path.Segments[0].Segment!;

        static Func<object, T> Getter<T>(Type type, string name)
        {
            var row = Expression.Parameter(typeof(object));
            var value = Expression.Property(Expression.Convert(row, type), name);
            return Expression.Lambda<Func<object, T>>(value, row).Compile();
        }

        internal string? Key(ValueBindingId result, object row)
        {
            var key = references[result](row);
            if (key is not null && string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("Invalid typed lookup key.");
            return key;
        }

        internal TypedRows Read(ValueBindingId binding, IEnumerable<object> rows, int limit, CancellationToken token)
        {
            var id = identities[binding];
            var capacity = rows.TryGetNonEnumeratedCount(out var count) && count <= limit ? count : 0;
            var values = new List<object>(capacity);
            var positions = new Dictionary<string, int>(capacity, StringComparer.Ordinal);
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (values.Count == limit) throw new ArgumentException("Typed input exceeded its bound.");
                var key = id(row);
                if (string.IsNullOrWhiteSpace(key) || !positions.TryAdd(key, values.Count))
                    throw new ArgumentException("Missing or duplicate identities.");
                values.Add(row);
            }
            return new(values, positions, id);
        }

        internal TResult[] Project(Dictionary<ValueBindingId, PageInput> inputs, int limit, CancellationToken token)
        {
            var roots = inputs[parent.Start].Typed!;
            long occurrences = (long)roots.Values.Count * (1 + parent.Lookups.Count);
            foreach (var branch in children)
                occurrences += (long)inputs[branch.Start].Count * (1 + branch.Lookups.Count);
            if (occurrences > limit) throw new NotSupportedException("Probe requires a complete execution budget.");

            var groups = children.Select(branch =>
            {
                var input = inputs[branch.Start];
                return Enumerable.Range(0, input.Count).ToLookup(i => input.Owners(i).Single(), StringComparer.Ordinal);
            }).ToArray();
            var bound = new object?[slots.Count + children.Length];
            var results = new TResult[roots.Values.Count];
            var items = new List<(string Id, int Rank, object Value)>();
            var position = 0;
            foreach (var root in roots.Positions.Keys.Order(StringComparer.Ordinal))
            {
                Bind(parent, roots.Values[roots.Positions[root]]);
                for (var i = 0; i < children.Length; i++)
                {
                    var branch = children[i];
                    var rows = inputs[branch.Start].Typed!;
                    var collection = collections[i];
                    items.Clear();
                    foreach (var index in groups[i][root])
                    {
                        var row = rows.Values[index];
                        Bind(branch, row);
                        var value = collection.Create(bound);
                        items.Add((rows.Id(row), collection.Rank?.Invoke(value) ?? 0, value));
                    }
                    items.Sort(static (a, b) => a.Rank != b.Rank
                        ? a.Rank.CompareTo(b.Rank) : StringComparer.Ordinal.Compare(a.Id, b.Id));
                    var array = (object[])Array.CreateInstance(collection.Element, items.Count);
                    for (var j = 0; j < items.Count; j++) array[j] = items[j].Value;
                    bound[slots.Count + i] = array;
                }
                results[position++] = (TResult)construct(bound);
            }
            return results;

            void Bind(Branch branch, object row)
            {
                token.ThrowIfCancellationRequested();
                bound[slots[branch.Start]] = row;
                foreach (var edge in branch.Lookups)
                {
                    var from = bound[slots[edge.From]];
                    var key = from is null ? null : Key(edge.Result, from);
                    var input = inputs[edge.Result].Typed!;
                    bound[slots[edge.Result]] = key is not null && input.Positions.TryGetValue(key, out var target)
                        ? input.Values[target] : null;
                }
            }
        }
    }

    sealed record TypedRows(List<object> Values, Dictionary<string, int> Positions, Func<object, string> Id);
}
