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

    internal EntityEventSubscription(string name, EntityEvent<TEntity, TFact> fact)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        decode = ObservationMaterializer.PrepareJsonValue<TFact>();
        Name = name;
        EntityId = fact.EntityId;
        Contract = fact.Contract.Reference;
        payload = fact.Contract.Definition.Payload.Contract;
    }

    EntityEventSubscription(EntityEventSubscription<TEntity, TFact> source, Expr predicate)
    {
        Name = source.Name;
        EntityId = source.EntityId;
        Contract = source.Contract;
        decode = source.decode;
        payload = source.payload;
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

    bool Matches(ObservationValue fact)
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

    /// <summary>Decode only the declared event. A corrupt matching payload must stop checkpoint advancement.</summary>
    /// <param name="envelope">A committed interaction from the bound entity.</param>
    /// <param name="fact">The decoded fact on a match, otherwise the default value.</param>
    /// <returns>False for unrelated interactions, other event revisions or excluded facts.</returns>
    /// <exception cref="ArgumentNullException">The envelope is null.</exception>
    /// <exception cref="InvalidDataException">The revision has drifted or a concrete payload is missing.</exception>
    public bool TryRead(InteractionEnvelope envelope, [MaybeNullWhen(false)] out TFact fact)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        fact = default;
        if (envelope is not DomainEventEnvelope emission ||
            emission.Contract.Definition.DefinitionId != Contract.Definition.DefinitionId ||
            emission.Contract.Definition.RevisionId != Contract.Definition.RevisionId)
            return false;
        if (emission.Contract != Contract || emission.Payload.Contract != payload ||
            emission.Payload.Value is not { } value || decode(value) is not { } decoded)
            throw new InvalidDataException($"Event does not match the declared contract for subscription '{Name}'.");
        if (!Matches(value)) return false;
        fact = decoded;
        return true;
    }
}

/// <summary>Declare a portable event subscription using a known producer as a setup check.</summary>
public static class EntityEventSubscriptions
{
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
