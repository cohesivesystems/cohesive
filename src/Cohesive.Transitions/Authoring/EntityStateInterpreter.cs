using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Compilation;

namespace Cohesive.Transitions.Model;

/// <summary>
/// Internal entity-state interpreter for computed fields, declarative constraints, and invariants.
/// </summary>
internal sealed class EntityStateInterpreter
{
    // Only immutable definition metadata is shared. Every evaluation owns its input
    // view and, when needed, its computed values.
    static readonly ConditionalWeakTable<EntityDefinition, EntityStateInterpreter> ByDefinition = [];
    readonly EntityDefinition entityDefinition;
    readonly Dictionary<string, FieldDefinition> fieldByIdentity = new(StringComparer.Ordinal);
    readonly FieldDefinition[] requiredFields;
    readonly FieldDefinition[] computedFields;
    readonly PortableExpressionReferenceEvaluator expressionEvaluator = new(
        TransitionExpressionLanguage.Capabilities,
        interpreterName: "entity-state interpreter");

    public static EntityStateInterpreter For(EntityDefinition definition) =>
        ByDefinition.GetValue(definition, static entity => new(entity));

    EntityStateInterpreter(EntityDefinition definition)
    {
        entityDefinition = definition;
        foreach (var field in definition.Fields)
            fieldByIdentity[field.Name.Value] = field;
        requiredFields = [.. definition.Fields.Where(static field => field.Presence == FieldPresence.Required)];
        computedFields = [.. definition.Fields.Where(static field =>
            field.Mutability == FieldMutability.Computed && field.Compute is not null)];
    }

    /// <summary>
    /// Validates an immutable entity snapshot against declarative field constraints and invariants.
    /// </summary>
    /// <exception cref="SemanticRuleViolationException"></exception>
    /// <exception cref="InvariantViolationException"></exception>
    public void ValidateState(string entityId, EntityState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(state);

        var context = ReadState(entityId, state.Fields);
        if (computedFields.Length != 0)
            context = new(entityId, ComputeFields(context, verify: true));
        EnsureRequiredFieldPresence(context);
        EnsureFieldConstraints(entityId: entityId, context: context);
        EnsureEntityInvariants(entityId: entityId, context: context);
        if (entityDefinition.Machine is { } machine)
        {
            var observation = PortableExpressionValue.FromObservation(ObservationValue.FromObject(state.Fields));
            try
            {
                _ = machine.Classify(expressionEvaluator, new PortableExpressionEvaluationContext.Callbacks
                {
                    Binding = binding => binding == Cohesive.Transitions.IR.TransitionBindingIds.Observation
                        ? observation : throw new InvalidOperationException("Classification cannot read a command binding."),
                    Field = (binding, path) => binding is null || binding == Cohesive.Transitions.IR.TransitionBindingIds.Observation
                        ? observation.Project(path) : throw new InvalidOperationException("Classification cannot read a command binding."),
                    Parameter = _ => throw new InvalidOperationException("Classification cannot read invocation parameters.")
                });
            }
            catch (InvalidOperationException error)
            {
                throw new SemanticRuleViolationException(error.Message);
            }
        }
    }

    internal EntityState NormalizeState(string entityId, EntityState state)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(state);

        if (computedFields.Length == 0)
            return state;

        var values = ComputeFields(ReadState(entityId, state.Fields), verify: false);
        return entityDefinition.CreateState(entityId, values, state.Version, state.Lineage);
    }

    internal ObservationValue NormalizeStateValues(string entityId, ObservationValue value)
    {
        if (computedFields.Length == 0)
            return value;

        return ObservationValue.FromOwnedObject(ComputeFields(ReadState(entityId, value.Fields!), verify: false));
    }

    EvaluationContext ReadState(string entityId, IReadOnlyDictionary<string, ObservationValue> values)
    {
        foreach (var (name, _) in values)
        {
            if (!fieldByIdentity.ContainsKey(name))
                throw new SemanticRuleViolationException(
                    $"State for entity '{entityId}' contains unknown field '{name}' for entity type '{entityDefinition.Name.Value}'.");
        }
        return new(entityId, values);
    }

    void EnsureRequiredFieldPresence(EvaluationContext context)
    {
        foreach (var field in requiredFields)
        {
            if (context.Read(field).Kind == ObservationValueKind.Undefined)
                throw new SemanticRuleViolationException($"Entity '{context.EntityId}' is missing required field '{field.Name.Value}'.");
        }
    }

    void EnsureFieldConstraints(string entityId, EvaluationContext context)
    {
        foreach (var field in entityDefinition.Fields)
        {
            foreach (var constraint in field.GetEntityConstraints())
            {
                var result = Evaluate(expression: constraint.Expression, context: context);
                if (!AsBoolean(result, context: $"constraint '{constraint.Name}' on field '{field.Name.Value}'"))
                {
                    var message = string.IsNullOrWhiteSpace(constraint.Message)
                        ? $"Constraint '{constraint.Name}' on field '{field.Name.Value}' failed for entity '{entityId}'."
                        : constraint.Message;
                    throw new SemanticRuleViolationException(message);
                }
            }
        }
    }

    Dictionary<string, ObservationValue> ComputeFields(EvaluationContext source, bool verify)
    {
        // Later computations see earlier results, including their canonical value
        // representation. Never write through to a caller's snapshot.
        var values = new Dictionary<string, ObservationValue>(entityDefinition.Fields.Length, StringComparer.Ordinal);
        foreach (var field in entityDefinition.Fields)
            values[field.Name.Value] = source.Read(field);

        var context = new EvaluationContext(source.EntityId, values);
        foreach (var field in computedFields)
        {
            var expected = Evaluate(field.Compute!.Expression, context);
            EnsureFieldValueMatchesType(source.EntityId, field, expected, $"computed field '{field.Name.Value}'");
            if (verify && !ObservationValue.DeepEquals(context.Read(field), expected))
                throw new SemanticRuleViolationException(
                    $"Computed field '{field.Name.Value}' on entity '{source.EntityId}' does not match its compute expression.");

            values[field.Name.Value] = expected;
        }
        return values;
    }

    void EnsureEntityInvariants(string entityId, EvaluationContext context)
    {
        foreach (var invariant in entityDefinition.Invariants)
        {
            var result = Evaluate(expression: invariant.Expression, context: context);
            if (!AsBoolean(result, context: $"invariant '{invariant.Name}'"))
            {
                throw new InvariantViolationException(invariantName: invariant.Name, entityId: entityId);
            }
        }
    }

    void EnsureFieldValueMatchesType(string entityId, FieldDefinition field, ObservationValue value, string context)
    {
        if (value.Kind == ObservationValueKind.Undefined)
        {
            if (field.Presence == FieldPresence.Required)
                throw new SemanticRuleViolationException($"{context} produced absence for required field '{field.Name.Value}' on entity '{entityId}'.");
            return;
        }
        if (value.Kind == ObservationValueKind.Null)
        {
            if (field.Nullability == FieldNullability.NonNullable)
                throw new SemanticRuleViolationException($"{context} produced null for non-nullable field '{field.Name.Value}' on entity '{entityId}'.");
            return;
        }

        if (field.Cardinality == FieldCardinality.Single)
        {
            EnsureValueMatchesType(entityId: entityId, type: field.Type, value: value, context: $"{context} field '{field.Name.Value}'");
            return;
        }

        if (value.Kind != ObservationValueKind.Array)
        {
            throw new SemanticRuleViolationException(
                $"{context} produced a non-array value for collection field '{field.Name.Value}' on entity '{entityId}'.");
        }

        foreach (var item in value.EnumerateArray())
        {
            EnsureValueMatchesType(entityId: entityId, type: field.Type, value: item, context: $"{context} field '{field.Name.Value}' element");
        }
    }

    void EnsureValueMatchesType(string entityId, TypeRef type, ObservationValue value, string context)
    {
        if (!JsonTypeSemantics.MatchesType(
                type: type,
                value: value,
                graph: entityDefinition.ShapeGraph?.Document.Graph))
        {
            throw new SemanticRuleViolationException($"{context} on entity '{entityId}' does not satisfy expected type '{JsonTypeSemantics.DescribeType(type)}'.");
        }
    }

    ObservationValue Evaluate(Expr expression, EvaluationContext context)
    {
        try
        {
            return expressionEvaluator.Evaluate(
                    expression,
                    new PortableExpressionEvaluationContext.Callbacks
                    {
                        Binding = binding => throw new SemanticRuleViolationException(
                            $"Entity-state expression cannot resolve binding '{binding.Value}'."),
                        Field = (binding, path) => ResolveField(context, binding, path),
                        Parameter = parameter => throw new SemanticRuleViolationException(
                            $"Entity-state expression cannot resolve parameter '{parameter}'.")
                    })
                .RequireObservation("entity-state expression");
        }
        catch (PortableExpressionEvaluationException exception)
        {
            throw new SemanticRuleViolationException(
                $"Entity-state expression on entity '{context.EntityId}' failed: {exception.Message}");
        }
    }

    PortableExpressionValue ResolveField(
        EvaluationContext context,
        ValueBindingId? binding,
        FieldPath path)
    {
        if (binding is not null)
        {
            throw new SemanticRuleViolationException(
                $"Entity-state expression cannot resolve binding-qualified field '{path}'.");
        }
        if (path.Segments.IsDefaultOrEmpty
            || path.Segments[0] is not { Kind: SegmentKind.Field, Segment: { } fieldIdentity }
            || string.IsNullOrWhiteSpace(fieldIdentity))
        {
            throw new SemanticRuleViolationException(
                $"Entity-state expression on entity '{context.EntityId}' has invalid field path '{path}'.");
        }
        if (!fieldByIdentity.TryGetValue(fieldIdentity, out var field))
        {
            throw new SemanticRuleViolationException(
                $"Entity-state expression on entity '{context.EntityId}' references unknown field '{fieldIdentity}'.");
        }

        return PortableExpressionValue.FromObservation(context.Read(field)).Project(path, startIndex: 1);
    }

    static bool AsBoolean(ObservationValue value, string context)
    {
        try
        {
            return PortableExpressionReferenceEvaluator.RequireBoolean(
                PortableExpressionValue.FromObservation(value),
                context);
        }
        catch (PortableExpressionEvaluationException exception)
        {
            throw new SemanticRuleViolationException(exception.Message);
        }
    }

    readonly record struct EvaluationContext(string EntityId, IReadOnlyDictionary<string, ObservationValue> Fields)
    {
        // Declared but omitted fields read as null in entity expressions. An explicit
        // undefined value must remain distinguishable for presence validation.
        internal ObservationValue Read(FieldDefinition field) =>
            Fields.TryGetValue(field.Name.Value, out var value) ? value : ObservationValue.Null;
    }
}
