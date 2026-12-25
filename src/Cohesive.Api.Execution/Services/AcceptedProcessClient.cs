using System.Diagnostics;
using System.Net;

namespace Cohesive.Api.Execution.Services;

/// <summary>Client-side polling for local accepted-process result routes.</summary>
public static class AcceptedProcessClient
{
    /// <summary>GETs the admitted result until the first response other than HTTP 202.</summary>
    /// <remarks>Only pending responses are retried. A positive Retry-After overrides the one-second
    /// fallback. The caller owns authentication, redirect policy and the returned response.
    /// No command is submitted or replayed. The deadline covers polling through terminal headers.</remarks>
    /// <param name="client">Caller-owned HTTP client with the service base address.</param>
    /// <param name="resultLocation">Local absolute path from the admission receipt or Location header.</param>
    /// <param name="timeout">Positive finite polling budget, at most the runtime timer limit.</param>
    /// <param name="cancellationToken">Cancels requests and delays.</param>
    /// <returns>The terminal response, including any error body. The caller must dispose it.</returns>
    /// <exception cref="ArgumentNullException">The client or location is null.</exception>
    /// <exception cref="ArgumentException">The client lacks a base address or the location is not a local path.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is nonpositive or outside the timer range.</exception>
    /// <exception cref="OperationCanceledException">The caller canceled or a timeout elapsed.</exception>
    /// <exception cref="HttpRequestException">The HTTP request failed.</exception>
    public static async Task<HttpResponseMessage> PollAsync(HttpClient client, string resultLocation, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(resultLocation);
        if (client.BaseAddress is not { } origin)
            throw new ArgumentException("Polling requires the service base address.", nameof(client));
        if (!resultLocation.StartsWith('/') || resultLocation.StartsWith("//", StringComparison.Ordinal)
            || resultLocation.Contains('\\') || resultLocation.Contains('#') || resultLocation.Any(char.IsControl)
            || !Uri.TryCreate(origin, resultLocation, out var address) || address.Authority != origin.Authority
            || address.Scheme != origin.Scheme)
            throw new ArgumentException("Expected a local result path.", nameof(resultLocation));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var started = Stopwatch.GetTimestamp();
        deadline.CancelAfter(timeout);
        while (true)
        {
            if (Stopwatch.GetElapsedTime(started) >= timeout) deadline.Cancel();
            deadline.Token.ThrowIfCancellationRequested();
            var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Accepted) return response;
            TimeSpan delay;
            using (response)
            {
                var retry = response.Headers.RetryAfter;
                var requested = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow);
                delay = requested is { } wait && wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1);
            }
            // When the server asks us to wait beyond the deadline, only cancellation can wake the poll.
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            await Task.Delay(delay >= remaining ? Timeout.InfiniteTimeSpan : delay, deadline.Token).ConfigureAwait(false);
        }
    }
}
