using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Cohesive.Relations.Execution;
using Cohesive.Relations.Compilation;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    internal bool ProbeTypedPages { get; set; } =
        AppContext.TryGetSwitch("Cohesive.Experiment.TypedPages", out var enabled) && enabled;
    // Timing hosts can require direct execution. Ordinary callers always retain fallback.
    static readonly bool RequireDirect = AppContext.TryGetSwitch("Cohesive.Experiment.RequireDirect", out var require) && require;
    readonly Lazy<TypedPlan?> typedPlan;
    internal bool SupportsTypedPages => typedPlan.Value is not null;

    sealed partial class IndependentCollections
    {
        // Compile only complete, flat scalar records and independent lists. More complex
        // constraints and serializer contracts keep the ordinary nested result validator.
        internal TypedPlan? CompileTyped(CompiledRelationQueryPlan plan)
        {
            if (!RuntimeFeature.IsDynamicCodeSupported || !shape.Constraints.IsEmpty ||
                parent.Outputs.Count + children.Length != shape.Fields.Length)
                return null;
            // A complete, non-null array of validated elements satisfies the collection
            // contract when it has no additional constraints. Identity must be unique
            // in the admitted source for the direct path to omit grouping by child key.
            var compiler = new ReaderCompiler(plan);
            var childPlans = new Child[children.Length];
            var lists = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < children.Length; i++)
            {
                var mapping = assembly.Collections[i];
                var name = mapping.Target.Segments[0].Segment!;
                if (!shape.TryGetField(name, out var field) || !field.Constraints.IsEmpty ||
                    field.Cardinality != FieldCardinality.Many || field.Type is not NamedTypeRef named ||
                    !graph.TryGetType(named.TypeId, out var type) || type is not TypeDefinition.Structural item ||
                    !item.Constraints.IsEmpty || item.Fields.Length != children[i].Outputs.Count ||
                    children[i].Slots[children[i].Identity].Path.Segments[0].Segment != "Id" ||
                    typeof(TResult).GetProperty(name)?.PropertyType is not { IsGenericType: true } list ||
                    list.GetGenericTypeDefinition() != typeof(IReadOnlyList<>))
                    return null;
                var element = list.GenericTypeArguments[0];
                var create = Factory(compiler, children[i], element, item, null);
                if (create is null) return null;
                var rank = -1;
                if (mapping.OrderBy is { } order)
                {
                    // Factory admits only string and required, non-null Int32 outputs.
                    if (!order.TryGetDirectFieldName(out var member)
                        || !item.TryGetField(member, out var sort)
                        || sort.Type is not ScalarTypeRef { Kind: ScalarTypeKind.Int32 })
                        return null;
                    var output = children[i].Outputs.Find(o => o.Name == member);
                    if (output.Name is null) return null;
                    rank = output.Index;
                }
                childPlans[i] = new(children[i], element, create, rank);
                lists.Add(name, i);
            }
            var root = Factory(compiler, parent, typeof(TResult), null, lists);
            return root is null ? null : new(parent, root, childPlans, [.. compiler.Targets]);
        }

        FactoryPlan? Factory(ReaderCompiler compiler, Branch branch, Type type, TypeDefinition.Structural? item, Dictionary<string, int>? lists)
        {
            if (!type.IsClass || !type.IsSealed || type.GetConstructors() is not [var ctor] ||
                type.CustomAttributes.Any(a => a.AttributeType.Namespace == "System.Text.Json.Serialization"))
                return null;
            var slots = Expression.Parameter(typeof(ObservationValue[]));
            var arrays = Expression.Parameter(typeof(object[]));
            var args = new List<Expression>();
            var guards = new List<Func<ObservationValue[], bool>>();
            var parameters = ctor.GetParameters();
            if (parameters.Length != branch.Outputs.Count + (lists?.Count ?? 0)) return null;
            foreach (var parameter in parameters)
            {
                if (parameter.Name is not { } name || type.GetProperty(name) is not { } property ||
                    property.PropertyType != parameter.ParameterType ||
                    property.CustomAttributes.Any(a => a.AttributeType.Namespace == "System.Text.Json.Serialization"))
                    return null;
                if (lists is not null && lists.TryGetValue(name, out var index))
                {
                    args.Add(Expression.Convert(Expression.ArrayIndex(arrays, Expression.Constant(index)), property.PropertyType));
                    continue;
                }
                var output = branch.Outputs.SingleOrDefault(o => o.Name == name);
                if (output.Name is null) return null;
                var ordinal = output.Index;
                var value = Expression.ArrayIndex(slots, Expression.Constant(ordinal));
                var kind = property.PropertyType == typeof(string) ? ScalarTypeKind.String : ScalarTypeKind.Int32;
                if (property.PropertyType != typeof(string) && property.PropertyType != typeof(int)) return null;
                if (item is null)
                {
                    if (!shape.TryGetField(name, out var field) || field.Cardinality != FieldCardinality.Single ||
                        field.Type is not ScalarTypeRef scalar || scalar.Kind != kind
                        || kind == ScalarTypeKind.Int32 && (field.Presence != FieldPresence.Required
                            || field.Nullability != FieldNullability.NonNullable)) return null;
                    guards.Add(row => ObservationValidator.ValidateProjectedField(row[ordinal], field, graph));
                }
                else
                {
                    if (!item.TryGetField(name, out var field) || field.Cardinality != FieldCardinality.Single ||
                        field.Type is not ScalarTypeRef scalar || scalar.Kind != kind
                        || kind == ScalarTypeKind.Int32 && (field.Presence != FieldPresence.Required
                            || field.Nullability != FieldNullability.NonNullable)) return null;
                    guards.Add(row => ObservationValidator.ValidateProjectedField(row[ordinal], field, graph));
                }
                args.Add(Expression.Call(value, kind == ScalarTypeKind.String
                    ? nameof(ObservationValue.GetString) : nameof(ObservationValue.GetInt32), Type.EmptyTypes));
            }
            var create = Expression.Lambda<Func<ObservationValue[], object[], object>>(
                Expression.New(ctor, args), slots, arrays).Compile();
            return new(compiler.Compile(branch), create, [.. guards]);
        }
    }

    sealed record FactoryPlan(ReadBranch Read, Func<ObservationValue[], object[], object> Create, Func<ObservationValue[], bool>[] Guards)
    {
        internal bool Valid(ObservationValue[] slots)
        {
            foreach (var guard in Guards)
                if (!guard(slots)) return false;
            return true;
        }
    }

    sealed record Child(Branch Branch, Type Element, FactoryPlan Factory, int Rank);

    sealed class TypedPlan(Branch parent, FactoryPlan root, Child[] children, ValueBindingId[] targets)
    {
        internal TResult[]? Project(ImmutableArray<(string Id, ObservationValue Value)> roots,
            (AdmittedRows Rows, ChildPositions Positions)[] groups,
            ObservationValue[] slots, Dictionary<ValueBindingId, PageInput> inputs, CancellationToken token)
        {
            var indexes = new ForwardIndex[targets.Length];
            for (var i = 0; i < targets.Length; i++) indexes[i] = new(inputs[targets[i]]);
            var documents = new TResult[roots.Length];
            var fields = new ObservationValue[parent.Slots.Count];
            var arrays = new object[children.Length];
            var items = new List<(string Id, long Rank, object Value)>();
            var position = 0;
            foreach (var row in roots.OrderBy(r => r.Id, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (!root.Read(row.Value, indexes, slots) || slots[parent.Identity].String != row.Id || !root.Valid(slots))
                    return null;
                slots.AsSpan(0, fields.Length).CopyTo(fields);
                for (var i = 0; i < children.Length; i++)
                {
                    var child = children[i];
                    items.Clear();
                    var positions = groups[i].Positions;
                    for (var index = positions.First(row.Id); index >= 0; index = positions.Next(index))
                    {
                        var input = groups[i].Rows[index];
                        token.ThrowIfCancellationRequested();
                        if (!child.Factory.Read(input.Value, indexes, slots) ||
                            slots[child.Branch.Identity].String != input.Id || !child.Factory.Valid(slots))
                            return null;
                        var rank = 0;
                        if (child.Rank >= 0 && !slots[child.Rank].TryGetInt32(out rank)) return null;
                        items.Add((input.Id, rank, child.Factory.Create(slots, arrays)));
                    }
                    items.Sort(static (x, y) => x.Rank != y.Rank
                        ? x.Rank.CompareTo(y.Rank) : StringComparer.Ordinal.Compare(x.Id, y.Id));
                    var array = (object[])Array.CreateInstance(child.Element, items.Count);
                    for (var j = 0; j < items.Count; j++) array[j] = items[j].Value;
                    arrays[i] = array;
                }
                documents[position++] = (TResult)root.Create(fields, arrays);
            }
            return documents;
        }
    }
}
