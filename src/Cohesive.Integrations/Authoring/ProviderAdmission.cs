using System.Collections.Frozen;

namespace Cohesive.Integrations.Authoring;

/// <summary>Limits for one external account. Spend uses the quote projection's integer units.</summary>
public sealed record ProviderAllowance
{
    /// <summary>Maximum distinct keys first admitted per period, including terminal refusals.</summary>
    public int Quota { get; }
    /// <summary>Maximum simultaneous keyed attempts per admission instance, across all periods.</summary>
    public int Concurrency { get; }
    /// <summary>Maximum sum of accepted and unresolved prices per period.</summary>
    public long Spend { get; }

    /// <summary>Declare independent positive limits.</summary>
    /// <param name="quota">Distinct keys per period.</param>
    /// <param name="concurrency">Active attempts per host.</param>
    /// <param name="spend">Budget per period in the same units as price.</param>
    /// <exception cref="ArgumentOutOfRangeException">A limit is not positive.</exception>
    public ProviderAllowance(int quota, int concurrency, long spend)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quota);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(spend);
        (Quota, Concurrency, Spend) = (quota, concurrency, spend);
    }
}

/// <summary>Durable charge authority shared by all workers of a provider account.</summary>
/// <remarks>Retain each resource/key for its entire recovery horizon. Never forget an uncertain outcome.</remarks>
public interface IProviderSpendLedger
{
    /// <summary>Atomically reuse an existing hold or consume one key and its price before I/O.</summary>
    /// <param name="resource">Stable external account and key namespace.</param>
    /// <param name="key">Original wire key.</param>
    /// <param name="price">Pinned cost in integer units.</param>
    /// <param name="period">Positive monotone billing interval for new keys.</param>
    /// <param name="allowance">Policy shared by all callers in this period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False for temporary exhaustion. Existing charges stay in their original period.</returns>
    /// <exception cref="InvalidOperationException">A retained price or policy conflicts.</exception>
    ValueTask<bool> TryHoldAsync(string resource, string key, long price, long period, ProviderAllowance allowance, CancellationToken ct);

    /// <summary>After irrevocable non-acceptance, return the original cost once. Never restore quota.</summary>
    /// <param name="resource">Original account.</param>
    /// <param name="key">Verified refused key.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidOperationException">No charge exists.</exception>
    ValueTask RefuseAsync(string resource, string key, CancellationToken ct);
}

/// <summary>Gate the current priced Process request without changing eligibility or fallback order.</summary>
/// <remarks>Share a single instance per host. Connection aliases sharing a quota must share one resource
/// and wire-key namespace. Use disjoint keys for distinct intents. Local slots never outlive a call.</remarks>
public sealed class ProviderAdmission
{
    readonly IProviderSpendLedger ledger;
    readonly Func<long> period;
    readonly FrozenDictionary<RequestDestination, Gate> accounts;
    sealed record Gate(string Resource, ProviderAllowance Policy, SemaphoreSlim Slots);

    /// <summary>Bind exact accounts and an authoritative period source to durable accounting.</summary>
    /// <param name="ledger">Atomic debit authority.</param>
    /// <param name="period">Current positive interval. Return zero to defer when unavailable.</param>
    /// <param name="bindings">Unique destinations with stable resource names and positive allowances.</param>
    /// <exception cref="ArgumentException">Missing binding, duplicate account or inconsistent resource policy.</exception>
    public ProviderAdmission(IProviderSpendLedger ledger, Func<long> period,
        params (RequestDestination Account, string Resource, ProviderAllowance Allowance)[] bindings)
    {
        this.ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        this.period = period ?? throw new ArgumentNullException(nameof(period));
        ArgumentNullException.ThrowIfNull(bindings);
        if (bindings.Length == 0) throw new ArgumentException("Supply at least one account.", nameof(bindings));
        var resources = new Dictionary<string, Gate>(StringComparer.Ordinal);
        var destinations = new Dictionary<RequestDestination, Gate>();
        foreach (var (account, resource, policy) in bindings)
        {
            ArgumentNullException.ThrowIfNull(account);
            ArgumentNullException.ThrowIfNull(policy);
            ArgumentException.ThrowIfNullOrWhiteSpace(resource);
            if (!resources.TryGetValue(resource, out var gate))
                resources.Add(resource, gate = new(resource, policy, new(policy.Concurrency, policy.Concurrency)));
            if (gate.Policy != policy || !destinations.TryAdd(account, gate))
                throw new ArgumentException("Duplicate account or inconsistent resource allowance.", nameof(bindings));
        }
        accounts = destinations.ToFrozenDictionary();
    }

    internal void Require(IEnumerable<RequestDestination> destinations)
    {
        if (destinations.Any(d => !accounts.ContainsKey(d)))
            throw new ArgumentException("Bind an allowance for every quoted destination.", nameof(destinations));
    }

    internal sealed class Attempt(SemaphoreSlim slots, IProviderSpendLedger ledger, string resource, string key) : IDisposable
    {
        internal ValueTask RefuseAsync(CancellationToken ct) => ledger.RefuseAsync(resource, key, ct);
        public void Dispose() => slots.Release();
    }

    internal async ValueTask<Attempt?> EnterAsync(RequestDestination account, string key, long price, CancellationToken ct)
    {
        var gate = accounts[account];
        if (price <= 0 || price > gate.Policy.Spend)
            throw new InvalidOperationException("The price must fit a fresh provider allowance.");
        ct.ThrowIfCancellationRequested();
        if (!gate.Slots.Wait(0)) return null;
        var granted = false;
        try
        {
            var current = period();
            granted = current > 0 && await ledger.TryHoldAsync(gate.Resource, key, price, current, gate.Policy, ct)
                .ConfigureAwait(false);
            return granted ? new Attempt(gate.Slots, ledger, gate.Resource, key) : null;
        }
        finally
        {
            if (!granted) gate.Slots.Release();
        }
    }
}
