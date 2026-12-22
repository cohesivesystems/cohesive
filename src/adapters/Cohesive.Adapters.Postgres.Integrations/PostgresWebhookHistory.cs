using System.Collections.Concurrent;
using Cohesive.Adapters.Sql;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Observed result of one send. Unknown includes crashes between dispatch and recording the reply.</summary>
public enum WebhookAttemptOutcome
{
    /// <summary>No durable outcome has been observed.</summary>
    Unknown,
    /// <summary>The transport failed or the destination did not acknowledge.</summary>
    Failed,
    /// <summary>The destination returned the configured status.</summary>
    Acknowledged
}

/// <summary>Operational evidence without payload, address or signing material.</summary>
public sealed record WebhookAttempt(Guid Id, bool Manual, WebhookAttemptOutcome Outcome);

/// <summary>Opt-in retained webhook bytes and attempts for one deployment. The host owns access and retention.</summary>
/// <param name="database">Borrowed data source for the journal.</param>
/// <param name="schema">Existing schema dedicated to this deployment.</param>
public sealed class PostgresWebhookHistory(NpgsqlDataSource database, string schema = "public")
{
    readonly string messages = Table(schema, "cohesive_webhook_messages");
    readonly string attempts = Table(schema, "cohesive_webhook_attempts");
    readonly ConcurrentDictionary<(string, string), Route> routes = new();
    sealed record Route(string Binding, Func<EmissionId, byte[], CancellationToken, Task<bool>> Send);
    static string Table(string schema, string name) =>
        new SqlQualifiedTable(schema, name).ToSql(PostgresSqlDialect.Instance);

    /// <summary>Create the journal before starting subscribed readers. No past attempts are inferred.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var create = database.CreateCommand($"""
            CREATE TABLE IF NOT EXISTS {messages} (
                recipient text COLLATE "C" NOT NULL, event_id text COLLATE "C" NOT NULL,
                consumer text NOT NULL, binding text NOT NULL, body bytea NOT NULL,
                PRIMARY KEY(recipient,event_id));
            CREATE TABLE IF NOT EXISTS {attempts} (
                position bigint GENERATED ALWAYS AS IDENTITY, id uuid PRIMARY KEY,
                recipient text COLLATE "C" NOT NULL, event_id text COLLATE "C" NOT NULL,
                manual boolean NOT NULL, acknowledged boolean,
                FOREIGN KEY(recipient,event_id) REFERENCES {messages}(recipient,event_id),
                UNIQUE(recipient,event_id,position))
            """);
        await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal Func<EmissionId, TFact, CancellationToken, Task<bool>> Bind<TEntity, TFact>(
        string recipient, string binding, WebhookDelivery<TEntity, TFact> webhook)
        where TEntity : notnull where TFact : notnull
    {
        var consumer = webhook.Subscription.Name;
        var route = new Route(binding, webhook.SendAsync);
        if (!routes.TryAdd((recipient, consumer), route))
            throw new InvalidOperationException("Duplicate webhook history binding.");
        return async (id, fact, ct) =>
        {
            var body = webhook.Encode(id, fact);
            await using var retain = database.CreateCommand($"""
                INSERT INTO {messages} AS m (recipient,event_id,consumer,binding,body)
                VALUES ($1,$2,$3,$4,$5)
                ON CONFLICT (recipient,event_id) DO UPDATE SET consumer=m.consumer
                WHERE m.consumer=$3 AND m.binding=$4 AND m.body=$5
                """);
            retain.Parameters.AddWithValue(recipient);
            retain.Parameters.AddWithValue(id.Value);
            retain.Parameters.AddWithValue(consumer);
            retain.Parameters.AddWithValue(binding);
            retain.Parameters.AddWithValue(body);
            if (await retain.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("A webhook identity cannot change binding or bytes.");
            return await AttemptAsync(recipient, id, route, body, false, ct).ConfigureAwait(false);
        };
    }

    /// <summary>Read in dispatch order. Empty for unknown pairs and routes no longer bound.</summary>
    public async Task<IReadOnlyList<WebhookAttempt>> ReadAsync(string recipient, EmissionId id,
        CancellationToken cancellationToken = default)
    {
        await using var query = database.CreateCommand($"""
            SELECT consumer,binding,id,manual,acknowledged FROM {messages}
            JOIN {attempts} USING(recipient,event_id) WHERE recipient=$1 AND event_id=$2 ORDER BY position
            """);
        query.Parameters.AddWithValue(recipient);
        query.Parameters.AddWithValue(id.Value);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        List<WebhookAttempt> result = [];
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (Resolve(recipient, reader) is null) return [];
            result.Add(new(reader.GetGuid(2), reader.GetBoolean(3), reader.IsDBNull(4)
                ? WebhookAttemptOutcome.Unknown : reader.GetBoolean(4)
                    ? WebhookAttemptOutcome.Acknowledged : WebhookAttemptOutcome.Failed));
        }
        return result;
    }

    Route? Resolve(string recipient, NpgsqlDataReader reader) =>
        routes.TryGetValue((recipient, reader.GetString(0)), out var route) && route.Binding == reader.GetString(1)
            ? route : null;

    /// <summary>Send once with the current key and retained bytes. Never read or move a delivery cursor.</summary>
    /// <returns>Null if the original route is absent or never acknowledged, otherwise the new acknowledgement.</returns>
    public async Task<bool?> RedeliverAsync(string recipient, EmissionId id, CancellationToken cancellationToken = default)
    {
        Route route;
        byte[] body;
        await using (var query = database.CreateCommand($"""
            SELECT consumer,binding,body FROM {messages} m WHERE recipient=$1 AND event_id=$2
              AND EXISTS (SELECT FROM {attempts} WHERE recipient=$1 AND event_id=$2 AND NOT manual AND acknowledged)
            """))
        {
            query.Parameters.AddWithValue(recipient);
            query.Parameters.AddWithValue(id.Value);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
                Resolve(recipient, reader) is not { } current) return null;
            route = current;
            body = reader.GetFieldValue<byte[]>(2);
        }
        return await AttemptAsync(recipient, id, route, body, true, cancellationToken).ConfigureAwait(false);
    }

    async Task<bool> AttemptAsync(string recipient, EmissionId id, Route route, byte[] body, bool manual, CancellationToken ct)
    {
        var attempt = Guid.NewGuid();
        await using var begin = database.CreateCommand($"""
            INSERT INTO {attempts} (id,recipient,event_id,manual) VALUES ($1,$2,$3,$4)
            """);
        begin.Parameters.AddWithValue(attempt);
        begin.Parameters.AddWithValue(recipient);
        begin.Parameters.AddWithValue(id.Value);
        begin.Parameters.AddWithValue(manual);
        await begin.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        // Never hold a database connection during HTTP. An interrupted attempt stays unknown.
        var acknowledged = await route.Send(id, body, ct).ConfigureAwait(false);
        await using var finish = database.CreateCommand($"UPDATE {attempts} SET acknowledged=$1 WHERE id=$2");
        finish.Parameters.AddWithValue(acknowledged);
        finish.Parameters.AddWithValue(attempt);
        await finish.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return acknowledged;
    }
}
