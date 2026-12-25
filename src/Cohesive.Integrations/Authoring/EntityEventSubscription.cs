using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text.Json;
using Cohesive.Authoring;
using Cohesive.Execution;
using Cohesive.Model.Expressions;
using Cohesive.Model.Serialization;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>A named consumer of one exact entity event. Storage, delivery and checkpoints bind separately.</summary>
/// <typeparam name="TEntity">Authoritative entity type.</typeparam>
/// <typeparam name="TFact">Event payload decoded from the committed envelope.</typeparam>
public sealed class EntityEventSubscription<TEntity, TFact> where TEntity : notnull where TFact : notnull
{
    readonly Func<ObservationValue, TFact?> decode;
    static readonly ValueBindingId FactBinding = new("subscription/fact");
    static readonly PortableExpressionReferenceEvaluator Evaluator = new(
        new(ExprSemanticsCatalog.Default.Capabilities), "subscription.reference/v1");
    readonly ValueContract payload;

    /// <summary>Logical feed when this subscription comes from a named change channel.</summary>
    public string? Channel { get; internal init; }

    internal EntityEventSubscription(string name, EntityEvent<TEntity, TFact> fact)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        decode = ObservationMaterializer.PrepareJsonValue<TFact>();
        Name = name;
        EntityId = fact.EntityId;
        Contract = fact.Contract.Reference;
        payload = fact.Contract.Definition.Payload.Contract;
    }

    EntityEventSubscription(EntityEventSubscription<TEntity, TFact> source)
    {
        Name = source.Name;
        Channel = source.Channel;
        EntityId = source.EntityId;
        Contract = source.Contract;
        decode = source.decode;
        payload = source.payload;
        Filter = source.Filter;
        FilterFingerprint = source.FilterFingerprint;
        StartAfter = source.StartAfter;
    }

    /// <summary>Exclusive event boundary, or null to consume from the beginning of retained history.</summary>
    public EmissionId? StartAfter { get; private init; }

    /// <summary>Start immediately after a retained emission of this event, before applying any filters.
    /// The caller authorizes the boundary. The store validates it and pins it to the consumer name.</summary>
    /// <param name="emission">Original event identity, independent of any customer projection.</param>
    /// <returns>A new subscription retaining the existing filters.</returns>
    /// <exception cref="ArgumentException">The emission identity is uninitialized.</exception>
    /// <exception cref="InvalidOperationException">A boundary has already been declared.</exception>
    public EntityEventSubscription<TEntity, TFact> After(EmissionId emission)
    {
        if (string.IsNullOrWhiteSpace(emission.Value))
            throw new ArgumentException("A retained emission ID is required.", nameof(emission));
        if (StartAfter is not null)
            throw new InvalidOperationException("The subscription already declares a starting position.");
        return new(this) { StartAfter = emission };
    }

    internal EntityEventSubscription(EntityEventSubscription<TEntity, TFact> source, Expr predicate) : this(source)
    {
        Filter = source.Filter is null ? predicate : Expr.And(source.Filter, predicate);
        var analysis = ExprAnalyzer.Analyze(new(new("subscription.filter"), Filter,
            new ExprScope(bindings: [new(FactBinding, payload)], implicitBinding: FactBinding),
            ExprExpectation.Boolean));
        if (!analysis.Validation.IsValid)
            throw new ArgumentException(string.Join("; ", analysis.Validation.Diagnostics.Select(d => d.Message)), nameof(predicate));
        var bytes = CanonicalJsonWriter.GetCanonicalSequenceBytes(JsonSerializer.SerializeToElement<Expr>(Filter));
        FilterFingerprint = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Portable Boolean expression over the committed payload, or null for every matching event.</summary>
    public Expr? Filter { get; }

    /// <summary>Canonical predicate identity for durable subscription bindings. Null for unfiltered readers.</summary>
    public string? FilterFingerprint { get; }

    /// <summary>Restrict delivery using immutable event facts. Repeated filters are conjoined in declaration order.</summary>
    /// <param name="predicate">Portable Boolean expression over the declared payload.</param>
    /// <returns>A new subscription. The original is unchanged.</returns>
    /// <exception cref="ExpressionAuthoringException">The predicate cannot be lowered to a portable expression.</exception>
    public EntityEventSubscription<TEntity, TFact> Where(Expression<Func<TFact, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var author = new ExpressionAuthoring();
        var input = author.Input<TFact>(FactBinding.Value);
        var filter = new ExpressionLowerer(author.Clr.ResolveMemberPath)
            .LowerValue(predicate, [input], "subscription/filter").RequireValue();
        return new(this, filter.Value);
    }

    /// <summary>Bind a configuration value as a literal in a portable equality filter.</summary>
    /// <typeparam name="TValue">Portable scalar type of the selected value.</typeparam>
    /// <param name="field">Typed selector over the event payload.</param>
    /// <param name="value">Non-null comparison value frozen into the filter fingerprint at declaration time.</param>
    /// <returns>A new subscription with the same semantics as a literal equality in <see cref="Where"/>.</returns>
    /// <exception cref="ArgumentNullException">The selector or value is null.</exception>
    /// <exception cref="InvalidOperationException">The selected type does not support equality.</exception>
    /// <exception cref="ExpressionAuthoringException">The comparison cannot be lowered.</exception>
    public EntityEventSubscription<TEntity, TFact> WhereEquals<TValue>(
        Expression<Func<TFact, TValue>> field, TValue value) where TValue : notnull
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(value);
        var comparison = Expression.Equal(field.Body, Expression.Constant(value, typeof(TValue)));
        return Where(Expression.Lambda<Func<TFact, bool>>(comparison, field.Parameters));
    }

    bool PassesFilter(ObservationValue fact)
    {
        if (Filter is null) return true;
        PortableExpressionValue Resolve(ValueBindingId id) => id == FactBinding
            ? PortableExpressionValue.FromObservation(fact)
            : throw new InvalidOperationException("Unknown subscription binding.");
        var result = Evaluator.Evaluate(Filter, new PortableExpressionEvaluationContext.Callbacks
        {
            Binding = Resolve,
            Field = (id, path) => Resolve(id ?? FactBinding).Project(path),
            Parameter = _ => throw new InvalidOperationException("Subscription filters accept only event facts.")
        });
        return result.RequireObservation("Subscription filter").GetBoolean();
    }

    /// <summary>Stable consumer name within the source. Reuse it across worker replacements.</summary>
    public string Name { get; }
    /// <summary>Entity whose committed changes supply this subscription.</summary>
    public ShapeId EntityId { get; }
    /// <summary>Exact event identity, revision and fingerprint, independent of the producing command revision.</summary>
    public DomainEventContractReference Contract { get; }

    /// <summary>Test one staged emission against this exact event contract and its filters without delivery.</summary>
    /// <param name="emission">An intent from a decision on the subscription's source entity.</param>
    /// <returns>True when the proposed event would pass the payload filter. No cursor, grant or delivery is evaluated.</returns>
    /// <exception cref="ArgumentNullException">The emission is null.</exception>
    /// <exception cref="InvalidDataException">A matching revision has a different fingerprint or invalid payload.</exception>
    public bool Matches(TransitionEmissionIntent emission)
    {
        ArgumentNullException.ThrowIfNull(emission);
        return TryDecode(emission.Contract, emission.Payload, out _);
    }

    /// <summary>Apply the same contract and filter checks to a proposed net change.</summary>
    /// <param name="proposal">A possible event from a change preview, or null for no change.</param>
    /// <returns>True only for a matching owner, event contract and payload. No delivery state is read.</returns>
    /// <exception cref="InvalidDataException">A matching revision has a different fingerprint or invalid payload.</exception>
    public bool MatchesPreview(ProposedEntityEvent<TEntity, TFact>? proposal) =>
        proposal is not null && proposal.Event.EntityId == EntityId &&
        TryDecode(proposal.Event.Contract.Reference.Definition, proposal.Payload, out _);

    /// <summary>Decode only the declared event. A corrupt matching payload must stop checkpoint advancement.</summary>
    /// <param name="envelope">A committed interaction from the bound entity.</param>
    /// <param name="fact">The decoded fact on a match, otherwise the default value.</param>
    /// <returns>False for unrelated interactions, other event revisions or excluded facts.</returns>
    /// <exception cref="ArgumentNullException">The envelope is null.</exception>
    /// <exception cref="InvalidDataException">The revision has drifted or a concrete payload is missing.</exception>
    public bool TryRead(InteractionEnvelope envelope, [MaybeNullWhen(false)] out TFact fact)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope is DomainEventEnvelope emission)
            return TryDecode(emission.Contract.Definition, emission.Payload, out fact);
        fact = default;
        return false;
    }

    bool TryDecode(ExecutionDefinitionReference definition, PortableValue body, [MaybeNullWhen(false)] out TFact fact)
    {
        fact = default;
        if (definition.DefinitionId != Contract.Definition.DefinitionId ||
            definition.RevisionId != Contract.Definition.RevisionId)
            return false;
        if (definition != Contract.Definition || body.Contract != payload ||
            body.Value is not { } value || decode(value) is not { } decoded)
            throw new InvalidDataException($"Event does not match the declared contract for subscription '{Name}'.");
        if (!PassesFilter(value)) return false;
        fact = decoded;
        return true;
    }
}

/// <summary>Declare a portable event subscription using a known producer as a setup check.</summary>
public static class EntityEventSubscriptions
{
    /// <summary>Prepare a subscription for offline matching. This does not establish a live producer.</summary>
    /// <typeparam name="TEntity">Entity type.</typeparam>
    /// <typeparam name="TInput">Transition input.</typeparam>
    /// <typeparam name="TOutcome">Transition outcome.</typeparam>
    /// <typeparam name="TFact">Proposed event payload.</typeparam>
    /// <param name="preview">Change projection on the prepared transition.</param>
    /// <param name="name">Consumer identity.</param>
    /// <returns>An unfiltered subscription to the projection's event.</returns>
    /// <exception cref="ArgumentException">The preview is missing or the name is blank.</exception>
    public static EntityEventSubscription<TEntity, TFact> Subscribe<TEntity, TInput, TOutcome, TFact>(
        this OfflineChangePreview<TEntity, TInput, TOutcome, TFact> preview, string name)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(preview);
        return new(name, preview.Event) { Channel = (preview as EventChannel<TEntity, TInput, TOutcome, TFact>)?.Name };
    }

    /// <summary>Subscribe to the exact event across commands and future producer revisions on this entity.</summary>
    /// <typeparam name="TEntity">Entity type.</typeparam>
    /// <typeparam name="TInput">Command input.</typeparam>
    /// <typeparam name="TOutcome">Command result.</typeparam>
    /// <typeparam name="TFact">Declared event payload.</typeparam>
    /// <param name="producer">Command known to emit this event.</param>
    /// <param name="name">Durable consumer identity.</param>
    /// <param name="fact">The event handle used during command authoring.</param>
    /// <returns>A subscription with no connection or transport dependency.</returns>
    /// <exception cref="ArgumentException">A required argument is missing or the command lacks the event.</exception>
    public static EntityEventSubscription<TEntity, TFact> Subscribe<TEntity, TInput, TOutcome, TFact>(
        this EntityCommand<TEntity, TInput, TOutcome> producer, string name, EntityEvent<TEntity, TFact> fact)
        where TEntity : notnull where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(producer);
        if (!producer.Emits(fact))
            throw new ArgumentException($"Command '{producer.Transition.Reference.DefinitionId.Value}' does not emit '{fact.Id.Value}' at the declared revision.", nameof(fact));
        return new(name, fact);
    }
}
