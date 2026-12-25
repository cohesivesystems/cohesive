using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Text.Json;
using Cohesive.Authoring;
using Cohesive.Model;

namespace Cohesive.Integrations.Authoring;

/// <summary>Admission rules for reactions to committed facts, independent of transport and storage.</summary>
public static class Reaction
{
    internal const string Fact = "reaction/fact";
    internal const string Route = "reaction/route";

    /// <summary>Require exactly one route and reserve the publishing subject until a matching success.</summary>
    /// <typeparam name="TFact">Event payload.</typeparam>
    /// <typeparam name="TRoute">Non-secret, JSON round-trippable routing record.</typeparam>
    /// <typeparam name="TResult">Process result.</typeparam>
    /// <param name="routes">Finite snapshot. Duplicate or null route keys are invalid.</param>
    /// <param name="match">One or more event-to-route field equalities joined with AND.</param>
    /// <param name="releaseOn">Only this successful result releases the reservation.</param>
    /// <returns>An immutable rule reusable across compatible subscriptions.</returns>
    /// <exception cref="ArgumentException">An argument is missing, the join is unsupported or a route key is invalid.</exception>
    /// <exception cref="ExpressionAuthoringException">The predicate cannot be lowered.</exception>
    /// <exception cref="JsonException">Routing records cannot round-trip.</exception>
    public static ReactionAdmission<TFact, TRoute, TResult> Exclusive<TFact, TRoute, TResult>(
        IEnumerable<TRoute> routes, Expression<Func<TFact, TRoute, bool>> match, TResult releaseOn)
        where TFact : notnull where TRoute : notnull
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(releaseOn);
        var author = new ExpressionAuthoring();
        var fact = author.Input<TFact>(Fact);
        var route = author.Input<TRoute>(Route);
        var predicate = new ExpressionLowerer(author.Clr.ResolveMemberPath)
            .LowerValue(match, [fact, route], "reaction/match").RequireValue().Value;
        return new(predicate, JsonSerializer.Serialize(routes), ObservationValue.FromObject(releaseOn));
    }
}

/// <summary>A required per-subject reaction. A missing route rejects publication, unlike a subscription filter.</summary>
/// <typeparam name="TFact">Event payload.</typeparam>
/// <typeparam name="TRoute">One destination record.</typeparam>
/// <typeparam name="TResult">Successful result type.</typeparam>
public sealed class ReactionAdmission<TFact, TRoute, TResult> where TFact : notnull where TRoute : notnull
{
    readonly (FieldPath Fact, FieldPath Route)[] keys;
    readonly Dictionary<ObservationValue, JsonElement> index = new();

    internal ReactionAdmission(Expr match, string snapshot, ObservationValue releaseOn)
    {
        Match = match;
        ReleaseOn = releaseOn;
        keys = [.. Equalities(match)];
        Snapshot = snapshot;
        // Use the same retained representation at publication and after restart.
        foreach (var item in JsonSerializer.Deserialize<JsonElement[]>(snapshot) ?? throw new JsonException("Missing routes."))
        {
            var key = Key(ObservationValue.FromObject(Decode(item)), fact: false);
            if (key is null || !index.TryAdd(key.Value, item))
                throw new ArgumentException("Each reaction route requires a unique non-null key.", nameof(snapshot));
        }
    }

    /// <summary>The portable event-to-route predicate, independent of the current route edition.</summary>
    public Expr Match { get; }
    /// <summary>Exact terminal result that permits a subsequent publication.</summary>
    public ObservationValue ReleaseOn { get; }
    internal string Snapshot { get; }

    /// <summary>Resolve a proposed fact offline without taking a claim or checking live availability.</summary>
    /// <param name="fact">Proposed event payload.</param>
    /// <param name="route">A fresh copy of the matching route, or default on a miss.</param>
    /// <returns>True when the event key has a destination in this edition.</returns>
    /// <exception cref="ArgumentNullException">The fact is null.</exception>
    public bool TryResolve(TFact fact, [MaybeNullWhen(false)] out TRoute route)
    {
        ArgumentNullException.ThrowIfNull(fact);
        if (Key(ObservationValue.FromObject(fact), fact: true) is { } key && index.TryGetValue(key, out var item))
        {
            route = Decode(item);
            return true;
        }
        route = default;
        return false;
    }

    internal bool Allows(TFact fact) =>
        Key(ObservationValue.FromObject(fact), fact: true) is { } key && index.ContainsKey(key);

    internal Func<TFact, TRoute> Restore(string snapshot)
    {
        var pinned = snapshot == Snapshot ? this : new ReactionAdmission<TFact, TRoute, TResult>(Match, snapshot, ReleaseOn);
        return fact => pinned.TryResolve(fact, out var route) ? route :
            throw new InvalidDataException("Admitted event has no route in its retained reaction policy.");
    }

    static TRoute Decode(JsonElement item) => item.Deserialize<TRoute>() ?? throw new JsonException("Missing reaction route.");

    ObservationValue? Key(ObservationValue row, bool fact)
    {
        var parts = new ObservationValue[keys.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!row.TryGetField(fact ? keys[i].Fact : keys[i].Route, out parts[i]) ||
                parts[i].Kind is ObservationValueKind.Null or ObservationValueKind.Undefined)
                return null;
        }
        return ObservationValue.FromArray(parts);
    }

    static IEnumerable<(FieldPath, FieldPath)> Equalities(Expr term)
    {
        if (term is BinaryExpr { Operator: BinaryOperator.And } pair)
        {
            foreach (var key in Equalities(pair.Left)) yield return key;
            foreach (var key in Equalities(pair.Right)) yield return key;
            yield break;
        }
        if (term is BinaryExpr { Operator: BinaryOperator.Eq, Left: FieldExpr a, Right: FieldExpr b } &&
            (a.Binding?.Value, b.Binding?.Value) is (Reaction.Fact, Reaction.Route) or (Reaction.Route, Reaction.Fact))
        {
            yield return a.Binding?.Value == Reaction.Fact ? (a.Path, b.Path) : (b.Path, a.Path);
            yield break;
        }
        throw new ArgumentException("Match event fields to route fields with equality and AND only.", nameof(term));
    }
}
