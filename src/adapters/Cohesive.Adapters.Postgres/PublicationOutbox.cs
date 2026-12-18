using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>At-least-once JSON delivery for committed publication receipts. Host one instance per queue
/// before the index. An HTTP 204 acknowledges a delivery. Consumers must tolerate replay after a lost
/// response or crash before commit. The queue belongs to one stable collector destination.</summary>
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
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await DispatchAsync(stoppingToken)) continue;
            }
            catch (NpgsqlException e) when (e.IsTransient && !stoppingToken.IsCancellationRequested)
            {
                log?.LogWarning(e, "Publication queue {Table} temporarily unavailable", table);
            }
            await Task.Delay(100, stoppingToken);
        }
    }

    // Lock only this queued row in a separate transaction for one bounded HTTP attempt.
    // Competing workers can serve other records. A failed commit leaves this row eligible for replay.
    async Task<bool> DispatchAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var claim = new NpgsqlCommand($"""
            SELECT id,payload FROM {table} WHERE due <= statement_timestamp()
            ORDER BY due,id LIMIT 1 FOR UPDATE SKIP LOCKED
            """, connection, tx);
        long id;
        byte[] payload;
        await using (var row = await claim.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct)) return false;
            id = row.GetInt64(0);
            payload = row.GetFieldValue<byte[]>(1);
        }

        var accepted = await SendAsync(payload, ct);
        var sql = accepted ? $"DELETE FROM {table} WHERE id=$1" : $"""
            UPDATE {table} SET failures=least(9, failures+1),
                due=clock_timestamp()+interval '100 milliseconds' * power(2, failures)
            WHERE id=$1
            """;
        await using var finish = new NpgsqlCommand(sql, connection, tx);
        finish.Parameters.AddWithValue(id);
        await finish.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    async Task<bool> SendAsync(byte[] payload, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, destination) { Content = new ByteArrayContent(payload) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NoContent) return true;
            log?.LogWarning("Collector returned {Status} for {Table}, retrying", (int)response.StatusCode, table);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or OperationCanceledException)
        {
            log?.LogWarning("Collector unavailable for {Table}, retrying", table);
        }
        return false;
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        base.Dispose();
        client.Dispose();
    }
}
