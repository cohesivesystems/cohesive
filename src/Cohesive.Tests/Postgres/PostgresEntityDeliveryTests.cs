using System.Net;
using System.Net.Http.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresEntityDeliveryTests
{
    public sealed record Job(string Id, string Tenant, string RenderKey, string PublishKey,
        bool Publish, string Rendered, string Published);
    public sealed record Input(string Source);
    public sealed record Receipt(string Reference);

    sealed class Exports : IntegrationModel<Input>
    {
        public RequestHandle<Input, Receipt> Render { get; }
        public RequestHandle<Input, Receipt> Publish { get; }

        public Exports() : base("studio", "1")
        {
            Render = Request<Input>("render").Result<Receipt>("rendered")
                .Recovery(Recovery("render-key").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                    .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
            Publish = Request<Input>("publish").Result<Receipt>("published")
                .Recovery(Recovery("publish-key").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                    .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
        }
    }

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            reply(request, ct);
    }

    static HttpResponseMessage Accepted(string reference) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new Receipt(reference))
    };

    sealed class Fixture : IAsyncDisposable
    {
        readonly string table = "exports_" + Guid.NewGuid().ToString("N");
        readonly NpgsqlDataSource db;
        readonly PostgresPersistenceRegistration storage;
        readonly DomainEntity<Job> jobs = new DomainModelBuilder().Entity<Job>("studio/job");
        readonly Transition<Job, Receipt, bool> render;
        readonly Transition<Job, Receipt, bool> publish;
        readonly Exports model = new();
        readonly bool live;

        internal Fixture(bool live = true)
        {
            this.live = live;
            db = NpgsqlDataSource.Create(live
                ? Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!
                : "Host=localhost");
            var mapping = PostgresEntityRepositoryMapping.For(jobs).Table("public", table)
                .Identity(j => j.Id, "job_id").Partition(j => j.Tenant, "tenant")
                .Column(j => j.RenderKey, "source_key").Column(j => j.PublishKey, "output_key")
                .Column(j => j.Publish, "publish").Column(j => j.Rendered, "artifact").Column(j => j.Published, "url").Build();
            storage = PostgresPersistenceBindings.Define(new("exports"), p => p.Entity(jobs, mapping)).Bind(db, authority: "studio");
            render = jobs.Transition<Receipt, bool>(new("studio/render"), new("1"), t => t
                .Set(new("store-render"), j => j.Rendered, (_, r) => r.Reference).Return(true));
            publish = jobs.Transition<Receipt, bool>(new("studio/publish"), new("1"), t => t
                .Set(new("store-url"), j => j.Published, (_, r) => r.Reference).Return(true));
        }

        internal async Task Sql(string text)
        {
            await using var command = db.CreateCommand(text.Replace("#table", table));
            await command.ExecuteNonQueryAsync();
        }

        internal async Task WithFirstJobLocked(Func<Task> run)
        {
            await using var connection = await db.OpenConnectionAsync();
            await using var tx = await connection.BeginTransactionAsync();
            await using var select = new NpgsqlCommand(
                $"SELECT job_id FROM {table} WHERE tenant='one' AND job_id='a' FOR UPDATE", connection, tx);
            Assert.Equal("a", await select.ExecuteScalarAsync());
            await run();
        }

        internal Task Seed() => Sql("""
            CREATE TABLE #table(job_id text, tenant text, source_key text, output_key text, publish bool,
                artifact text, url text, observation_version bigint, next_attempt timestamptz NOT NULL DEFAULT now(),
                PRIMARY KEY(tenant,job_id));
            INSERT INTO #table VALUES ('a','one','existing-render','existing-publish',true,'','',7),
                                      ('a','two','other-render','other-publish',true,'','',8);
            """);

        internal Task Due() => Sql("UPDATE #table SET next_attempt=now() WHERE tenant='one'");

        internal async Task<string> Status()
        {
            await using var read = db.CreateCommand($"""
                SELECT string_agg(artifact || '/' || url || '/' || observation_version, ',' ORDER BY tenant)
                FROM {table}
                """);
            return (string)(await read.ExecuteScalarAsync())!;
        }

        internal PostgresDeliveryWorker Worker(HttpClient client, PostgresDeliveryOptions? options = null,
            bool wrongTransition = false, bool selfDependency = false) =>
            storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
            {
                routes.Request(model.Render.BindIdempotentJson(client, "render", "renders"),
                    key: j => j.RenderKey, input: j => new(j.Id), record: wrongTransition ? publish : render,
                    receipt: j => j.Rendered, reference: r => r.Reference);
                routes.Request(model.Publish.BindIdempotentJson(client, "publish", "publications"),
                    key: j => j.PublishKey, input: j => new(j.Rendered), record: publish,
                    receipt: j => j.Published, reference: r => r.Reference,
                    enabled: j => j.Publish, prerequisite: selfDependency ? j => j.Published : j => j.Rendered);
            }, options ?? new() { RetryAfter = TimeSpan.FromMinutes(1), RequestTimeout = TimeSpan.FromSeconds(10) });

        public async ValueTask DisposeAsync()
        {
            if (live) await Sql("DROP TABLE IF EXISTS #table");
            await db.DisposeAsync();
        }
    }

    static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new Handler(send)) { BaseAddress = new("https://example.test/") };

    [Fact]
    public async Task InvalidPoliciesAndAmbientTransactionsFailBeforeDispatch()
    {
        await using var fixture = new Fixture(live: false);
        using var client = Client((_, _) => throw new InvalidOperationException());
        Assert.Throws<ArgumentException>(() => fixture.Worker(client, new() { DueColumn = "source_key" }));
        Assert.Throws<ArgumentException>(() => fixture.Worker(client, new() { DueColumn = "observation_version" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, new() { Parallelism = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, new() { RetryAfter = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => fixture.Worker(client, selfDependency: true));
        using var worker = fixture.Worker(client);
        using var tx = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunOnceAsync());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ReplacementReconcilesLostReplyAndUsesExactReceiptForNextRequest()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var calls = new List<string>();
        string? committed = null;
        using var client = Client(async (request, ct) =>
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return request.RequestUri.AbsolutePath == "/renders/existing-render" && committed != null
                    ? Accepted(committed) : new(HttpStatusCode.NotFound);
            var input = await request.Content!.ReadFromJsonAsync<Input>(ct);
            var key = Assert.Single(request.Headers.GetValues("Idempotency-Key"));
            if (request.RequestUri.AbsolutePath == "/render")
            {
                Assert.Equal(new Input("a"), input);
                Assert.Equal("existing-render", key);
                committed = "rendered";
                throw new HttpRequestException("Commit succeeded but reply was lost.");
            }
            Assert.Equal(new Input("rendered"), input);
            Assert.Equal("existing-publish", key);
            return Accepted("published");
        });
        using (var first = fixture.Worker(client))
        {
            Assert.Equal(1, await first.RunOnceAsync());
            Assert.Equal(0, await first.RunOnceAsync());
        }
        Assert.Equal("//7,//8", await fixture.Status());
        await fixture.Due();
        using var replacement = fixture.Worker(client);
        Assert.Equal(1, await replacement.RunOnceAsync());
        Assert.Equal("rendered//8,//8", await fixture.Status());
        await fixture.Due();
        Assert.Equal(1, await replacement.RunOnceAsync());
        await fixture.Due();
        Assert.Equal(0, await replacement.RunOnceAsync());
        Assert.Equal("rendered/published/9,//8", await fixture.Status());
        Assert.Equal(["/renders/existing-render", "/render", "/renders/existing-render",
            "/publications/existing-publish", "/publish"], calls);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ReplacementOvertakesInFlightWorkerAndFencesItsLateReply()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slow = Client(async (_, ct) =>
        {
            entered.SetResult();
            await released.Task.WaitAsync(ct);
            return Accepted("stale");
        });
        using var fast = Client((_, _) => Task.FromResult(Accepted("winner")));
        using var first = fixture.Worker(slow);
        using var next = fixture.Worker(fast);
        var inflight = first.RunOnceAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, await next.RunOnceAsync());
            await fixture.Due();
            Assert.Equal(1, await next.RunOnceAsync());
        }
        finally { released.TrySetResult(); }
        await inflight;
        Assert.Equal("winner//8,//8", await fixture.Status());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task WrongReceiptTransitionRollsBackAndUnrequestedWorkIsSkipped()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        using var client = Client((_, _) => Task.FromResult(Accepted("rendered")));
        using var worker = fixture.Worker(client, wrongTransition: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunOnceAsync());
        Assert.Equal("//7,//8", await fixture.Status());
        await fixture.Sql("UPDATE #table SET publish=false, artifact='known', next_attempt=now() WHERE tenant='one'");
        Assert.Equal(0, await worker.RunOnceAsync());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LockedRowsAreSkippedAndEachBatchIsBounded()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("""
            INSERT INTO #table VALUES ('b','one','render-b','publish-b',false,'','',1),
                                      ('c','one','render-c','publish-c',false,'','',1);
            """);
        var paths = new List<string>();
        using var client = Client((request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Accepted("rendered"));
        });
        using var worker = fixture.Worker(client, new() { Parallelism = 1, RetryAfter = TimeSpan.FromMinutes(1) });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await fixture.WithFirstJobLocked(async () =>
        {
            Assert.Equal(1, await worker.RunOnceAsync(timeout.Token));
            Assert.Equal(1, await worker.RunOnceAsync(timeout.Token));
            Assert.Equal(0, await worker.RunOnceAsync(timeout.Token));
        });
        Assert.Equal(1, await worker.RunOnceAsync(timeout.Token));
        Assert.Equal(["/renders/render-b", "/renders/render-c", "/renders/existing-render"], paths);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CancellationAndMalformedReceiptLeaveTheOriginalKeyRecoverable()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pending = Client(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        });
        using var first = fixture.Worker(pending);
        using var stop = new CancellationTokenSource();
        var running = first.RunOnceAsync(stop.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Equal("//7,//8", await fixture.Status());

        string reference = "";
        using var client = Client((request, _) =>
        {
            Assert.Equal("/renders/existing-render", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Accepted(reference));
        });
        using var replacement = fixture.Worker(client);
        Assert.Equal(0, await replacement.RunOnceAsync());
        await fixture.Due();
        Assert.Equal(1, await replacement.RunOnceAsync());
        Assert.Equal("//7,//8", await fixture.Status());
        reference = "recovered";
        await fixture.Due();
        Assert.Equal(1, await replacement.RunOnceAsync());
        Assert.Equal("recovered//8,//8", await fixture.Status());
    }
}
