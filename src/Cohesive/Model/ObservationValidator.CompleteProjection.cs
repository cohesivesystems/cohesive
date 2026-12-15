using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace Cohesive.Model;

public static partial class ObservationValidator
{
    // Prepare a sufficient success check for an exact, complete layout. Other representations
    // (including numeric strings) and all diagnostics remain with canonical validation.
    internal static Func<ObservationValue[], int, bool>? CompileCompleteProjectionGuard(ObservationLayout layout)
    {
        if (!RuntimeFeature.IsDynamicCodeSupported || !layout.Graph.GetShape(layout.ShapeId).Constraints.IsEmpty)
            return null;

        var slots = Expression.Parameter(typeof(ObservationValue[]), "slots");
        var offset = Expression.Parameter(typeof(int), "offset");
        var result = Expression.Label(typeof(bool));
        var reject = Expression.Return(result, Expression.Constant(false));
        List<Expression> checks = [Expression.IfThen(
            Expression.GreaterThan(offset, Expression.Subtract(Expression.ArrayLength(slots), Expression.Constant(layout.Count))), reject)];

        for (var ordinal = 0; ordinal < layout.Count; ordinal++)
        {
            var field = layout.GetFieldDefinition(ordinal);
            if (!field.Constraints.IsEmpty || field.Cardinality != FieldCardinality.Single
                || field.Type is not ScalarTypeRef { Format: PrimitiveFormat.None } scalar)
                return null;

            var value = Expression.ArrayIndex(slots, Expression.Add(offset, Expression.Constant(ordinal)));
            var kind = Expression.Property(value, nameof(ObservationValue.Kind));
            Expression matches;
            switch (scalar.Kind)
            {
                case ScalarTypeKind.String:
                    matches = Expression.Equal(kind, Expression.Constant(ObservationValueKind.String));
                    break;
                case ScalarTypeKind.Int32:
                case ScalarTypeKind.Int64:
                    matches = Expression.Equal(kind, Expression.Constant(ObservationValueKind.Int64));
                    if (scalar.Kind == ScalarTypeKind.Int32)
                    {
                        var number = Expression.Property(value, nameof(ObservationValue.Int64));
                        matches = Expression.AndAlso(matches, Expression.AndAlso(
                            Expression.GreaterThanOrEqual(number, Expression.Constant((long)int.MinValue)),
                            Expression.LessThanOrEqual(number, Expression.Constant((long)int.MaxValue))));
                    }
                    break;
                default:
                    return null;
            }

            if (field.Nullability == FieldNullability.Nullable)
                matches = Expression.OrElse(matches, Expression.Equal(kind, Expression.Constant(ObservationValueKind.Null)));
            checks.Add(Expression.IfThen(Expression.Not(matches), reject));
        }

        checks.Add(Expression.Label(result, Expression.Constant(true)));
        return Expression.Lambda<Func<ObservationValue[], int, bool>>(Expression.Block(checks), slots, offset).Compile();
    }
}
