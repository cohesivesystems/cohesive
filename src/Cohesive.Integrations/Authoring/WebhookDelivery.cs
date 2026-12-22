using System.Net;
using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>JSON POST binding for a typed subscription. The receiver deduplicates by emission identity.</summary>
/// <typeparam name="TEntity">Source entity.</typeparam>
/// <typeparam name="TFact">Payload consumed by the projection.</typeparam>
public sealed class WebhookDelivery<TEntity, TFact> where TEntity : notnull where TFact : notnull
{
    readonly Func<string, TFact, byte[]> encode;

    readonly WebhookSigningKey? signingKey;

    internal WebhookDelivery(EntityEventSubscription<TEntity, TFact> subscription, Uri destination,
        Func<string, TFact, byte[]> encode, HttpStatusCode acknowledgement, TimeSpan timeout,
        WebhookSigningKey? signingKey = null)
    {
        WebhookDelivery.ValidateDestination(destination);
        if ((int)acknowledgement is < 200 or > 299)
            throw new ArgumentOutOfRangeException(nameof(acknowledgement));
        if (timeout.TotalMilliseconds is < 1 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        Subscription = subscription;
        Destination = destination;
        Acknowledgement = acknowledgement;
        Timeout = timeout;
        this.encode = encode;
        this.signingKey = signingKey;
    }

    /// <summary>Logical event consumer.</summary>
    public EntityEventSubscription<TEntity, TFact> Subscription { get; }
    /// <summary>Operator-configured destination. Redirects are never followed.</summary>
    public Uri Destination { get; }
    /// <summary>Only this response status acknowledges the event.</summary>
    public HttpStatusCode Acknowledgement { get; }
    /// <summary>Per-attempt HTTP deadline.</summary>
    public TimeSpan Timeout { get; }

    /// <summary>Sign the exact JSON bytes of each attempt, including pending events after rotation.</summary>
    /// <param name="key">Credential for this destination. Never stored with the event or its cursor.</param>
    /// <returns>A new delivery binding with the same subscription and acknowledgement policy.</returns>
    /// <exception cref="ArgumentNullException">The credential is missing.</exception>
    public WebhookDelivery<TEntity, TFact> SignWith(WebhookSigningKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return new(Subscription, Destination, encode, Acknowledgement, Timeout, key);
    }

    /// <summary>Send one attempt using the original emission ID as Idempotency-Key.</summary>
    /// <param name="id">Stable identity of the committed event.</param>
    /// <param name="fact">Committed event payload.</param>
    /// <param name="cancellationToken">Host cancellation. Propagates without acknowledging the event.</param>
    /// <returns>False on transport failure, timeout or unexpected status. Projection errors propagate.</returns>
    /// <exception cref="ArgumentException">The identity or fact is missing or invalid.</exception>
    public async Task<bool> DeliverAsync(EmissionId id, TFact fact, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(fact);
        IdempotentJsonRequestKey.Validate(id.Value);
        return await SendAsync(id, Encode(id, fact), cancellationToken).ConfigureAwait(false);
    }

    internal byte[] Encode(EmissionId id, TFact fact) => encode(id.Value, fact);

    internal async Task<bool> SendAsync(EmissionId id, byte[] body, CancellationToken cancellationToken)
    {
        IdempotentJsonRequestKey.Validate(id.Value);
        using var request = new HttpRequestMessage(HttpMethod.Post, Destination);
        request.Headers.Add("Idempotency-Key", id.Value);
        signingKey?.Sign(request, body);
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new("application/json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Timeout);
        try
        {
            using var response = await WebhookDelivery.Client.SendAsync(request,
                HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            return response.StatusCode == Acknowledgement;
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
    }
}

/// <summary>Bind a customer-facing JSON representation to an event subscription.</summary>
public static class WebhookDelivery
{
    internal static void ValidateDestination(Uri destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.IsAbsoluteUri || destination.Scheme is not ("http" or "https") ||
            destination.UserInfo.Length != 0 || destination.Fragment.Length != 0)
            throw new ArgumentException("A webhook requires an absolute HTTP(S) URL without credentials or fragment.", nameof(destination));
    }

    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Declare the destination and immutable wire projection for at-least-once delivery.</summary>
    /// <typeparam name="TEntity">Source entity.</typeparam>
    /// <typeparam name="TFact">Event payload.</typeparam>
    /// <typeparam name="TBody">Public JSON body serialized with web defaults.</typeparam>
    /// <param name="subscription">Logical event subscription.</param>
    /// <param name="destination">Trusted absolute URL supplied by the host.</param>
    /// <param name="body">Deterministic projection of emission ID and event-time facts. Keep stable across retries.</param>
    /// <param name="acknowledgement">Exact successful status, default 204.</param>
    /// <param name="timeout">HTTP deadline, default two seconds.</param>
    /// <returns>A reusable webhook binding independent of the event store.</returns>
    /// <exception cref="ArgumentException">A required value is missing, or the URL, status or deadline is invalid.</exception>
    public static WebhookDelivery<TEntity, TFact> ToWebhook<TEntity, TFact, TBody>(
        this EntityEventSubscription<TEntity, TFact> subscription, Uri destination,
        Func<string, TFact, TBody> body, HttpStatusCode acknowledgement = HttpStatusCode.NoContent,
        TimeSpan? timeout = null) where TEntity : notnull where TFact : notnull where TBody : notnull
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(body);
        return new(subscription, destination,
            (id, fact) => JsonSerializer.SerializeToUtf8Bytes(body(id, fact), JsonSerializerOptions.Web),
            acknowledgement, timeout ?? TimeSpan.FromSeconds(2));
    }
}
