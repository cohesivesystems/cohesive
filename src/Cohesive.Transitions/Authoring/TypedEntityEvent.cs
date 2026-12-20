using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Reflection;
using Cohesive.Execution;
using Cohesive.Transitions.IR;

namespace Cohesive.Transitions.Authoring;

/// <summary>A named entity event whose payload is fixed by a CLR contract.</summary>
/// <typeparam name="TEntity">Owning entity.</typeparam>
/// <typeparam name="TFact">Declared payload.</typeparam>
public sealed class EntityEvent<TEntity, TFact> where TEntity : notnull where TFact : notnull
{
    internal EntityEvent(EntityEvent<TEntity> declaration)
    {
        Declaration = declaration;
        Contract = InteractionContractAuthoring.CreateDomainEvent<TFact>(Id, Revision);
        if (!Contract.IsValid)
            throw new ArgumentException(string.Join(Environment.NewLine, Contract.Validation.Diagnostics.Select(d => d.Message)));
        if (Contract.Definition.Payload.Contract.Type is not ObjectTypeRef)
            throw new ArgumentException($"Event {Id.Value} requires a record-shaped payload.");
    }

    internal EntityEvent<TEntity> Declaration { get; }
    /// <summary>Identity of the declaring entity.</summary>
    public ShapeId EntityId => Declaration.EntityId;
    /// <summary>Stable domain-event identity.</summary>
    public ExecutionDefinitionId Id => Declaration.Id;
    /// <summary>Version of the event contract and its evolution.</summary>
    public ExecutionRevisionId Revision => Declaration.Revision;
    /// <summary>Canonical contract available before any producer is defined.</summary>
    public AuthoredDomainEventContract<TFact> Contract { get; }
}

/// <summary>Overrides for direct command-to-event field correspondence.</summary>
/// <typeparam name="TInput">Command input.</typeparam>
/// <typeparam name="TFact">Declared event payload.</typeparam>
public sealed class EventMapping<TInput, TFact>
{
    internal EventMapping() { }
    internal Dictionary<string, string> Sources { get; } = new(StringComparer.Ordinal);

    /// <summary>Populate one event field from a command field. Other fields still match by serialized name.</summary>
    /// <typeparam name="TValue">Shared field type.</typeparam>
    /// <param name="target">Direct event property.</param>
    /// <param name="source">Direct command property.</param>
    /// <returns>This mapping.</returns>
    /// <exception cref="ArgumentException">A selector is computed or nested, or the target was mapped twice.</exception>
    public EventMapping<TInput, TFact> Map<TValue>(
        Expression<Func<TFact, TValue>> target, Expression<Func<TInput, TValue>> source)
    {
        var name = Member(target);
        if (!Sources.TryAdd(name, Member(source)))
            throw new ArgumentException($"Event field '{name}' is already mapped.", nameof(target));
        return this;
    }

    static string Member(LambdaExpression selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        if (selector.Body is not MemberExpression { Member: PropertyInfo property } field ||
            field.Expression != selector.Parameters[0])
            throw new ArgumentException("Map requires a direct property on each side.", nameof(selector));
        return DefaultClrTypeRefMapper.GetSerializedMemberName(property);
    }
}

/// <summary>Failure to populate a declared fact or replay the producer from it.</summary>
public sealed class EventMappingException : ArgumentException
{
    internal EventMappingException(string code, ExecutionDefinitionId id, string field, string message)
        : base($"Event '{id.Value}', field '{field}': {message}") => (Code, EventId, Field) = (code, id, field);

    /// <summary>No matching field exists or the source and destination contracts differ.</summary>
    public const string Population = "transitions.event.population";
    /// <summary>A command field needed for replay is absent from the mapping.</summary>
    public const string Replay = "transitions.event.replay";
    /// <summary>Stable failure classification.</summary>
    public string Code { get; }
    /// <summary>Event being compiled.</summary>
    public ExecutionDefinitionId EventId { get; }
    /// <summary>Target field for population errors or missing command field for replay errors.</summary>
    public string Field { get; }
}

internal sealed record DeclaredPayload(ExecutionDefinitionDocument Document, ObjectTypeRef Type,
    ImmutableDictionary<string, string> Sources)
{
    internal string Source(string target) => Sources.GetValueOrDefault(target, target);

    internal ReplayParameters Bind(TransitionDefinition command)
    {
        var id = Document.Reference.DefinitionId;
        var inputs = command.Input.Type is ObjectTypeRef input ? input.Fields : [];
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Sources.Keys)
            if (!Type.Fields.Any(f => f.Name == name))
                throw new EventMappingException(EventMappingException.Population, id, name,
                    "Selected target is absent from the serialized event contract.");

        foreach (var field in Type.Fields)
        {
            var name = Source(field.Name);
            var source = inputs.FirstOrDefault(f => f.Name == name);
            if (source is null)
                throw new EventMappingException(EventMappingException.Population, id, field.Name,
                    $"No command field '{name}'. Use Map to select a direct command property.");
            if ((source with { Name = field.Name }) != field)
                throw new EventMappingException(EventMappingException.Population, id, field.Name,
                    $"Command field '{name}' has incompatible type, cardinality, presence, nullability or annotations. Select a compatible field with Map.");
            // A source can be copied to several members. Prefer its original name for replay.
            if (name == field.Name || !targets.ContainsKey(name))
                targets[name] = field.Name;
        }
        return new(id, targets);
    }
}

// Substitute once per original parameter, including when two fields trade names.
// Observation paths, local bindings and object keys have separate namespaces.
internal sealed class ReplayParameters(ExecutionDefinitionId id, Dictionary<string, string> targets)
{
    internal void Require(string parameter, FieldPath path)
    {
        if (!targets.ContainsKey(parameter))
            throw new EventMappingException(EventMappingException.Replay, id, parameter,
                $"The update to '{path}' requires this command field. Add it to the event or map it to an event property.");
    }

    internal Expr Rewrite(Expr expr) => expr switch
    {
        ParameterExpr p => Expr.Param(targets[p.Parameter]),
        BinaryExpr b => b with { Left = Rewrite(b.Left), Right = Rewrite(b.Right) },
        UnaryExpr u => u with { Operand = Rewrite(u.Operand) },
        ConditionalExpr c => c with { Test = Rewrite(c.Test), IfTrue = Rewrite(c.IfTrue), IfFalse = Rewrite(c.IfFalse) },
        CallExpr c => c with { Arguments = [.. c.Arguments.Select(Rewrite)] },
        AggregateExpr a => a with { Source = Rewrite(a.Source), GroupBy = [.. a.GroupBy.Select(Rewrite)] },
        BindingExpr or FieldExpr or FieldRefExpr or ConstantExpr or LiteralExpr or CurrentItemExpr => expr,
        _ => throw new NotSupportedException($"Cannot remap {expr.GetType().Name} in an event evolution.")
    };

    internal TransitionPatchOperation Rewrite(TransitionPatchOperation patch) => patch switch
    {
        SetTransitionPatch p => new SetTransitionPatch(Rewrite(p.Value)),
        IncrementTransitionPatch p => new IncrementTransitionPatch(Rewrite(p.Amount)),
        AppendTransitionPatch p => new AppendTransitionPatch(Rewrite(p.Value)),
        AddToSetTransitionPatch p => new AddToSetTransitionPatch(Rewrite(p.Value)),
        RemoveTransitionPatch => patch,
        UpsertOwnedChildTransitionPatch p => new UpsertOwnedChildTransitionPatch(p.IdentityPath, Rewrite(p.Identity), Rewrite(p.Value)),
        RemoveOwnedChildTransitionPatch p => new RemoveOwnedChildTransitionPatch(p.IdentityPath, Rewrite(p.Identity)),
        _ => throw new NotSupportedException($"Cannot remap {patch.GetType().Name} in an event evolution.")
    };
}
