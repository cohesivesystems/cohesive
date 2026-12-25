using System.Collections.Immutable;
using System.Linq.Expressions;
using System.Text.Json;
using Cohesive.Authoring;
using Cohesive.Model;

namespace Cohesive.Integrations.Authoring;

/// <summary>Capabilities required together on one account and an optional preference among eligible providers.</summary>
/// <param name="Key">Profile identity selected by the event.</param>
/// <param name="Required">Required service names.</param>
/// <param name="Preferred">Eligible provider to rank first.</param>
public sealed record ProviderRequirement(string Key, IEnumerable<string> Required, string? Preferred = null);

/// <summary>Permitted destinations for a routing key.</summary>
/// <param name="Key">Pool identity selected by the event.</param>
/// <param name="Offers">Permitted accounts in fallback order.</param>
public sealed record ProviderPool(string Key, IEnumerable<RequestProviderOffer> Offers);

/// <summary>One retained, non-secret decision for a required reaction.</summary>
/// <param name="Profile">Selected demand.</param>
/// <param name="Pool">Selected supply.</param>
/// <param name="Provider">Winning provider.</param>
/// <param name="Connection">Winning account.</param>
public sealed record ProviderRoute(string Profile, string Pool, string Provider, string Connection);

/// <summary>Choose one provider by permitted pool, required services, preference and declaration order.</summary>
/// <remarks>Selectors remain portable field expressions. Exclusive admission retains only the finite
/// winning routes so recovery does not reevaluate an earlier decision against today's offers.</remarks>
/// <typeparam name="TFact">Committed or proposed event payload.</typeparam>
public sealed class ProviderRouting<TFact> where TFact : notnull
{
    readonly Dictionary<string, (ImmutableArray<string> Required, string? Preferred)> requirements = new(StringComparer.Ordinal);
    readonly Dictionary<string, RequestProviderSelection> selections = new(StringComparer.Ordinal);

    /// <summary>Freeze a single-provider policy for preview and live admission.</summary>
    /// <param name="profile">Field selecting a requirement profile.</param>
    /// <param name="pool">Field selecting the ordered offer set.</param>
    /// <param name="profiles">Unique requirements by profile.</param>
    /// <param name="pools">Unique pools with explicit accounts.</param>
    /// <exception cref="ArgumentException">Invalid selectors, duplicate keys or invalid requirements or offers.</exception>
    /// <exception cref="ExpressionAuthoringException">A selector cannot be lowered.</exception>
    public ProviderRouting(Expression<Func<TFact, string>> profile, Expression<Func<TFact, string>> pool,
        IEnumerable<ProviderRequirement> profiles, IEnumerable<ProviderPool> pools)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(pools);
        Profile = Field(profile, Reaction.Fact);
        Pool = Field(pool, Reaction.Fact);
        foreach (var item in profiles)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Key);
            requirements.Add(item.Key, (RequestProviderSelection.Services(item.Required), item.Preferred));
        }
        foreach (var item in pools)
        {
            ArgumentNullException.ThrowIfNull(item);
            ArgumentException.ThrowIfNullOrWhiteSpace(item.Key);
            selections.Add(item.Key, new(item.Offers));
        }
    }

    /// <summary>Event field selecting required capabilities.</summary>
    public FieldExpr Profile { get; }
    /// <summary>Event field selecting permitted accounts.</summary>
    public FieldExpr Pool { get; }

    static FieldExpr Field<T>(Expression<Func<T, string>> selector, string binding) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(selector);
        var author = new ExpressionAuthoring();
        var input = author.Input<T>(binding);
        return new ExpressionLowerer(author.Clr.ResolveMemberPath)
            .LowerValue(selector, [input], "provider/key").RequireValue().Value as FieldExpr
            ?? throw new ArgumentException("Select a single routing field.", nameof(selector));
    }

    /// <summary>Explain a proposed selection in offer order without reserving any resources.</summary>
    /// <param name="fact">Proposed or committed fact.</param>
    /// <returns>Winner and eligibility evidence. An unknown key has no eligible route.</returns>
    /// <exception cref="ArgumentNullException">The fact is null.</exception>
    public RequestProviderDecision Choose(TFact fact)
    {
        ArgumentNullException.ThrowIfNull(fact);
        var row = ObservationValue.FromObject(fact);
        if (!row.TryGetField(Profile.Path, out var profile) || profile.GetString() is not { } p ||
            !row.TryGetField(Pool.Path, out var pool) || pool.GetString() is not { } q ||
            !requirements.ContainsKey(p) || !selections.ContainsKey(q)) return new(null, []);
        return Choose(p, q);
    }

    RequestProviderDecision Choose(string profile, string pool)
    {
        var demand = requirements[profile];
        return selections[pool].Choose(demand.Required, demand.Preferred);
    }

    /// <summary>Compile the winning accounts into the existing versioned, indexed reaction rule.</summary>
    /// <typeparam name="TResult">Process result.</typeparam>
    /// <param name="releaseOn">Successful result that releases the subject.</param>
    /// <returns>One matching route is required. Missing and ineligible keys deny admission.</returns>
    /// <exception cref="ArgumentNullException">The release result is null.</exception>
    public ReactionAdmission<TFact, ProviderRoute, TResult> Exclusive<TResult>(TResult releaseOn)
    {
        ArgumentNullException.ThrowIfNull(releaseOn);
        var routes = from profile in requirements.Keys.Order(StringComparer.Ordinal)
                     from pool in selections.Keys.Order(StringComparer.Ordinal)
                     let choice = Choose(profile, pool).Destination
                     where choice is not null
                     select new ProviderRoute(profile, pool, choice.Provider, choice.Connection);
        var match = new BinaryExpr(BinaryOperator.And,
            new BinaryExpr(BinaryOperator.Eq, Profile, Field<ProviderRoute>(r => r.Profile, Reaction.Route)),
            new BinaryExpr(BinaryOperator.Eq, Pool, Field<ProviderRoute>(r => r.Pool, Reaction.Route)));
        return new(match, JsonSerializer.Serialize(routes), ObservationValue.FromObject(releaseOn));
    }
}
