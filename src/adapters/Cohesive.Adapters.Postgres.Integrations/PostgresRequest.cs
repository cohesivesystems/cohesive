using System.Text.Json;
using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Result of binding a local identity to an immutable provider input.</summary>
public enum RequestAdmission
{
    /// <summary>Stored for delivery.</summary>
    Admitted,
    /// <summary>Already stored with identical input, including after completion.</summary>
    Replay,
    /// <summary>Already bound to different input.</summary>
    Conflict
}

/// <summary>A stored intent. A null result means delivery is pending.</summary>
public sealed record RequestIntent<TResult>(TResult? Result) where TResult : class;

/// <summary>PostgreSQL admission and recovery for a provider with keyed, idempotent delivery.</summary>
public static class PostgresRequest
{
    /// <summary>Create the shared storage explicitly before starting the application.</summary>
    public static async Task MigrateAsync(NpgsqlDataSource database, CancellationToken ct = default)
    {
        await using var command = database.CreateCommand("""
            CREATE TABLE IF NOT EXISTS public.cohesive_request_scopes (
                scope text COLLATE "C" PRIMARY KEY,
                contract text NOT NULL
            );
            CREATE TABLE IF NOT EXISTS public.cohesive_request_intents (
                scope text COLLATE "C" REFERENCES public.cohesive_request_scopes,
                intent_id text COLLATE "C" NOT NULL,
                provider_key uuid UNIQUE NOT NULL DEFAULT gen_random_uuid(),
                payload bytea NOT NULL,
                due timestamptz NOT NULL DEFAULT clock_timestamp(),
                claim uuid,
                result bytea,
                PRIMARY KEY (scope, intent_id)
            );
            CREATE INDEX IF NOT EXISTS cohesive_request_due
                ON public.cohesive_request_intents (scope, due, intent_id) WHERE result IS NULL;
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Bind a long-lived client and pure terminal projection to one versioned namespace.</summary>
    /// <remarks>Input and result must round-trip with System.Text.Json. Replay compares serialized input bytes.
    /// Keep provider, serializer and projection semantics stable within a scope. The provider must deduplicate
    /// even concurrent attempts with the same key for the entire recovery horizon.</remarks>
    public static PostgresRequest<TInput,TResult> PersistInPostgres<TInput,TDecision,TResult>(
        this IdempotentJsonRequest<TInput,TDecision> request, NpgsqlDataSource database, string scope,
        Func<TDecision,TResult> project, ILogger logger, TimeSpan? lease = null, TimeSpan? idleDelay = null)
        where TInput : class where TResult : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(logger);
        var definition = request.Definition.Definition;
        var contract = JsonSerializer.Serialize(new[] { definition.DefinitionId.Value, definition.RevisionId.Value,
            definition.Fingerprint.Value, typeof(TInput).FullName, typeof(TResult).FullName });
        return new(database, scope, contract, async (key, input, ct) =>
            project(await request.ExecuteAsync(key, input, ct)) ?? throw new JsonException("Missing terminal result."),
            logger, lease ?? TimeSpan.FromSeconds(2), idleDelay ?? TimeSpan.FromMilliseconds(100));
    }
}

/// <summary>Register the same instance for admission, reads and hosted delivery, or drive RunOnceAsync directly.</summary>
public sealed class PostgresRequest<TInput,TResult> : BackgroundService where TInput : class where TResult : class
{
    readonly NpgsqlDataSource database;
    readonly string scope;
    readonly string contract;
    readonly Func<string,TInput,CancellationToken,Task<TResult>> execute;
    readonly ILogger logger;
    readonly TimeSpan lease;
    readonly TimeSpan idleDelay;
    volatile bool registered;

    internal PostgresRequest(NpgsqlDataSource database, string scope, string contract,
        Func<string,TInput,CancellationToken,Task<TResult>> execute, ILogger logger, TimeSpan lease, TimeSpan idleDelay)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(lease, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfLessThan(idleDelay, TimeSpan.FromMilliseconds(1));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(idleDelay, TimeSpan.FromMilliseconds(int.MaxValue));
        this.database = database;
        this.scope = scope;
        this.contract = contract;
        this.execute = execute;
        this.logger = logger;
        this.lease = lease;
        this.idleDelay = idleDelay;
    }

    // Scope rows are immutable. Only the first use of each instance needs to check the deployment.
    async Task EnsureScopeAsync(CancellationToken ct)
    {
        // An ambient transaction could roll back an acknowledged insert or span the provider call.
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("Durable request operations require independent commits.");
        if (registered)
            return;

        await using var register = database.CreateCommand("""
            INSERT INTO public.cohesive_request_scopes (scope, contract) VALUES ($1, $2)
            ON CONFLICT DO NOTHING
            """);
        register.Parameters.AddWithValue(scope);
        register.Parameters.AddWithValue(contract);
        if (await register.ExecuteNonQueryAsync(ct) == 0)
        {
            await using var check = database.CreateCommand("SELECT contract FROM public.cohesive_request_scopes WHERE scope=$1");
            check.Parameters.AddWithValue(scope);
            if (!Equals(await check.ExecuteScalarAsync(ct), contract))
                throw new InvalidOperationException($"Request scope '{scope}' is bound to another contract.");
        }
        registered = true;
    }

    /// <summary>Commit the input and a stable provider key before reporting admission.</summary>
    public async Task<RequestAdmission> AdmitAsync(string id, TInput input, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(input);
        var payload = JsonSerializer.SerializeToUtf8Bytes(input);
        await EnsureScopeAsync(ct);
        await using var insert = database.CreateCommand("""
            INSERT INTO public.cohesive_request_intents (scope, intent_id, payload) VALUES ($1, $2, $3)
            ON CONFLICT (scope, intent_id) DO NOTHING
            """);
        insert.Parameters.AddWithValue(scope);
        insert.Parameters.AddWithValue(id);
        insert.Parameters.AddWithValue(payload);
        if (await insert.ExecuteNonQueryAsync(ct) == 1)
            return RequestAdmission.Admitted;

        // A second statement sees the winning insert even if the first had to wait for it.
        await using var compare = database.CreateCommand("""
            SELECT payload=$3 FROM public.cohesive_request_intents WHERE scope=$1 AND intent_id=$2
            """);
        compare.Parameters.AddWithValue(scope);
        compare.Parameters.AddWithValue(id);
        compare.Parameters.AddWithValue(payload);
        return await compare.ExecuteScalarAsync(ct) is true ? RequestAdmission.Replay : RequestAdmission.Conflict;
    }

    /// <summary>Return null before admission, then the pending or terminal intent.</summary>
    public async Task<RequestIntent<TResult>?> ReadAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        await EnsureScopeAsync(ct);
        await using var read = database.CreateCommand("""
            SELECT result FROM public.cohesive_request_intents WHERE scope=$1 AND intent_id=$2
            """);
        read.Parameters.AddWithValue(scope);
        read.Parameters.AddWithValue(id);
        return await read.ExecuteScalarAsync(ct) switch
        {
            null => null,
            DBNull => new(null),
            byte[] bytes => new(Decode<TResult>(bytes)),
            _ => throw new InvalidDataException("Unexpected request result type.")
        };
    }

    static T Decode<T>(byte[] bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes) ?? throw new JsonException("Unexpected null stored value.");

    /// <summary>Attempt one due intent. Return false if none is due. Errors propagate. Permanent row failures trigger a fenced parking attempt.</summary>
    public Task<bool> RunOnceAsync(CancellationToken ct = default) => DispatchAsync(ct, manual: true);

    async Task<bool> DispatchAsync(CancellationToken ct, bool manual)
    {
        await EnsureScopeAsync(ct);
        await using var claim = database.CreateCommand("""
            WITH next AS (
                SELECT intent_id FROM public.cohesive_request_intents
                WHERE scope=$1 AND result IS NULL AND due <= statement_timestamp()
                ORDER BY due, intent_id LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE public.cohesive_request_intents i SET claim=gen_random_uuid(), due=clock_timestamp()+$2
            FROM next WHERE i.scope=$1 AND i.intent_id=next.intent_id
            RETURNING i.provider_key, i.claim, i.payload
            """);
        claim.Parameters.AddWithValue(scope);
        claim.Parameters.AddWithValue(lease);
        Guid key, owner;
        byte[] payload;
        await using (var row = await claim.ExecuteReaderAsync(ct))
        {
            if (!await row.ReadAsync(ct))
                return false;
            key = row.GetGuid(0);
            owner = row.GetGuid(1);
            payload = row.GetFieldValue<byte[]>(2);
        }

        // Network I/O holds no row locks or connection. A newer owner fences out a late reply.
        try
        {
            var result = await execute(key.ToString("D"), Decode<TInput>(payload), ct);
            await using var complete = database.CreateCommand("""
                UPDATE public.cohesive_request_intents SET result=$3, claim=NULL
                WHERE provider_key=$1 AND claim=$2 AND result IS NULL
                """);
            complete.Parameters.AddWithValue(key);
            complete.Parameters.AddWithValue(owner);
            complete.Parameters.AddWithValue(JsonSerializer.SerializeToUtf8Bytes(result));
            await complete.ExecuteNonQueryAsync(ct);
        }
        catch (Exception error) when (DeliveryLoop.CanIsolate(error, ct) && !DeliveryLoop.Retryable(error))
        {
            await using var park = database.CreateCommand("""
                UPDATE public.cohesive_request_intents SET due='infinity'
                WHERE provider_key=$1 AND claim=$2 AND result IS NULL
                """);
            park.Parameters.AddWithValue(key);
            park.Parameters.AddWithValue(owner);
            var parked = await DeliveryLoop.TryParkAsync(park, logger, scope, error, ct);
            if (parked.HasValue)
                logger.LogError("Intent delivery in {Scope} failed with {Failure}. Parked {Count} rows.",
                    scope, DeliveryLoop.FailureCode(error), parked.Value);
            if (manual) throw;
            return parked.HasValue;
        }
        return true;
    }

    /// <inheritdoc/>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await EnsureScopeAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        DeliveryLoop.RunAsync(ct => DispatchAsync(ct, manual: false), idleDelay, logger, scope, stoppingToken);
}
