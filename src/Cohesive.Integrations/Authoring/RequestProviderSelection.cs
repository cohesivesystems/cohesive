using System.Collections.Immutable;

namespace Cohesive.Integrations.Authoring;

/// <summary>One permitted destination in admission priority order.</summary>
/// <param name="Provider">Provider name in the request catalog.</param>
/// <param name="Capabilities">Service names offered by this account, compared ordinally.</param>
/// <param name="Connection">Exact account. Required offline or when the catalog has several accounts for this provider.</param>
public sealed record RequestProviderOffer(string Provider, IEnumerable<string> Capabilities, string? Connection = null);

/// <summary>Eligibility evidence for one permitted destination, without credentials or keys.</summary>
/// <param name="Destination">Exact account considered.</param>
/// <param name="Missing">Distinct unmet requirements in ordinal order.</param>
public sealed record RequestProviderCandidate(RequestDestination Destination, ImmutableArray<string> Missing)
{
    /// <summary>Whether this account alone satisfies the entire request.</summary>
    public bool Eligible => Missing.IsEmpty;
}

/// <summary>Offline decision for a new admission.</summary>
/// <param name="Destination">Selected account or null when no permitted destination qualifies.</param>
/// <param name="Candidates">All permitted accounts in declared order, including rejected accounts.</param>
public sealed record RequestProviderDecision(RequestDestination? Destination, ImmutableArray<RequestProviderCandidate> Candidates)
{
    /// <summary>Pin the eligible destinations in tie-breaking order and require a quote round before delivery.</summary>
    /// <param name="key">Immutable reservation key. Only the selected account receives it after ranking.</param>
    /// <returns>Local admission identity for a worker with a quote binding.</returns>
    /// <exception cref="InvalidOperationException">Missing or inconsistent selection.</exception>
    /// <exception cref="ArgumentException">Invalid key.</exception>
    public string PinForQuotes(string key) => "quote1:" + PinFallback(key);

    /// <summary>Freeze the selected account first, followed by the remaining eligible accounts in offer order.</summary>
    /// <param name="key">Stable key passed to each account. May contain colons.</param>
    /// <returns>One local identity for durable admission. Single-account decisions keep the original format.</returns>
    /// <exception cref="InvalidOperationException">No eligible destination or inconsistent candidates.</exception>
    /// <exception cref="ArgumentException">Invalid key.</exception>
    public string PinFallback(string key)
    {
        IdempotentJsonRequestKey.Validate(key);
        var eligible = Candidates.Where(c => c.Eligible).Select(c => c.Destination).ToArray();
        if (Destination is null || !eligible.Contains(Destination) || eligible.Distinct().Count() != eligible.Length)
            throw new InvalidOperationException("Expected a selected account and distinct eligible candidates.");
        return PinOrdered(eligible.OrderByDescending(d => d == Destination).ToArray(), key);
    }

    internal static string PinOrdered(RequestDestination[] accounts, string key)
    {
        if (accounts.Length == 1) return accounts[0].Pin(key);
        var names = accounts.Select(d => $"{d.Provider}/{d.Connection}");
        return $"route2:{string.Join(",", names)}:{key}";
    }
}

/// <summary>Frozen priority and capability rules for new admissions. Recovery uses the retained identity.</summary>
public sealed class RequestProviderSelection
{
    readonly ImmutableArray<(RequestDestination Destination, ImmutableArray<string> Capabilities)> offers;

    /// <summary>Freeze exact offers without binding a transport or resolving account defaults.</summary>
    /// <param name="permitted">Offers in admission order, each with an explicit connection. Empty denies all.</param>
    /// <remarks>This validates the policy only. Use the bound provider catalog for live account validation.</remarks>
    /// <exception cref="ArgumentNullException">The sequence, an offer or its capabilities are null.</exception>
    /// <exception cref="ArgumentException">Invalid services or names, missing connection or duplicate account.</exception>
    public RequestProviderSelection(IEnumerable<RequestProviderOffer> permitted)
        : this(permitted, static (provider, connection) => new RequestDestination(provider,
            connection ?? throw new ArgumentException("An offline offer needs an explicit connection.", nameof(permitted))))
    {
    }

    internal RequestProviderSelection(IEnumerable<RequestProviderOffer> permitted, Func<string,string?,RequestDestination> resolve)
    {
        ArgumentNullException.ThrowIfNull(permitted);
        var seen = new HashSet<RequestDestination>();
        offers = [.. permitted.Select(offer =>
        {
            ArgumentNullException.ThrowIfNull(offer);
            var destination = resolve(offer.Provider, offer.Connection);
            if (!seen.Add(destination))
                throw new ArgumentException("Duplicate permitted provider connection.", nameof(permitted));
            return (destination, Services(offer.Capabilities));
        })];
    }

    /// <summary>Prefer an eligible provider, falling back to the first eligible account in declaration order.</summary>
    /// <param name="required">Service names required together on one account.</param>
    /// <param name="preferred">Optional provider name. A preference cannot add a destination or waive a requirement.</param>
    /// <returns>The destination and the evidence for every permitted account. Does no I/O.</returns>
    /// <exception cref="ArgumentException">Requirements are null or contain a blank name.</exception>
    public RequestProviderDecision Choose(IEnumerable<string> required, string? preferred = null)
    {
        var services = Services(required);
        var candidates = ImmutableArray.CreateBuilder<RequestProviderCandidate>(offers.Length);
        RequestDestination? first = null, preference = null;
        foreach (var (destination, capabilities) in offers)
        {
            var candidate = new RequestProviderCandidate(destination,
                [.. services.Where(service => !capabilities.Contains(service, StringComparer.Ordinal))]);
            candidates.Add(candidate);
            if (!candidate.Eligible) continue;
            first ??= destination;
            if (destination.Provider == preferred) preference ??= destination;
        }
        return new(preference ?? first, candidates.MoveToImmutable());
    }

    internal static ImmutableArray<string> Services(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var names = IntegrationConnectionDocuments.Names(values);
        if (names.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Service names cannot be blank.", nameof(values));
        return names;
    }
}
