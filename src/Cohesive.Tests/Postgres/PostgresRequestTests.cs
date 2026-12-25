using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresRequestTests
{
    public sealed record Input(string Document);
    public sealed record Receipt(string Url);
    public sealed record Refusal(string Code);
    public sealed record Result(string Value);

    sealed class Exports : IntegrationModel<Input>
    {
        public RequestHandle<Input, Receipt> Send { get; }

        public Exports(string revision) : base("exports", revision)
        {
            Send = Request<Input>("send").Result<Receipt>("rendered")
                .Failure<Refusal>("unsupported")
                .Recovery(Recovery("keyed").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                    .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
        }
    }

    static PostgresRequest<Input, Result> Worker(HttpClient client, NpgsqlDataSource db, string scope,
        string revision = "1", TimeSpan? lease = null) =>
        new Exports(revision).Send.BindIdempotentJson<Refusal>(client, "exports", "lookup",
            "unsupported", HttpStatusCode.UnprocessableEntity)
        .PersistInPostgres(db, scope, decision => decision switch
        {
            ProviderDecision<Receipt, Refusal>.Accepted { Receipt.Url: { Length: > 0 } url } => new Result(url),
            ProviderDecision<Receipt, Refusal>.Rejected { Reason.Code: "format" } => new Result("unsupported"),
            _ => throw new JsonException("Unknown decision.")
        }, NullLogger.Instance, lease);

    sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => reply(request);
    }

    static HttpClient Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) =>
        new(new Handler(reply)) { BaseAddress = new("https://example.test/") };

    static string? Connection => Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING");

    sealed class NativeFactAttribute : FactAttribute
    {
        public NativeFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Connection))
                Skip = "Requires a PostgreSQL test database.";
        }
    }

    static async Task ExpireAsync(NpgsqlDataSource db, string scope)
    {
        await using var cmd = db.CreateCommand("""
            UPDATE public.cohesive_request_intents SET due=clock_timestamp() WHERE scope=$1 AND claim IS NOT NULL
            """);
        cmd.Parameters.AddWithValue(scope);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    [Fact]
    public void DoesNotAcceptZeroLengthLease()
    {
        using var client = Client(_ => throw new InvalidOperationException());
        using var db = NpgsqlDataSource.Create("Host=localhost");
        Assert.Throws<ArgumentOutOfRangeException>(() => Worker(client, db, "test", lease: TimeSpan.Zero));
    }

    [Fact]
    public async Task AmbientTransactionsCannotRollBackAnAcknowledgedIntent()
    {
        using var client = Client(_ => throw new InvalidOperationException());
        using var db = NpgsqlDataSource.Create("Host=localhost");
        using var worker = Worker(client, db, "test");
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.AdmitAsync("one", new("art")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunOnceAsync());
    }

    [NativeFact]
    public async Task PermanentIntentFailureParksOnlyItsClaimAndSurfacesToManualCallers()
    {
        await using var db = NpgsqlDataSource.Create(Connection!);
        await PostgresRequest.MigrateAsync(db);
        var scope = Guid.NewGuid().ToString();
        using var client = Client(_ => throw new NullReferenceException("Unexpected callback failure"));
        using var worker = Worker(client, db, scope);
        await worker.AdmitAsync("bad", new("bad"));
        await Assert.ThrowsAsync<NullReferenceException>(() => worker.RunOnceAsync());
        await using var read = db.CreateCommand("""
            SELECT due = 'infinity' FROM public.cohesive_request_intents WHERE scope=$1
            """);
        read.Parameters.AddWithValue(scope);
        Assert.True((bool) (await read.ExecuteScalarAsync())!);
        Assert.False(await worker.RunOnceAsync());
    }

    [NativeFact]
    public async Task ConcurrentAdmissionsAndRestartsRespectIdentityAndScope()
    {
        await using var db = NpgsqlDataSource.Create(Connection!);
        await PostgresRequest.MigrateAsync(db);
        var scope = Guid.NewGuid().ToString();
        using var client = Client(_ => throw new InvalidOperationException());
        using var first = Worker(client, db, scope);
        using var second = Worker(client, db, scope);
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => (i % 2 == 0 ? first : second).AdmitAsync("id", new("same"))));
        Assert.Single(results, r => r == RequestAdmission.Admitted);
        Assert.Equal(15, results.Count(r => r == RequestAdmission.Replay));
        await PostgresRequest.MigrateAsync(db);
        Assert.Equal(RequestAdmission.Conflict, await second.AdmitAsync("id", new("other")));
        Assert.Null((await first.ReadAsync("id"))!.Result);
        using var other = Worker(client, db, scope + "/other");
        Assert.Null(await other.ReadAsync("id"));
        Assert.Equal(RequestAdmission.Admitted, await other.AdmitAsync("id", new("other")));
        using var incompatible = Worker(client, db, scope, "2");
        await Assert.ThrowsAsync<InvalidOperationException>(() => incompatible.RunOnceAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => incompatible.ReadAsync("id"));
    }

    [NativeFact]
    public async Task LostRefusalIsRecoveredByLookupAndRetainedAcrossRestart()
    {
        await using var db = NpgsqlDataSource.Create(Connection!);
        await PostgresRequest.MigrateAsync(db);
        var scope = Guid.NewGuid().ToString();
        string? key = null;
        using var client = Client(async message =>
        {
            if (message.Method == HttpMethod.Post)
            {
                Assert.Null(key);
                key = message.Headers.GetValues("Idempotency-Key").Single();
                Assert.Equal(new Input("art"), await message.Content!.ReadFromJsonAsync<Input>());
                throw new HttpRequestException("Response dropped after commit.");
            }
            if (key is null)
                return new(HttpStatusCode.NotFound);
            Assert.Equal("/lookup/" + key, message.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new Refusal("format")) };
        });
        using var first = Worker(client, db, scope);
        await first.AdmitAsync("one", new("art"));
        await Assert.ThrowsAsync<HttpRequestException>(() => first.RunOnceAsync());
        Assert.Null((await first.ReadAsync("one"))!.Result);
        await ExpireAsync(db, scope);
        using var restart = Worker(client, db, scope);
        await restart.StartAsync(default);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while ((await restart.ReadAsync("one", deadline.Token))!.Result is null)
            await Task.Delay(10, deadline.Token);
        await restart.StopAsync(deadline.Token);
        Assert.Equal(new Result("unsupported"), (await first.ReadAsync("one"))!.Result);
        Assert.Equal(RequestAdmission.Replay, await first.AdmitAsync("one", new("art")));
        Assert.Equal(RequestAdmission.Conflict, await first.AdmitAsync("one", new("other")));
        Assert.False(await first.RunOnceAsync());
    }

    [NativeFact]
    public async Task ExpiredOwnerCannotCompleteAnIntentClaimedByAnotherWorker()
    {
        await using var db = NpgsqlDataSource.Create(Connection!);
        await PostgresRequest.MigrateAsync(db);
        var scope = Guid.NewGuid().ToString();
        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slow = Client(async message =>
        {
            entered.SetResult(message.RequestUri!.AbsolutePath);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Receipt("stale")) };
        });
        string? expectedPath = null;
        var valid = false;
        using var fast = Client(message =>
        {
            Assert.Equal(expectedPath, message.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new Receipt(valid ? "current" : "")) });
        });
        using var first = Worker(slow, db, scope, lease: TimeSpan.FromMinutes(1));
        using var second = Worker(fast, db, scope);
        await first.AdmitAsync("one", new("art"));
        var late = first.RunOnceAsync();
        expectedPath = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await second.RunOnceAsync());
        await ExpireAsync(db, scope);
        await Assert.ThrowsAsync<JsonException>(() => second.RunOnceAsync());
        release.SetResult();
        await late;
        Assert.Null((await second.ReadAsync("one"))!.Result);
        await ExpireAsync(db, scope);
        valid = true;
        Assert.True(await second.RunOnceAsync());
        Assert.Equal(new Result("current"), (await first.ReadAsync("one"))!.Result);
    }
}
