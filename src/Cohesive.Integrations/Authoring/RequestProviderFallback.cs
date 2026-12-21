using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Receipt paired with the single-account identity to retain for subsequent work.</summary>
/// <typeparam name="TResult">The provider's successful result.</typeparam>
/// <param name="Identity">Exact winning destination pinned with the original wire key.</param>
/// <param name="Receipt">Provider response for that key.</param>
public sealed record RoutedReceipt<TResult>(string Identity, TResult Receipt);

/// <summary>Execute a frozen sequence of accounts, advancing only on durable non-acceptance.</summary>
/// <typeparam name="TInput">Immutable request payload.</typeparam>
/// <typeparam name="TResult">Receipt type.</typeparam>
/// <typeparam name="TFailure">Declared terminal failure type.</typeparam>
/// <remarks>All accounts must permanently exclude a commitment after refusing a key and replay
/// both outcomes throughout the recovery window. Each retry reconstructs progress from those facts.</remarks>
public sealed class RequestProviderFallback<TInput,TResult,TFailure>
{
    readonly RequestProviders<TInput,ProviderDecision<TResult,TFailure>> providers;
    readonly Func<string,TFailure,bool> confirmsNonAcceptance;

    /// <summary>Require a keyed lookup protocol and explicit evidence for proceeding to another account.</summary>
    /// <param name="providers">Exact account bindings for the same request, including historical accounts.</param>
    /// <param name="confirmsNonAcceptance">Validate a retained refusal against the original wire key.</param>
    /// <exception cref="ArgumentException">Missing arguments or an account without keyed decision lookup.</exception>
    public RequestProviderFallback(RequestProviders<TInput,ProviderDecision<TResult,TFailure>> providers,
        Func<string,TFailure,bool> confirmsNonAcceptance)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(confirmsNonAcceptance);
        if (!providers.SupportsDecisionLookup)
            throw new ArgumentException("Every account must support keyed lookup of receipts and refusals.", nameof(providers));
        this.providers = providers;
        this.confirmsNonAcceptance = confirmsNonAcceptance;
    }

    /// <summary>Exact request contract for delivery binding.</summary>
    public RequestContractReference Definition => providers.Definition;

    /// <summary>Reconcile in admission order. Neither a miss nor a transport error authorizes switching.</summary>
    /// <param name="identity">Pinned fallback plan or legacy single-account identity.</param>
    /// <param name="input">Original input.</param>
    /// <param name="cancellationToken">Cancels this attempt.</param>
    /// <returns>The winning account receipt, or the final refusal after all accounts definitively declined.</returns>
    /// <exception cref="ArgumentException">Malformed identity or duplicate account.</exception>
    /// <exception cref="InvalidOperationException">A retained binding is unavailable.</exception>
    /// <exception cref="JsonException">A response is malformed or does not prove non-acceptance.</exception>
    /// <exception cref="HttpRequestException">Transport error or unexpected status.</exception>
    /// <exception cref="OperationCanceledException">The attempt was cancelled or timed out.</exception>
    public async Task<ProviderDecision<RoutedReceipt<TResult>,TFailure>> ExecuteAsync(
        string identity, TInput input, CancellationToken cancellationToken = default)
    {
        var (accounts, key) = Parse(identity);
        foreach (var account in accounts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pinned = account.Pin(key);
            var decision = await providers.ExecuteAsync(pinned, input, cancellationToken).ConfigureAwait(false);
            if (decision is ProviderDecision<TResult,TFailure>.Accepted success)
                return new ProviderDecision<RoutedReceipt<TResult>,TFailure>.Accepted(new(pinned, success.Receipt));
            if (decision is not ProviderDecision<TResult,TFailure>.Rejected refusal ||
                !confirmsNonAcceptance(key, refusal.Reason))
                throw new JsonException("Expected an irrevocable refusal of the submitted key.");
            if (account == accounts[^1])
                return new ProviderDecision<RoutedReceipt<TResult>,TFailure>.Rejected(refusal.Reason);
        }
        throw new InvalidOperationException("No pinned account.");
    }

    static (RequestDestination[] Accounts, string Key) Parse(string identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (identity.StartsWith("route1:", StringComparison.Ordinal))
        {
            var (account, key) = RequestDestination.Unpin(identity);
            return ([account], key);
        }
        var parts = identity.Split(':', 3);
        if (parts.Length != 3 || parts[0] != "route2")
            throw new ArgumentException("Expected a pinned fallback plan.", nameof(identity));
        var accounts = parts[1].Split(',').Select(pair =>
        {
            var names = pair.Split('/');
            if (names.Length != 2) throw new ArgumentException("Invalid fallback account.", nameof(identity));
            return new RequestDestination(names[0], names[1]);
        }).ToArray();
        if (accounts.Distinct().Count() != accounts.Length)
            throw new ArgumentException("Repeated fallback account.", nameof(identity));
        return (accounts, parts[2]);
    }
}
