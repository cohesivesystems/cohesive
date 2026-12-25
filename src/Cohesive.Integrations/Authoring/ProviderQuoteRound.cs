using System.Collections.Frozen;
using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Concurrent read-only offers with a single deadline and stable admission-order ties.</summary>
/// <typeparam name="TInput">Immutable request sent to each eligible provider.</typeparam>
/// <typeparam name="TQuote">Provider response checked by the price projection.</typeparam>
/// <remarks>Keep the quote protocol and price units stable. Progress must be stored under the
/// delivery fence between calls. Only an interrupted observation round may be repeated.</remarks>
public sealed class ProviderQuoteRound<TInput,TQuote>
{
    readonly FrozenDictionary<RequestDestination, SingleAttemptRequest<TInput,TQuote>> bindings;
    readonly Func<TInput,TQuote,long?> price;

    /// <summary>Freeze exact accounts for this quote contract.</summary>
    /// <param name="window">One positive time limit for all providers together.</param>
    /// <param name="price">Comparable cost in common units, or null for an invalid or unrelated response.</param>
    /// <param name="accounts">Distinct destinations and side-effect-free single-attempt observations.</param>
    /// <exception cref="ArgumentException">Invalid deadline, missing binding, duplicate account or mixed contract.</exception>
    public ProviderQuoteRound(TimeSpan window, Func<TInput,TQuote,long?> price,
        params (RequestDestination Destination, SingleAttemptRequest<TInput,TQuote> Quote)[] accounts)
    {
        ArgumentNullException.ThrowIfNull(price);
        ArgumentNullException.ThrowIfNull(accounts);
        if (window < TimeSpan.FromMilliseconds(1) || window > TimeSpan.FromMilliseconds(int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(window));
        if (accounts.Length == 0 || accounts.Any(a => a.Destination is null || a.Quote is null))
            throw new ArgumentException("Supply quote bindings.", nameof(accounts));
        Definition = accounts[0].Quote.Definition;
        if (accounts.Any(a => a.Quote.Definition != Definition))
            throw new ArgumentException("Mixed quote contracts.", nameof(accounts));
        bindings = accounts.ToDictionary(a => a.Destination, a => a.Quote).ToFrozenDictionary();
        Window = window;
        this.price = price;
    }

    /// <summary>Exact observation contract used for deployment validation.</summary>
    public RequestContractReference Definition { get; }

    /// <summary>One shared response window, independent of the number of accounts.</summary>
    public TimeSpan Window { get; }

    readonly ProviderAdmission? admission;

    ProviderQuoteRound(ProviderQuoteRound<TInput,TQuote> source, ProviderAdmission limits)
    {
        (Window, Definition, price, bindings, admission) =
            (source.Window, source.Definition, source.price, source.bindings, limits);
    }

    /// <summary>Limit quoted reservations. Ordinary unquoted plans and quote calls are unaffected.</summary>
    /// <param name="limits">Shared admission instance for all quoted destinations.</param>
    /// <returns>A new binding with the same quote protocol. Use positive prices that fit a fresh allowance.</returns>
    /// <exception cref="ArgumentException">Missing account policy.</exception>
    public ProviderQuoteRound<TInput,TQuote> WithLimits(ProviderAdmission limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        limits.Require(bindings.Keys);
        return new(this, limits);
    }

    // The array is positional in the frozen plan. It cannot introduce an unapproved
    // account, and the checkpoint retains no response bodies or credentials.
    sealed record Selection(int Version, string Identity, string Quote, string Request, long?[] Prices, string? Progress);

    internal async Task<long?[]> CollectAsync(RequestDestination[] accounts, TInput input,
        TimeProvider clock, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var requests = accounts.Select(account => bindings.TryGetValue(account, out var request)
            ? request : throw new InvalidOperationException("Missing quote binding for a retained account.")).ToArray();
        var start = clock.GetTimestamp();
        using var timer = new CancellationTokenSource(Window, clock);
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        var token = round.Token;
        async Task<long?> Observe(SingleAttemptRequest<TInput,TQuote> request)
        {
            try
            {
                var reply = await request.ExecuteAsync(input, token).WaitAsync(token).ConfigureAwait(false);
                return clock.GetElapsedTime(start) < Window && !token.IsCancellationRequested ? price(input, reply) : null;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException or TimeoutException)
            {
                return null;
            }
        }
        var prices = await Task.WhenAll(requests.Select(Observe)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return prices;
    }

    /// <summary>Collect offers or advance the saved selection by one fallback Process node.</summary>
    /// <param name="fallback">Keyed delivery protocol for the same accounts.</param>
    /// <param name="identity">Retained quote or legacy delivery plan.</param>
    /// <param name="input">Original immutable payload.</param>
    /// <param name="checkpoint">Trusted committed progress, or null on the first attempt.</param>
    /// <param name="accepted">Project the winning receipt.</param>
    /// <param name="exhausted">Project a permanent refusal after every ranked offer declined.</param>
    /// <param name="noOffer">Project an empty round without inventing a provider refusal.</param>
    /// <param name="cancellationToken">Cancels the whole attempt without choosing a partial result.</param>
    /// <typeparam name="TResult">Successful receipt.</typeparam>
    /// <typeparam name="TFailure">Keyed terminal refusal.</typeparam>
    /// <typeparam name="TDisposition">Entity completion input.</typeparam>
    /// <returns>Progress to commit, a terminal disposition, or Deferred to retry the same checkpoint later.</returns>
    /// <remarks>Accounting failures propagate. Dispose of the attempt slot even on timeout.
    /// Cost must be positive and fit a fresh allowance when limits are configured.</remarks>
    /// <exception cref="ArgumentException">Bad identity or missing projection.</exception>
    /// <exception cref="InvalidOperationException">Missing account, incompatible checkpoint, invalid price or policy mismatch.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the attempt.</exception>
    /// <exception cref="HttpRequestException">Unresolved delivery requires keyed reconciliation.</exception>
    /// <exception cref="JsonException">An invalid delivery response cannot settle this account.</exception>
    public async Task<ProviderFallbackStep<TDisposition>> AdvanceAsync<TResult,TFailure,TDisposition>(
        RequestProviderFallback<TInput,TResult,TFailure> fallback, string identity, TInput input, string? checkpoint,
        Func<RoutedReceipt<TResult>,TDisposition> accepted, Func<TFailure,TDisposition> exhausted,
        Func<TDisposition> noOffer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(accepted);
        ArgumentNullException.ThrowIfNull(exhausted);
        ArgumentNullException.ThrowIfNull(noOffer);
        Selection? selection = null;
        Dictionary<RequestDestination,long>? costs = null;
        if (identity.StartsWith("quote1:", StringComparison.Ordinal))
        {
            var (accounts, key) = RequestProviderFallback<TInput,TResult,TFailure>.Parse(identity[7..]);
            IdempotentJsonRequestKey.Validate(key);
            var quote = Definition.Definition.Fingerprint.Value;
            var request = fallback.Definition.Definition.Fingerprint.Value;
            if (checkpoint is null)
            {
                var prices = await CollectAsync(accounts, input, TimeProvider.System, cancellationToken).ConfigureAwait(false);
                if (prices.All(p => p == null)) return new ProviderFallbackStep<TDisposition>.Complete(noOffer());
                var saved = new Selection(1, identity, quote, request, prices, null);
                return new ProviderFallbackStep<TDisposition>.Continue(JsonSerializer.Serialize(saved));
            }

            try { selection = JsonSerializer.Deserialize<Selection>(checkpoint); }
            catch (JsonException error) { throw new InvalidOperationException("Invalid quote checkpoint.", error); }
            if (selection is not { Version: 1, Prices: not null } || selection.Identity != identity ||
                selection.Quote != quote || selection.Request != request || selection.Prices.Length != accounts.Length ||
                selection.Prices.All(p => p == null))
                throw new InvalidOperationException("Quote checkpoint does not match this delivery.");
            var ranked = accounts.Zip(selection.Prices).Where(pair => pair.Second.HasValue)
                .OrderBy(pair => pair.Second).ToArray();
            identity = RequestProviderDecision.PinOrdered(ranked.Select(pair => pair.First).ToArray(), key);
            if (admission != null)
                costs = ranked.ToDictionary(pair => pair.First, pair => pair.Second!.Value);
            checkpoint = selection.Progress;
        }

        var step = await fallback.AdvanceCoreAsync(identity, input, checkpoint, costs == null ? null : admission,
            costs, cancellationToken).ConfigureAwait(false);
        if (step is ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Deferred)
            return new ProviderFallbackStep<TDisposition>.Deferred();
        if (step is ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Continue next)
            return new ProviderFallbackStep<TDisposition>.Continue(selection == null ? next.Checkpoint :
                JsonSerializer.Serialize(selection with { Progress = next.Checkpoint }));
        var terminal = ((ProviderFallbackStep<ProviderDecision<RoutedReceipt<TResult>,TFailure>>.Complete)step).Decision;
        return new ProviderFallbackStep<TDisposition>.Complete(terminal switch
        {
            ProviderDecision<RoutedReceipt<TResult>,TFailure>.Accepted ok => accepted(ok.Receipt),
            ProviderDecision<RoutedReceipt<TResult>,TFailure>.Rejected no => exhausted(no.Reason),
            _ => throw new InvalidOperationException("Unknown delivery outcome.")
        });
    }
}
