using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Receipt paired with the single-account identity to retain for subsequent work.</summary>
/// <typeparam name="TResult">The provider's successful result.</typeparam>
/// <param name="Identity">Exact winning destination pinned with the original wire key.</param>
/// <param name="Receipt">Provider response for that key.</param>
public sealed record RoutedReceipt<TResult>(string Identity, TResult Receipt);

/// <summary>One provider attempt. Commit the checkpoint before requesting another step.</summary>
/// <typeparam name="T">Final provider decision.</typeparam>
public abstract record ProviderFallbackStep<T>
{
    private ProviderFallbackStep() { }

    /// <summary>Capacity is unavailable. Retain the existing checkpoint and retry later.</summary>
    public sealed record Deferred : ProviderFallbackStep<T>;

    /// <summary>A validated refusal selected another Request node.</summary>
    /// <param name="Checkpoint">Opaque durable state for this exact key, graph and ordered destinations.</param>
    public sealed record Continue(string Checkpoint) : ProviderFallbackStep<T>;

    /// <summary>A receipt or final refusal terminates the Process.</summary>
    /// <param name="Decision">Decision to commit while clearing the checkpoint.</param>
    public sealed record Complete(T Decision) : ProviderFallbackStep<T>;
}

/// <summary>Execute a frozen sequence of accounts, advancing only on durable non-acceptance.</summary>
/// <typeparam name="TInput">Immutable request payload.</typeparam>
/// <typeparam name="TResult">Receipt type.</typeparam>
/// <typeparam name="TFailure">Declared terminal failure type.</typeparam>
/// <remarks>All accounts must permanently exclude a commitment after refusing a key and replay
/// both outcomes throughout the recovery window. Use AdvanceAsync with trusted checkpoint storage to avoid revisiting confirmed refusals.</remarks>
public sealed class RequestProviderFallback<TInput,TResult,TFailure>
{
    readonly RequestProviders<TInput,ProviderDecision<TResult,TFailure>> providers;
    readonly ProviderFallbackProcess process;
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
        process = providers.FallbackProcess();
        this.providers = providers;
        this.confirmsNonAcceptance = confirmsNonAcceptance;
    }

    /// <summary>Exact request contract for delivery binding.</summary>
    public RequestContractReference Definition => providers.Definition;

    /// <summary>Inspect the compiled Process for a frozen plan without contacting a provider.</summary>
    /// <param name="identity">The pinned identity. The graph excludes the wire key.</param>
    /// <returns>Request nodes with exact account names and terminal outcome continuations.</returns>
    /// <exception cref="ArgumentException">The identity is malformed.</exception>
    public ExecutionDefinitionDocument Describe(string identity) => process.Prepare(Parse(identity).Accounts).Graph.Document;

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
        string? checkpoint = null;
        while (true)
        {
            var step = await AdvanceAsync(identity, input, checkpoint, cancellationToken).ConfigureAwait(false);
            if (step is ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Complete done)
                return done.Decision;
            checkpoint = ((ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Continue)step).Checkpoint;
        }
    }

    /// <summary>Execute only the next Request of a pinned fallback Process.</summary>
    /// <param name="identity">Original frozen fallback plan or single-account identity.</param>
    /// <param name="input">The immutable original request input.</param>
    /// <param name="checkpoint">Trusted state returned on the last committed refusal, or null on first delivery.</param>
    /// <param name="cancellationToken">Cancel without advancing from the current account.</param>
    /// <returns>A checkpoint to persist before any further delivery or the terminal decision.</returns>
    /// <exception cref="ArgumentException">The pinned identity is malformed.</exception>
    /// <exception cref="InvalidOperationException">The checkpoint is incompatible or the current account is unavailable.</exception>
    /// <exception cref="JsonException">A reply is invalid or fails the refusal test.</exception>
    /// <exception cref="HttpRequestException">An unresolved response or transport failure requires retry.</exception>
    /// <exception cref="OperationCanceledException">This attempt was cancelled.</exception>
    public Task<ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>> AdvanceAsync(
        string identity, TInput input, string? checkpoint, CancellationToken cancellationToken = default)
        => AdvanceCoreAsync(identity, input, checkpoint, null, null, cancellationToken);

    internal async Task<ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>> AdvanceCoreAsync(
        string identity, TInput input, string? checkpoint, ProviderAdmission? admission,
        IReadOnlyDictionary<RequestDestination,long>? prices, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (accounts, key) = Parse(identity);
        var plan = process.Prepare(accounts);
        var position = process.Resume(plan, identity, checkpoint);
        var destination = plan.Destinations[position.Current.Id];
        var pinned = destination.Pin(key);
        using var attempt = admission == null ? null : await admission.EnterAsync(
            destination, key, prices![destination], cancellationToken).ConfigureAwait(false);
        if (admission != null && attempt == null)
            return new ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Deferred();
        var decision = await providers.ExecuteAsync(pinned, input, cancellationToken).ConfigureAwait(false);
        if (decision is ProviderDecision<TResult,TFailure>.Accepted success)
        {
            process.Settle(position, identity, accepted: true);
            return new ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Complete(
                new ProviderDecision<RoutedReceipt<TResult>,TFailure>.Accepted(new(pinned, success.Receipt)));
        }
        if (decision is not ProviderDecision<TResult,TFailure>.Rejected refusal ||
            !confirmsNonAcceptance(key, refusal.Reason))
            throw new JsonException("Expected an irrevocable refusal of the submitted key.");
        if (attempt != null) await attempt.RefuseAsync(cancellationToken).ConfigureAwait(false);
        var next = process.Settle(position, identity, accepted: false);
        return next is null
            ? new ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Complete(
                new ProviderDecision<RoutedReceipt<TResult>,TFailure>.Rejected(refusal.Reason))
            : new ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Continue(next);
    }

    internal static (RequestDestination[] Accounts, string Key) Parse(string identity)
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
