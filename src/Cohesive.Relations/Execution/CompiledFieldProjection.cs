using System.Runtime.CompilerServices;
using Cohesive.Model.Expressions;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Model;
using ExprTree = System.Linq.Expressions.Expression;

namespace Cohesive.Relations.Execution;

// Only plan metadata is captured. Each invocation reads the current snapshot's observed bindings.
sealed class CompiledFieldProjection(
    ObservationLayout layout,
    RelationQueryInputId[] inputs,
    Func<RelationQueryRuntimeRow, ObservationValue[], bool> project)
{
    static readonly WeakPreparationCache<CompiledRelationQueryPlan, CompiledFieldProjection?> cache = new();

    internal static CompiledFieldProjection? For(CompiledRelationQueryPlan plan) =>
        cache.Get(plan, Compile);

    internal ObservationLayout Layout => layout;

    internal bool HasGaps(Func<RelationQueryInputId, bool> hasGap) => inputs.Any(hasGap);

    internal bool TryProject(RelationQueryRuntimeRow row, ObservationValue[] values) => project(row, values);

    static CompiledFieldProjection? Compile(CompiledRelationQueryPlan plan)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled || plan.ExecutionSlice.RelationOutput is not { } output)
            return null;
        var index = RelationQueryCompiledPlanIndex.For(plan);
        var execution = index.Nodes[output.Definition.Node];
        if (execution.CanonicalNode is not IR.ProjectQueryNode node)
            return null;
        var assignments = execution.ProjectionAssignments;
        // Bound generated method size. Wider projections still use the interpreter.
        if (assignments.Length is 0 or > 64 || assignments.Any(a => !a.Definition.Target.TryGetDirectFieldName(out _)))
            return null;

        var row = ExprTree.Parameter(typeof(RelationQueryRuntimeRow));
        var values = ExprTree.Parameter(typeof(ObservationValue[]));
        var inputs = new HashSet<RelationQueryInputId>();
        var layout = RelationQueryInMemoryInterpreter.ProjectionLayout(plan, execution, node).Layout;
        if (layout.Count != assignments.Length)
            return null;
        ExprTree body = ExprTree.Constant(true);
        foreach (var assignment in assignments)
        {
            if (!assignment.Definition.Target.TryGetDirectFieldName(out var target)
                || assignment.ValueSite.Analysis.Site.Expression is not FieldExpr { Binding: { } binding } field
                || !field.Path.TryGetDirectFieldName(out var name))
                return null;

            var matches = index.FieldInputs.Where(pair => pair.Key.Binding == binding && pair.Key.Path == field.Path).ToArray();
            if (matches.Length != 1)
                return null;
            var shape = matches[0].Key.Shape;
            // With only direct fields, each property comes from exactly one validated evidence value.
            if (index.BindingFields[(binding, shape)].DirectFieldNames.IsDefault)
                return null;
            inputs.Add(matches[0].Value.Id);
            var read = ExprTree.Call(typeof(CompiledFieldProjection), nameof(TryRead), Type.EmptyTypes,
                row, ExprTree.Constant(binding), ExprTree.Constant(shape), ExprTree.Constant(name),
                ExprTree.ArrayAccess(values, ExprTree.Constant(layout.GetOrdinal(target))));
            body = ExprTree.AndAlso(body, read);
        }
        return new(layout, [.. inputs], ExprTree.Lambda<Func<RelationQueryRuntimeRow, ObservationValue[], bool>>(
            body, row, values).Compile());
    }

    static bool TryRead(RelationQueryRuntimeRow row, ValueBindingId binding, QualifiedShapeId shape,
        string name, out ObservationValue value)
    {
        value = default;
        if (!row.TryGetBinding(binding, out var source))
            return false;
        if (source.Kind == RelationQueryRuntimeBindingKind.Absent)
            return true;
        return source.Kind == RelationQueryRuntimeBindingKind.Observed && source.Shape == shape
            && source.Value.TryGetProperty(name, out value) && value.Kind != ObservationValueKind.Undefined;
    }
}
