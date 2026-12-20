using System.Linq.Expressions;
using Cohesive.Execution;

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

/// <summary>Explicit portable command expressions for declared event properties.</summary>
/// <typeparam name="TInput">Command input.</typeparam>
/// <typeparam name="TFact">Declared event payload.</typeparam>
public class EventMapping<TInput, TFact>
{
    readonly Func<LambdaExpression, Expr> translate;
    internal EventMapping(Func<LambdaExpression, Expr> translate) => this.translate = translate;
    internal Dictionary<FieldPath, Expr> Sources { get; } = [];

    /// <summary>Populate an event property from a portable command expression, including nested paths.</summary>
    /// <typeparam name="TValue">Shared field type.</typeparam>
    /// <param name="target">Event property path, with serialized names resolved by the SDK.</param>
    /// <param name="source">Command expression evaluated when the fact is emitted.</param>
    /// <returns>This mapping.</returns>
    /// <exception cref="ArgumentException">Invalid, duplicate or overlapping target, or unsupported expression.</exception>
    public EventMapping<TInput, TFact> Map<TValue>(
        Expression<Func<TFact, TValue>> target, Expression<Func<TInput, TValue>> source)
    {
        Add(target, source);
        return this;
    }

    private protected void Add<TValue>(Expression<Func<TFact, TValue>> target, LambdaExpression source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var path = FieldPath.Capture(target, static (_, members) =>
            new([.. members.Select(m => FieldPathSegment.ForField(DefaultClrTypeRefMapper.GetSerializedMemberName(m)))]));
        if (target.Body is not MemberExpression || source.Body.NodeType is ExpressionType.Convert or ExpressionType.ConvertChecked)
            throw new ArgumentException("Map requires an event property and a matching expression without a type conversion.");
        if (Sources.Keys.Any(p => p.Segments.AsSpan().StartsWith(path.Segments.AsSpan()) ||
            path.Segments.AsSpan().StartsWith(p.Segments.AsSpan())))
            throw new ArgumentException($"Event field '{path}' overlaps an existing mapping.", nameof(target));
        var value = translate(source);
        if (value is BindingExpr binding && binding.Binding == IR.TransitionBindingIds.Input)
            throw new ArgumentException("Select individual command properties instead of the entire command.", nameof(source));
        Sources.Add(path, value);
    }
}

/// <summary>Event expressions with separate original state, final candidate and input bindings.</summary>
/// <typeparam name="TEntity">Entity state.</typeparam>
/// <typeparam name="TInput">Command input.</typeparam>
/// <typeparam name="TFact">Event payload.</typeparam>
public sealed class EventMapping<TEntity, TInput, TFact> : EventMapping<TInput, TFact>
{
    internal EventMapping(Func<LambdaExpression, Expr> translate) : base(translate) { }

    /// <inheritdoc cref="EventMapping{TInput,TFact}.Map{TValue}"/>
    public new EventMapping<TEntity, TInput, TFact> Map<TValue>(
        Expression<Func<TFact, TValue>> target, Expression<Func<TInput, TValue>> source)
    {
        Add(target, source);
        return this;
    }

    /// <summary>Populate an event member directly from a visible named calculation.</summary>
    /// <typeparam name="TValue">Local and event member type.</typeparam>
    /// <param name="target">Event property path.</param>
    /// <param name="local">A binding from the same transition.</param>
    /// <returns>This mapping.</returns>
    /// <exception cref="InvalidOperationException">The local is from another transition or scope.</exception>
    public EventMapping<TEntity, TInput, TFact> Map<TValue>(
        Expression<Func<TFact, TValue>> target, TransitionLocal<TValue> local)
    {
        ArgumentNullException.ThrowIfNull(local);
        return Map(target, _ => local.Value);
    }

    /// <summary>Read the observation that was admitted, independent of assignment order.</summary>
    /// <typeparam name="TValue">Event field type.</typeparam>
    /// <param name="target">Event property path.</param>
    /// <param name="source">Expression over the original entity.</param>
    /// <returns>This mapping.</returns>
    /// <exception cref="ArgumentException">The mapping is invalid or overlaps another target.</exception>
    public EventMapping<TEntity, TInput, TFact> Before<TValue>(
        Expression<Func<TFact, TValue>> target, Expression<Func<TEntity, TValue>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Add(target, Expression.Lambda(source.Body, source.Parameters[0],
            Expression.Parameter(typeof(TEntity)), Expression.Parameter(typeof(TInput))));
        return this;
    }

    /// <summary>Read the validated final state. A direct field read can supply a replacement during replay.</summary>
    /// <typeparam name="TValue">Event field type.</typeparam>
    /// <param name="target">Event property path.</param>
    /// <param name="source">Expression over the final candidate.</param>
    /// <returns>This mapping.</returns>
    /// <exception cref="ArgumentException">The mapping is invalid or overlaps another target.</exception>
    public EventMapping<TEntity, TInput, TFact> After<TValue>(
        Expression<Func<TFact, TValue>> target, Expression<Func<TEntity, TValue>> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Add(target, Expression.Lambda(source.Body, Expression.Parameter(typeof(TEntity)),
            source.Parameters[0], Expression.Parameter(typeof(TInput))));
        return this;
    }

    /// <summary>Compute an event member from the prior state, final state and command, in that order.</summary>
    /// <typeparam name="TValue">Event field type.</typeparam>
    /// <param name="target">Event property path.</param>
    /// <param name="source">Portable expression over before, after and input.</param>
    /// <returns>This mapping.</returns>
    /// <exception cref="ArgumentException">The mapping is invalid or overlaps another target.</exception>
    public EventMapping<TEntity, TInput, TFact> Map<TValue>(
        Expression<Func<TFact, TValue>> target, Expression<Func<TEntity, TEntity, TInput, TValue>> source)
    {
        Add(target, source);
        return this;
    }
}

/// <summary>Failure to populate a declared fact or replay the producer from it.</summary>
public sealed class EventMappingException : ArgumentException
{
    internal EventMappingException(string code, ExecutionDefinitionId id, string field, string message)
        : base($"Event '{id.Value}', field '{field}': {message}") => (Code, EventId, Field) = (code, id, field);

    /// <summary>No matching field exists or the source and destination contracts differ.</summary>
    public const string Population = "transitions.event.population";
    /// <summary>A command path needed for replay is absent from the mapping.</summary>
    public const string Replay = "transitions.event.replay";
    /// <summary>Stable failure classification.</summary>
    public string Code { get; }
    /// <summary>Event being compiled.</summary>
    public ExecutionDefinitionId EventId { get; }
    /// <summary>Target field for population errors or missing command field for replay errors.</summary>
    public string Field { get; }
}
