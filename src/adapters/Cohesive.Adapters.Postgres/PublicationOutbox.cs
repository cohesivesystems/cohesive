using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>At-least-once JSON delivery for committed publication receipts. Host one instance per queue
/// before the index. An HTTP 204 acknowledges a delivery. Consumers must tolerate replay after a lost
/// response or crash before commit. Permanent 4xx responses park the record at due=infinity.
/// The queue belongs to one stable collector destination.</summary>
public sealed class PublicationOutbox : BackgroundService
{
    readonly NpgsqlDataSource db;
    readonly Uri? destination;
    readonly string table;
    readonly ILogger<PublicationOutbox>? log;
    readonly HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(2) };

    /// <summary>Use a short lowercase queue identifier and trusted collector URL.
    /// Null or empty URL disables staging and dispatch, preserving previously queued records.</summary>
    public PublicationOutbox(NpgsqlDataSource db, string queue, string? endpoint, ILogger<PublicationOutbox>? log = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        PublicationContext.Validate(queue);
        if (queue.Length > 36) throw new ArgumentException("Use at most 36 characters for the queue.", nameof(queue));
        this.db = db;
        this.log = log;
        table = $"public.cohesive_delivery_{queue}";
        if (string.IsNullOrEmpty(endpoint)) return;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out destination) || destination.Scheme is not ("http" or "https"))
            throw new ArgumentException("Use an absolute HTTP or HTTPS collector URL.", nameof(endpoint));
    }

    /// <summary>Install a queue explicitly during migration. Safe to repeat without a collector.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var command = db.CreateCommand($"""
            SELECT pg_advisory_xact_lock(hashtextextended('{table}', 0));
            CREATE TABLE IF NOT EXISTS {table} (
                id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                payload bytea NOT NULL,
                due timestamptz NOT NULL DEFAULT statement_timestamp(),
                failures integer NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS {table[7..]}_due ON {table}(due, id);
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Serialize once with web defaults inside the caller's publication transaction.
    /// Rollback discards the pending delivery. Serialization and storage failures propagate.</summary>
    public async Task StageAsync<T>(NpgsqlTransaction tx, T payload, CancellationToken ct = default)
    {
        if (destination is null) return;
        ArgumentNullException.ThrowIfNull(tx);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonSerializerOptions.Web);
        await using var insert = new NpgsqlCommand($"INSERT INTO {table}(payload) VALUES ($1)", tx.Connection, tx);
        insert.Parameters.AddWithValue(bytes);
        await insert.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (destination is null) return;
        await InitializeAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoff = 100;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var sent = await DispatchAsync(stoppingToken);
                backoff = 100;
                if (sent) continue;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested
                && error is NpgsqlException or TimeoutException)
            {
                // Dispatch runs independently of the business host. Surface persistent errors
                // and back off even when the driver cannot classify the fault as transient.
                log?.LogError(error, "Publication queue {Table} unavailable, retrying in {Delay} ms", table, backoff);
                await Task.Delay(backoff, stoppingToken);
                backoff = Math.Min(30000, backoff * 2);
                continue;
            }
            await Task.Delay(100, stoppingToken);
        }
    }

    // Commit a short lease before the POST. The exact returned deadline fences late
    // acknowledgements if a stalled worker resumes after another worker has reclaimed the row.
    async Task<bool> DispatchAsync(CancellationToken ct)
    {
        long id;
        byte[] payload;
        DateTime lease;
        await using (var claim = db.CreateCommand($"""
            UPDATE {table} SET due=clock_timestamp()+interval '30 seconds'
            WHERE id=(SELECT id FROM {table} WHERE due <= statement_timestamp()
                ORDER BY due,id LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING id,payload,due
            """))
        await using (var row = await claim.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return false;
            id = row.GetInt64(0);
            payload = row.GetFieldValue<byte[]>(1);
            lease = row.GetDateTime(2);
        }

        var status = await SendAsync(payload, ct);
        var permanent = status is >= 400 and < 500 and not (408 or 425 or 429);
        var sql = status == (int)HttpStatusCode.NoContent
            ? $"DELETE FROM {table} WHERE id=$1 AND due=$2"
            : permanent
                ? $"UPDATE {table} SET due='infinity' WHERE id=$1 AND due=$2"
                : $"""
                    UPDATE {table} SET failures=least(9, failures+1),
                        due=clock_timestamp()+interval '100 milliseconds' * power(2, failures)
                    WHERE id=$1 AND due=$2
                    """;
        await using var finish = db.CreateCommand(sql);
        finish.Parameters.AddWithValue(id);
        finish.Parameters.AddWithValue(lease);
        if (await finish.ExecuteNonQueryAsync(ct) == 1 && status is int code && code != (int)HttpStatusCode.NoContent)
        {
            if (permanent)
                log?.LogError("Collector returned {Status}, parked publication {Id} in {Table}", code, id, table);
            else
                log?.LogWarning("Collector returned {Status} for {Table}, retrying", code, table);
        }
        return true;
    }

    async Task<int?> SendAsync(byte[] payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, destination) { Content = new ByteArrayContent(payload) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            return (int)response.StatusCode;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException)
        {
            log?.LogWarning("Collector unavailable for {Table}, retrying", table);
        }
        return null;
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        base.Dispose();
        client.Dispose();
    }
}
