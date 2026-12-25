using System.Linq.Expressions;
using Cohesive.Relations.Compilation;

namespace Cohesive.Relations.Authoring;

public sealed partial class RootedRelation<TResult>
{
    // Only values from the current page enter a compiled reader. The plan captures
    // layouts and contracts, never provider objects, indexes or mutable slot arrays.
    delegate bool ReadBranch(ObservationValue source, ForwardIndex[] targets, ObservationValue[] slots);

    sealed class ReaderCompiler
    {
        readonly Dictionary<ValueBindingId, ObservationLayout> layouts = [];
        internal List<ValueBindingId> Targets { get; } = [];

        internal ReaderCompiler(CompiledRelationQueryPlan plan)
        {
            ObservationLayout Layout(QualifiedShapeId id)
            {
                var graph = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == id.GraphId).Graph;
                return ObservationLayout.Create(new GraphShapeId(graph, id.ShapeId));
            }

            var root = plan.InputContract.Sources.Single();
            layouts.Add(root.Binding, Layout(root.Shape));
            foreach (var edge in plan.InputContract.Traversals)
                layouts.Add(edge.Result, Layout(edge.ResultShape));
        }

        // IndependentCollections has proved that every field is direct. Emit a local
        // for each forward result and short-circuit on invalid fields or slots.
        internal ReadBranch Compile(Branch branch)
        {
            var source = Expression.Parameter(typeof(ObservationValue));
            var targets = Expression.Parameter(typeof(ForwardIndex[]));
            var slots = Expression.Parameter(typeof(ObservationValue[]));
            var bound = new Dictionary<ValueBindingId, ParameterExpression> { [branch.Start] = source };
            var locals = new List<ParameterExpression>();
            var body = new List<Expression>();
            var failure = Expression.Label(typeof(bool));

            Expression Check(ValueBindingId binding, FieldPath path, string method, Expression argument, Expression result)
            {
                var field = new SnapshotField(layouts[binding], path.Segments[0].Segment!);
                var call = Expression.Call(Expression.Constant(field), method, Type.EmptyTypes, bound[binding], argument, result);
                return Expression.IfThen(Expression.Not(call), Expression.Return(failure, Expression.Constant(false)));
            }

            foreach (var edge in branch.Lookups)
            {
                var target = Expression.Variable(typeof(ObservationValue));
                locals.Add(target);
                body.Add(Check(edge.From, edge.Definition.SourceReference, nameof(SnapshotField.Follow),
                    Expression.ArrayAccess(targets, Expression.Constant(Targets.Count)), target));
                Targets.Add(edge.Result);
                bound.Add(edge.Result, target);
            }
            for (var i = 0; i < branch.Slots.Count; i++)
            {
                var slot = branch.Slots[i];
                var destination = Expression.ArrayAccess(slots, Expression.Constant(i));
                var contract = Expression.Constant(new SlotCheck(slot.Contract));
                // Missing primary values select the fallback. Only the winner must satisfy the output contract.
                var primary = slot.Fallback is null ? contract : Expression.Constant(new SlotCheck(slot.Contract, hasFallback: true));
                body.Add(Check(slot.Binding, slot.Path, nameof(SnapshotField.Copy), primary, destination));
                if (slot.Fallback is { Binding: { } other } fallback)
                {
                    var kind = Expression.Property(destination, nameof(ObservationValue.Kind));
                    body.Add(Expression.IfThen(Expression.OrElse(
                        Expression.Equal(kind, Expression.Constant(ObservationValueKind.Null)),
                        Expression.Equal(kind, Expression.Constant(ObservationValueKind.Undefined))),
                        Check(other, fallback.Path, nameof(SnapshotField.Copy), contract, destination)));
                }
            }
            body.Add(Expression.Label(failure, Expression.Constant(true)));
            return Expression.Lambda<ReadBranch>(Expression.Block(locals, body), source, targets, slots).Compile();
        }
    }

    // Resolve the effective type once per compiled slot. Presence, nullability
    // and constrained values still go through the full contract.
    internal readonly struct SlotCheck(ValueContract contract, bool hasFallback = false)
    {
        readonly ScalarTypeKind? scalar = contract is { Constraints: null, Cardinality: FieldCardinality.Single, Type: ScalarTypeRef type }
            ? type.Kind : null;

        internal bool Accepts(ObservationValue value) =>
            value.Kind is ObservationValueKind.Null or ObservationValueKind.Undefined
                ? hasFallback || contract.IsSatisfiedByConstant(value)
                : scalar is { } kind ? ValueContractSemantics.MatchesScalar(kind, value) : contract.IsSatisfiedByConstant(value);
    }

    sealed class SnapshotField(ObservationLayout layout, string name)
    {
        readonly int ordinal = layout.TryGetOrdinal(name, out var index) ? index : -1;

        internal bool Copy(ObservationValue source, SlotCheck check, out ObservationValue value)
        {
            value = ObservationValue.Null;
            if (source.Kind != ObservationValueKind.Null && !source.TryReadSnapshot(layout, ordinal, name, out value))
                return false;
            return check.Accepts(value);
        }

        internal bool Follow(ObservationValue source, ForwardIndex target, out ObservationValue value)
        {
            value = ObservationValue.Null;
            if (source.Kind == ObservationValueKind.Null) return true;
            if (!source.TryReadSnapshot(layout, ordinal, name, out var field)) return false;
            value = target.ResolveOptional(ReferenceKey(field));
            return true;
        }
    }

    readonly struct ForwardIndex
    {
        readonly PageInput input;
        readonly Dictionary<string, int> positions;

        internal ForwardIndex(PageInput input)
        {
            this.input = input;
            var rows = input.Rows;
            positions = new(rows.Length, StringComparer.Ordinal);
            for (var i = 0; i < rows.Length; i++) positions.Add(rows[i].Id, i);
        }

        // IndependentCollections admits only optional left traversals. A missing
        // intermediate clears every downstream binding, including reused slots.
        internal ObservationValue ResolveOptional(string? key) =>
            key != null && positions.TryGetValue(key, out var position)
                ? input.Rows[position].Value : ObservationValue.Null;
    }
}
