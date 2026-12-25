using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Cohesive.Adapters.Elastic.Testing;

/// <summary>Accepted collector record and monotonic timestamps from the local fixture.</summary>
public sealed record PublicationDelivery<T>(T Record, long ReplacedAt, long DeliveredAt)
{
    /// <summary>Elapsed time from the successful write to collector acceptance.</summary>
    public TimeSpan Delay => Stopwatch.GetElapsedTime(ReplacedAt, DeliveredAt);
}

/// <summary>Loopback test double for one already active generation. PUT generation/_doc/id,
/// GET alias/_doc/id and POST /telemetry only. Does not model promotion or search.</summary>
public sealed class ElasticPublicationFixture : IAsyncDisposable
{
    readonly HttpListener server = new();
    readonly Task serving;
    readonly string alias;
    readonly string generation;
    readonly ConcurrentDictionary<string,int> failures = new(StringComparer.Ordinal);
    int exportFailures;

    /// <summary>Base address for the Elasticsearch client.</summary>
    public string Url { get; }
    /// <summary>Collector address for the exporter.</summary>
    public string CollectorUrl => Url + "/telemetry";
    /// <summary>Last successful document by decoded id.</summary>
    public ConcurrentDictionary<string,string> Documents { get; } = new(StringComparer.Ordinal);
    /// <summary>Replacement outcomes in order, with Stopwatch timestamps.</summary>
    public ConcurrentQueue<(string Location, int Status, long At)> Writes { get; } = new();
    /// <summary>Collector attempts in order, with Stopwatch timestamps.</summary>
    public ConcurrentQueue<(string Body, int Status, long At)> Exports { get; } = new();
    /// <summary>Requests outside the configured contract.</summary>
    public ConcurrentQueue<string> Unexpected { get; } = new();

    /// <summary>Count acknowledged replacements for an input across the fixture lifetime.</summary>
    public int ReplacementCount(string id) => Writes.Count(w => w.Location == id && w.Status is >= 200 and < 300);

    /// <summary>Assert an exact count of successful writes for one input after waiting for publication.</summary>
    public void AssertReplacement(string id, int expected = 1) =>
        AssertCount($"acknowledged replacements for {id}", expected, ReplacementCount(id));

    /// <summary>Assert the total failed attempts for this input, requiring a final successful write.</summary>
    public void AssertRetries(string id, int expected)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expected);
        var attempts = Writes.Where(w => w.Location == id).ToArray();
        if (attempts.Length == 0 || attempts[^1].Status is < 200 or >= 300)
            throw new InvalidOperationException($"No final acknowledged replacement for {id}.");
        AssertCount($"failed writes before acknowledgement for {id}", expected,
            attempts.Count(w => w.Status is < 200 or >= 300));
    }

    /// <summary>Require exactly expected failed collector attempts, each followed by a 204
    /// for the identical body. Repeated failures may share a final acknowledgement.
    /// Other records may arrive during backoff. Use AssertDelivered to check multiplicity.</summary>
    public void AssertExportRetries(int expected)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expected);
        var attempts = Exports.ToArray();
        AssertCount("failed collector attempts", expected, attempts.Count(a => a.Status == 503));
        var accepted = new HashSet<string>(StringComparer.Ordinal);
        for (var i = attempts.Length - 1; i >= 0; i--)
        {
            var (body, status, _) = attempts[i];
            if (status == 204) accepted.Add(body);
            else if (status != 503 || !accepted.Contains(body))
                throw new InvalidOperationException($"Collector attempt {i + 1} has no later identical acknowledgement.");
        }
    }

    /// <summary>After waiting, require one successful replacement of id and one matching accepted
    /// JSON record since the supplied Stopwatch timestamp. Use a unique correlation predicate.
    /// The deadline measures collector delay from replacement. Failed attempts are ignored.</summary>
    public PublicationDelivery<T> AssertDelivery<T>(string id, Func<T, bool> matches,
        TimeSpan within, long since = 0) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(matches);
        ArgumentOutOfRangeException.ThrowIfLessThan(within, TimeSpan.Zero);
        var accepted = Exports.Where(e => e.At >= since && e.Status == 204)
            .Select(e => (Record: JsonSerializer.Deserialize<T>(e.Body, JsonSerializerOptions.Web)
                ?? throw new JsonException("Expected a non-null delivery."), e.At))
            .Where(e => matches(e.Record)).ToArray();
        AssertCount("matching accepted deliveries", 1, accepted.Length);
        var writes = Writes.Where(w => w.At >= since && w.Location == id && w.Status is >= 200 and < 300).ToArray();
        AssertCount($"successful replacements for {id}", 1, writes.Length);
        var result = new PublicationDelivery<T>(accepted[0].Record, writes[0].At, accepted[0].At);
        if (result.DeliveredAt < result.ReplacedAt || result.Delay > within)
            throw new InvalidOperationException($"Delivery for {id} must follow replacement within {within}.");
        return result;
    }

    /// <summary>Assert the exact total accepted collector deliveries. Failed export attempts do not count.</summary>
    public void AssertDelivered(int expected) =>
        AssertCount("accepted deliveries", expected, Exports.Count(e => e.Status == 204));

    /// <summary>Poll the application's readiness condition, tolerating connection errors during startup.
    /// The probe receives the deadline token. Other failures propagate. Default timeout is 30 seconds.</summary>
    public Task WaitUntilReadyAsync(Func<CancellationToken, Task<bool>> ready,
        TimeSpan? timeout = null, CancellationToken ct = default) =>
        WaitAsync(ready, timeout ?? TimeSpan.FromSeconds(30), "application readiness", ct);

    /// <summary>Wait for at least the cumulative number of accepted deliveries. Use AssertDelivered for exact counts.</summary>
    public Task WaitForDeliveryAsync(int expected, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expected);
        return WaitAsync(_ => Task.FromResult(Exports.Count(e => e.Status == 204) >= expected),
            timeout ?? TimeSpan.FromSeconds(5), $"{expected} accepted deliveries", ct);
    }

    static async Task WaitAsync(Func<CancellationToken, Task<bool>> probe, TimeSpan timeout, string description,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(probe);
        if (timeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (await probe(token).WaitAsync(token)) return;
                }
                catch (HttpRequestException) { /* The host may not have bound its listener yet. */ }
                await Task.Delay(50, token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out waiting for {description} after {timeout}.");
        }
    }

    static void AssertCount(string description, int expected, int actual)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expected);
        if (expected != actual)
            throw new InvalidOperationException($"Expected {expected} {description}, observed {actual}.");
    }

    /// <summary>Start a loopback listener with a fixed read alias and physical write index.</summary>
    public ElasticPublicationFixture(string alias, string generation)
    {
        this.alias = alias;
        this.generation = generation;
        for (var attempt = 0; ; attempt++)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            probe.Stop();
            server.Prefixes.Add(Url + "/");
            try
            {
                server.Start();
                break;
            }
            catch (HttpListenerException) when (attempt < 4)
            {
                server.Close();
                server = new();
            }
        }
        serving = Serve();
    }

    /// <summary>Respond with HTTP 503 for the next count replacements of this id.</summary>
    public void FailWrites(string id, int count = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        failures[id] = count;
    }

    /// <summary>Respond with HTTP 503 for the next count exports, then resume HTTP 204.</summary>
    public void FailExports(int count = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        Interlocked.Exchange(ref exportFailures, count);
    }

    async Task Serve()
    {
        while (server.IsListening)
        {
            try
            {
                var context = await server.GetContextAsync();
                using var response = context.Response;
                response.Headers["X-Elastic-Product"] = "Elasticsearch";
                var (status, body) = await Handle(context.Request);
                response.StatusCode = status;
                if (body is null) continue;
                response.ContentType = "application/json";
                var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes);
            }
            catch (Exception error) when (!server.IsListening && error is HttpListenerException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    async Task<(int,object?)> Handle(HttpListenerRequest request)
    {
        var path = request.Url!.AbsolutePath;
        if (request.HttpMethod == "POST" && path == "/telemetry")
        {
            var payload = await Body(request);
            var status = Interlocked.Decrement(ref exportFailures) >= 0 ? 503 : 204;
            Exports.Enqueue((payload, status, Stopwatch.GetTimestamp()));
            return (status, null);
        }
        if (path.Split('/') is ["", var index, "_doc", var key])
        {
            var id = Uri.UnescapeDataString(key);
            if (request.HttpMethod == "GET" && index == alias)
            {
                if (Documents.TryGetValue(id, out var document))
                    return (200, new { _index = index, _id = id, found = true, _source = JsonSerializer.Deserialize<JsonElement>(document) });
                return (404, new { _index = index, _id = id, found = false });
            }
            if (request.HttpMethod == "PUT" && index == generation)
            {
                var body = await Body(request);
                if (failures.TryGetValue(id, out var left) && left > 0 && failures.TryUpdate(id, left - 1, left))
                {
                    await Task.Delay(100);
                    Writes.Enqueue((id, 503, Stopwatch.GetTimestamp()));
                    return (503, new { error = "temporarily unavailable", status = 503 });
                }
                Documents[id] = body;
                Writes.Enqueue((id, 201, Stopwatch.GetTimestamp()));
                return (201, new { _index = index, _id = id, result = "created" });
            }
        }
        Unexpected.Enqueue($"{request.HttpMethod} {path}");
        return (404, null);
    }

    static async Task<string> Body(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.Headers["Content-Encoding"] == "gzip"
            ? new GZipStream(request.InputStream, CompressionMode.Decompress) : request.InputStream);
        return await reader.ReadToEndAsync();
    }

    /// <summary>Stop the server and propagate any request handler failure.</summary>
    public async ValueTask DisposeAsync()
    {
        server.Close();
        await serving;
    }
}
