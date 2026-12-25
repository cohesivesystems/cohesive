using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Prelude;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.IR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresEntityDeliveryTests
{
    public sealed record Job(string Id, string Tenant, string RenderKey, string PublishKey,
        bool Publish, string Rendered, string Published);
    public sealed record Input([property: JsonPropertyName("render_source")] string Source);
    public sealed record Receipt(string Reference, string Source = "");

    sealed class Exports : IntegrationModel<Input>
    {
        public RequestHandle<Input, Receipt> Render { get; }
        public RequestHandle<Input, Receipt> Publish { get; }

        public Exports(string revision = "1", string result = "published") : base("studio", revision)
        {
            Render = Request<Input>("render").Result<Receipt>("rendered")
                .Recovery(Recovery("render-key").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                    .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
            Publish = Request<Input>("publish").Result<Receipt>(result)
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

        internal Fixture(bool live = true, string? offlineConnection = null)
        {
            this.live = live;
            db = NpgsqlDataSource.Create(live
                ? Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!
                : offlineConnection ?? "Host=localhost");
            var mapping = PostgresEntityRepositoryMapping.For(jobs).Table("public", table)
                .Identity(j => j.Id, "job_id").Partition(j => j.Tenant, "tenant")
                .Column(j => j.RenderKey, "source_key").Column(j => j.PublishKey, "output_key")
                .Column(j => j.Publish, "publish").Column(j => j.Rendered, "artifact").Column(j => j.Published, "url").Build();
            storage = PostgresPersistenceBindings.Define(new("exports"), p => p.Entity(jobs, mapping)).Bind(db, authority: "studio");
            render = jobs.Transition<Receipt, bool>(new("studio/render"), new("1"), t => t
                .Requires((j, receipt) => j.Rendered == "" && receipt.Reference != null && receipt.Reference != "", (_, _) => false)
                .Set(new("store-render"), j => j.Rendered, (_, r) => r.Reference).Return(true));
            publish = jobs.Transition<Receipt, bool>(new("studio/publish"), new("1"), t => t
                .Requires((j, _) => j.Publish && j.Rendered != "" && j.Published == "", (_, _) => false)
                .Set(new("store-url"), j => j.Published, (_, r) => r.Reference).Return(true));
        }

        internal async Task Sql(string text)
        {
            await using var command = db.CreateCommand(text.Replace("#table", table));
            await command.ExecuteNonQueryAsync();
        }

        internal async Task<(long Missing, long Pinned)> Backfill(string sql, string partition = "one")
        {
            await using var command = db.CreateCommand(sql);
            command.Parameters.AddWithValue(partition);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var result = (reader.GetInt64(reader.GetOrdinal("missing_keys")), reader.GetInt64(reader.GetOrdinal("pinned_rows")));
            Assert.False(await reader.ReadAsync());
            return result;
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
            CREATE TABLE #table(job_id text, tenant text, source_key text NOT NULL, output_key text NOT NULL, publish bool NOT NULL,
                artifact text NOT NULL, url text NOT NULL, observation_version bigint NOT NULL,
                next_attempt timestamptz NOT NULL DEFAULT now(), delivery_key text, delivery_attempts integer NOT NULL DEFAULT 0,
                PRIMARY KEY(tenant,job_id));
            INSERT INTO #table VALUES ('a','one','existing-render','existing-publish',true,'','',7),
                                      ('a','two','other-render','other-publish',true,'','',8);
            """);

        internal Task Due() => Sql("UPDATE #table SET next_attempt=now() WHERE tenant='one'");

        internal async Task<(string Key, int Count, bool Parked, bool BackedOff)> Claim()
        {
            await using var read = db.CreateCommand($"""
                SELECT COALESCE(delivery_key, ''), delivery_attempts, next_attempt = 'infinity',
                    next_attempt > clock_timestamp() + interval '90 seconds'
                FROM {table} WHERE tenant='one' AND job_id='a'
                """);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetString(0), reader.GetInt32(1), reader.GetBoolean(2), reader.GetBoolean(3));
        }

        internal async Task<string> Status()
        {
            await using var read = db.CreateCommand($"""
                SELECT string_agg(artifact || '/' || url || '/' || observation_version, ',' ORDER BY tenant)
                FROM {table}
                """);
            return (string)(await read.ExecuteScalarAsync())!;
        }

        internal EntityRequestEffect<Job,Input,Receipt,bool> Publish() =>
            jobs.RequestEffect(model.Publish, key: j => j.PublishKey, input: j => new(j.Rendered),
                record: publish, receipt: j => j.Published, reference: r => r.Reference, outstanding: j => j.Publish);

        internal EntityRequestEffect<Job,Input,Receipt,bool> PublishWithSource()
        {
            var record = jobs.Transition<Receipt,bool>(new("studio/source-checked"), new("1"), t => t
                .Requires((j, r) => j.Publish && j.Rendered != "" && j.Rendered == r.Source &&
                    j.Published == "" && r.Reference != "", (_, _) => false)
                .Set(new("store-url"), j => j.Published, (_, r) => r.Reference).Return(true));
            return jobs.RequestEffect(model.Publish, key: j => j.PublishKey, input: j => new(j.Rendered),
                record: record, receipt: j => j.Published, reference: r => r.Reference, outstanding: j => j.Publish);
        }

        internal EntityRequestEffect<Job,Input,Receipt,bool> ReplayablePublish()
        {
            var record = jobs.Transition<Receipt,bool>(new("studio/replayable"), new("1"), t => t
                .Requires((j, r) => j.Publish && j.Rendered != "" && r.Reference != "" &&
                    (j.Published == "" || j.Published == r.Reference), (_, _) => false)
                .Set(new("store-url"), j => j.Published, (_, r) => r.Reference).Return(true));
            return jobs.RequestEffect(model.Publish, key: j => j.PublishKey, input: j => new(j.Rendered),
                record: record, receipt: j => j.Published, reference: r => r.Reference);
        }

        internal Task CheckMappings() => storage.ValidateMappingsAsync();

        internal PostgresDeliveryWorker RequireExports(HttpClient client, bool publishOnly, Exports required) =>
            storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
            {
                if (publishOnly)
                    routes.Bind(Publish(), model.Publish.BindIdempotentJson(client, "publish", "publications"));
                routes.RequireAll(required);
            });

        internal void Duplicate(HttpClient client) =>
            storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
            {
                var sameColumn = jobs.RequestEffect(model.Render, key: j => j.RenderKey, input: j => new(j.Id),
                    record: publish, receipt: j => j.Published, reference: r => r.Reference, outstanding: j => j.Publish);
                routes.Bind(sameColumn, model.Render.BindIdempotentJson(client, "render", "renders"));
                routes.Bind(Publish(), model.Publish.BindIdempotentJson(client, "publish", "publications"));
            });

        internal PostgresDeliveryWorker ReplayWorker(HttpClient client) =>
            storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
                routes.Bind(ReplayablePublish(), model.Publish.BindIdempotentJson(client, "publish", "publications")));

        internal PostgresDeliveryWorker SourceWorker(HttpClient client) =>
            storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
                routes.Bind(PublishWithSource(), model.Publish.BindIdempotentJson(client, "publish", "publications")));

        internal RequestProviders<Input,Receipt> Providers(HttpClient original, HttpClient other, bool reverse = false)
        {
            var a = ("A", "v1", model.Render.BindIdempotentJson(original, "render", "renders"));
            var b = ("B", "v1", model.Render.BindIdempotentJson(other, "render", "renders"));
            return reverse ? new(b, a) : new(a, b);
        }

        internal PostgresDeliveryWorker Routed(RequestProviders<Input,Receipt> providers) =>
            storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
                routes.Bind(jobs.RequestEffect(model.Render, key: j => j.RenderKey, input: j => new(j.Id),
                    record: render, receipt: j => j.Rendered, reference: r => r.Reference), providers));

        internal PostgresDeliveryWorker Worker(HttpClient client, PostgresDeliveryOptions? options = null,
            bool wrongTransition = false, bool wrongContract = false, bool changedKey = false, ILogger? log = null) =>
            storage.DeliverFrom(jobs, "one", log ?? NullLogger.Instance, routes =>
            {
                routes.RequireAll(model);
                var rendering = jobs.RequestEffect(model.Render,
                    key: changedKey ? j => j.PublishKey : j => j.RenderKey, input: j => new(j.Id), record: wrongTransition
                        ? jobs.Transition<Receipt, bool>(new("studio/wrong"), new("1"), t => t
                            .Set(new("wrong-field"), j => j.Published, (_, r) => r.Reference).Return(true))
                        : render, receipt: j => j.Rendered, reference: r => r.Reference);
                routes.Bind(rendering, model.Render.BindIdempotentJson(client, "render", "renders"));
                routes.Bind(Publish(), (wrongContract ? model.Render : model.Publish)
                    .BindIdempotentJson(client, "publish", "publications"));
            }, options ?? new() { RetryAfter = TimeSpan.FromMinutes(1), RequestTimeout = TimeSpan.FromSeconds(10) });

        public async ValueTask DisposeAsync()
        {
            if (live) await Sql("DROP TABLE IF EXISTS #table");
            await db.DisposeAsync();
        }
    }

    static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new Handler(send)) { BaseAddress = new("https://example.test/") };

    public sealed record BinaryJob(string Id, string Tenant, byte[] Content, string Key, string Artifact);
    public sealed record RenderInput(byte[] Content);

    sealed class BinaryExports : IntegrationModel<RenderInput>
    {
        internal RequestHandle<RenderInput,Receipt> Render { get; }

        internal BinaryExports() : base("binary-export", "1")
        {
            Render = Request<RenderInput>("render").Result<Receipt>("rendered")
                .Recovery(Recovery("render-key").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                    .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task BinaryInputSurvivesEntityCreationDispatchCompletionAndReadback()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "binary_jobs_" + Guid.NewGuid().ToString("N");
        var jobs = new DomainModelBuilder().Entity<BinaryJob>("studio/binary");
        var mapping = PostgresEntityRepositoryMapping.For(jobs).Table("public", table)
            .Identity(j => j.Id, "id").Partition(j => j.Tenant, "tenant").Column(j => j.Content, "content")
            .Column(j => j.Key, "job_key").Column(j => j.Artifact, "artifact").Build();
        var storage = PostgresPersistenceBindings.Define(new("binary"), p => p.Entity(jobs, mapping)).Bind(db, authority: "studio");
        var repository = storage.Repository(jobs);
        var render = new BinaryExports().Render;
        var record = jobs.Transition<Receipt, bool>(new("studio/confirm"), new("1"), t => t
            .Requires((j, _) => j.Artifact == "", (_, _) => false)
            .Set(new("store"), j => j.Artifact, (_, r) => r.Reference).Return(true));
        var effect = jobs.RequestEffect(render, key: j => j.Key, input: j => new(j.Content), record: record,
            receipt: j => j.Artifact, reference: r => r.Reference);
        byte[] bytes = [0, 255, 42, 0];
        byte[]? received = null;
        using var client = Client(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.NotFound);
            received = (await request.Content!.ReadFromJsonAsync<RenderInput>(ct))!.Content;
            return Accepted("done");
        });
        var providers = new RequestProviders<RenderInput,Receipt>(("A", "v1", render.BindIdempotentJson(client, "render", "renders")));
        var job = new BinaryJob("a", "one", bytes, providers.Select("A").Pin("work"), "");
        Assert.Equal(bytes, effect.Prepare(ObservationValue.FromObject(job)).Input.Content);
        await using var create = db.CreateCommand($"""
            CREATE TABLE {table}(id text NOT NULL, tenant text NOT NULL, content bytea NOT NULL, job_key text NOT NULL,
                artifact text NOT NULL, observation_version bigint NOT NULL, next_attempt timestamptz NOT NULL DEFAULT now(),
                delivery_key text, delivery_attempts integer NOT NULL DEFAULT 0, PRIMARY KEY(tenant,id))
            """);
        await create.ExecuteNonQueryAsync();
        try
        {
            var context = OperationContext.Create();
            await repository.Create(context, jobs.Definition.CreateSnapshot(job.Id, job), Cohesive.Storage.EntityCreationPolicy.IfAbsent);
            using var worker = storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes => routes.Bind(effect, providers));
            await worker.RunOnceAsync();
            Assert.Equal(bytes, received);
            var stored = await repository.TryGetEntity(context, "a", new(partitionKey: "one"));
            Assert.Equal("done", stored!.Artifact);
            Assert.Equal(bytes, stored.Content);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void ProviderCatalogValidatesBindingsAndRequiresUnambiguousAdmission()
    {
        using var client = Client((_, _) => throw new InvalidOperationException("Unexpected request."));
        var model = new Exports();
        var render = model.Render.BindIdempotentJson(client, "render", "renders");
        var publish = model.Publish.BindIdempotentJson(client, "publish", "publications");
        Assert.Throws<ArgumentException>(() => new RequestProviders<Input,Receipt>());
        Assert.Throws<ArgumentException>(() => new RequestProviders<Input,Receipt>(("A:B", "v1", render)));
        Assert.Throws<ArgumentException>(() => new RequestProviders<Input,Receipt>(
            ("A", "v1", render), ("A", "v1", render)));
        Assert.Throws<ArgumentException>(() => new RequestProviders<Input,Receipt>(
            ("A", "v1", render), ("B", "v1", publish)));
        var providers = new RequestProviders<Input,Receipt>(("A", "v1", render), ("A", "v2", render));
        Assert.Throws<ArgumentException>(() => providers.Select("A"));
        Assert.Throws<ArgumentException>(() => providers.Select("a", "v1"));
        Assert.Throws<ArgumentException>(() => providers.Select("B"));
        Assert.Throws<ArgumentException>(() => providers.Select("A", "v1").Pin(".."));
        Assert.Equal("route1:A:v1:work:42", providers.Select("A", "v1").Pin("work:42"));
    }

    [Fact]
    public async Task MissingOrMalformedDestinationCannotReachAnotherAccount()
    {
        var calls = 0;
        using var client = Client((_, _) =>
        {
            calls++;
            return Task.FromResult(Accepted("wrong"));
        });
        var render = new Exports().Render.BindIdempotentJson(client, "render", "renders");
        var providers = new RequestProviders<Input,Receipt>(("A", "v2", render), ("B", "v1", render));
        foreach (var invalid in new[] { "plain-key", "route2:A:v2:key", "route1:A:v2:." })
            await Assert.ThrowsAsync<ArgumentException>(() => providers.ExecuteAsync(invalid, new("a")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            providers.ExecuteAsync("route1:A:v1:work:42", new("a")));
        Assert.Equal(0, calls);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ChangedDefaultAfterLostReplyRecoversOnlyThePinnedAccount()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var log = new List<string>();
        var committed = false;
        using var original = Client((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                log.Add(Uri.UnescapeDataString(request.RequestUri!.AbsolutePath));
                return Task.FromResult(committed ? Accepted("original") : new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            log.Add(request.Headers.GetValues("Idempotency-Key").Single());
            committed = true;
            throw new HttpRequestException("Lost after commit");
        });
        using var other = Client((_, _) =>
        {
            log.Add("wrong destination");
            return Task.FromResult(Accepted("other"));
        });
        var providers = fixture.Providers(original, other);
        var pin = providers.Select("A").Pin("work:42");
        await fixture.Sql($"UPDATE #table SET source_key='{pin}' WHERE tenant='one'");
        using (var first = fixture.Routed(providers))
            Assert.Equal(1, await first.RunOnceAsync());
        Assert.Equal(pin, (await fixture.Claim()).Key);
        await fixture.Due();
        var restarted = fixture.Providers(original, other, reverse: true);
        Assert.NotEqual(pin, restarted.Select("B").Pin("work:42"));
        using var replacement = fixture.Routed(restarted);
        Assert.Equal(1, await replacement.RunOnceAsync());
        Assert.Equal(["/renders/work:42", "work:42", "/renders/work:42"], log);
        Assert.Equal("original//8,//8", await fixture.Status());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ChangingDestinationAfterClaimParksBeforeDispatch()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var calls = 0;
        using var client = Client((_, _) =>
        {
            calls++;
            return Task.FromResult(Accepted("unexpected"));
        });
        using var worker = fixture.Routed(fixture.Providers(client, client));
        await fixture.Sql("UPDATE #table SET source_key='route1:A:v1:work' WHERE tenant='one'");
        Assert.Equal((0L, 1L), await fixture.Backfill(worker.KeyBackfillSql));
        await fixture.Sql("UPDATE #table SET source_key='route1:B:v1:work' WHERE tenant='one'");
        Assert.Equal(1, await worker.RunOnceAsync());
        Assert.True((await fixture.Claim()).Parked);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void OmittedLeaseTracksTimeoutAcrossRecordCopies()
    {
        var baseline = new PostgresDeliveryOptions();
        Assert.Equal(TimeSpan.FromSeconds(1), baseline.RequestTimeout);
        Assert.Equal(TimeSpan.FromSeconds(2), baseline.RetryAfter);
        var slow = baseline with { RequestTimeout = TimeSpan.FromSeconds(2) };
        Assert.Equal(TimeSpan.FromMilliseconds(2250), slow.RetryAfter);
        Assert.Null(slow.MaximumRetryDelay);
        Assert.Equal(baseline.RetryAfter, (slow with { RequestTimeout = TimeSpan.FromSeconds(1) }).RetryAfter);
        var custom = baseline with { RetryAfter = TimeSpan.FromSeconds(4) };
        Assert.Equal(custom.RetryAfter, (custom with { RequestTimeout = slow.RequestTimeout }).RetryAfter);
    }

    [Fact]
    public async Task ExplicitScheduleConflictsExplainBothOverridesBeforeDispatch()
    {
        await using var fixture = new Fixture(live: false);
        using var client = Client((_, _) => throw new InvalidOperationException());
        var timeout = TimeSpan.FromSeconds(2);
        var minimum = TimeSpan.FromMilliseconds(2250);
        var original = new PostgresDeliveryOptions
        {
            RetryAfter = TimeSpan.FromMilliseconds(1250),
            MaximumRetryDelay = TimeSpan.FromMilliseconds(1250),
            RequestTimeout = timeout
        };
        var conflict = Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, original));
        Assert.Equal(nameof(original.RetryAfter), conflict.ParamName);
        Assert.Equal(original.RetryAfter, conflict.ActualValue);
        Assert.Contains(minimum.ToString(), conflict.Message);
        Assert.Contains("Omit RetryAfter and MaximumRetryDelay", conflict.Message);

        var automatic = new PostgresDeliveryOptions { RequestTimeout = timeout };
        using var derived = fixture.Worker(client, automatic);
        using var exact = fixture.Worker(client, original with { RetryAfter = minimum, MaximumRetryDelay = minimum });
        var capped = automatic with { MaximumRetryDelay = minimum - TimeSpan.FromTicks(1) };
        var cap = Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, capped));
        Assert.Equal(nameof(original.MaximumRetryDelay), cap.ParamName);
        Assert.Contains(minimum.ToString(), cap.Message);
        var shortLease = automatic with { RetryAfter = minimum - TimeSpan.FromTicks(1) };
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, shortLease));
        var overflow = automatic with { RequestTimeout = TimeSpan.MaxValue };
        var invalid = Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, overflow));
        Assert.Equal(nameof(original.RequestTimeout), invalid.ParamName);
    }

    [Fact]
    public void OutstandingDistinguishesStoredIntentFromGuardPredicates()
    {
        var jobs = new DomainModelBuilder().Entity<Job>("studio/intent");
        var api = new Exports();
        var record = jobs.Transition<Receipt, bool>(new("studio/finish"), new("1"), t => t
            .Requires((j, _) => j.Rendered != "" && j.Published == "", (_, _) => false)
            .Set(new("store-url"), j => j.Published, (_, r) => r.Reference).Return(true));
        EntityRequestDefinition Bind(System.Linq.Expressions.Expression<Func<Job, bool>>? flag) =>
            jobs.RequestEffect(api.Publish, j => j.PublishKey, j => new Input(j.Rendered),
                record, j => j.Published, r => r.Reference, outstanding: flag).Definition;

        var error = Assert.Throws<ArgumentException>("outstanding", () => Bind(j => j.Rendered != "" && j.Published == ""));
        Assert.Contains("Requires", error.Message);
        Assert.Contains("omit outstanding", error.Message);
        var job = new Job("a", "one", "source", "key", false, "", "");
        var guarded = Bind(null);
        Assert.Equal(EntityRequestStatus.Waiting, guarded.Inspect(ObservationValue.FromObject(job)));
        var ready = job with { Rendered = "movie" };
        Assert.Equal(EntityRequestStatus.Ready, guarded.Inspect(ObservationValue.FromObject(ready)));
        var latched = Bind(j => j.Publish);
        Assert.Equal(EntityRequestStatus.NotRequested, latched.Inspect(ObservationValue.FromObject(ready)));
        Assert.Equal(EntityRequestStatus.Ready, latched.Inspect(ObservationValue.FromObject(ready with { Publish = true })));
    }

    [Fact]
    public async Task InvalidPoliciesAndAmbientTransactionsFailBeforeDispatch()
    {
        await using var fixture = new Fixture(live: false);
        using var client = Client((_, _) => throw new InvalidOperationException());
        Assert.Throws<ArgumentException>(() => fixture.Worker(client, new() { DueColumn = "source_key" }));
        Assert.Throws<ArgumentException>(() => fixture.Worker(client, new() { DueColumn = "observation_version" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, new() { Parallelism = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, new() { RetryAfter = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, new() { RetryAfter = TimeSpan.FromSeconds(1.2) }));
        Assert.Throws<ArgumentException>(() => fixture.Worker(client, new() { DueColumn = "delivery_key" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.Worker(client, new() { MaximumRetryDelay = TimeSpan.FromSeconds(1) }));
        Assert.Throws<ArgumentException>(() => fixture.Worker(client, wrongContract: true));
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
        Assert.Equal(("", 0, false, false), await fixture.Claim());
        // No forced lease expiry between a confirmed render and dependent publication.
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
        var inflight = first.RunBatchAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, await next.RunOnceAsync());
            await fixture.Due();
            Assert.Equal(1, await next.RunOnceAsync());
        }
        finally { released.TrySetResult(); }
        Assert.Equal(new DeliveryBatch(0, 0, 0, 1), await inflight);
        Assert.Equal("winner//8,//8", await fixture.Status());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LateInvalidAttemptCannotParkTheReplacement()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        using var good = Client((_, _) => Task.FromResult(Accepted("winner")));
        using var replacement = fixture.Worker(good);
        using var bad = Client(async (_, _) =>
        {
            await fixture.Due();
            Assert.Equal(1, await replacement.RunOnceAsync());
            throw new InvalidOperationException("Stale projection");
        });
        using var first = fixture.Worker(bad);
        Assert.Equal(new DeliveryBatch(0, 0, 0, 1), await first.RunBatchAsync());
        Assert.Equal(("", 0, false, false), await fixture.Claim());
        Assert.Equal(1, await replacement.RunOnceAsync());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task WrongReceiptTransitionRollsBackAndUnrequestedWorkIsSkipped()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        using var client = Client((_, _) => Task.FromResult(Accepted("rendered")));
        using var worker = fixture.Worker(client, wrongTransition: true);
        Assert.Equal(new DeliveryBatch(0, 0, 1, 0), await worker.RunBatchAsync());
        Assert.True((await fixture.Claim()).Parked);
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

    [Fact]
    public async Task PortableRequestAndOfflineCompletionAgreeForEveryFlagAndReceiptCombination()
    {
        await using var fixture = new Fixture(live: false);
        var effect = fixture.Publish();
        var json = JsonSerializer.Serialize(effect.Definition);
        var plan = JsonSerializer.Deserialize<EntityRequestDefinition>(json)!;
        Assert.Equal(json, JsonSerializer.Serialize(plan));
        Assert.Equal(effect.Definition.Request, plan.Request);
        Assert.Equal(3, plan.Conditions.Length);
        Assert.All(plan.Conditions, c => Assert.NotNull(c.Node));
        Assert.Equal(effect.Record.Reference, plan.Completion);
        var probe = OfflineTransition.Prepare(effect.Record);
        foreach (var requested in new[] { false, true })
        foreach (var artifact in new[] { "", "rendered" })
        foreach (var url in new[] { "", "previous" })
        {
            var job = new Job("a", "one", "k1", "k2", requested, artifact, url);
            var row = ObservationValue.FromObject(job);
            var expected = url.Length > 0 ? EntityRequestStatus.Recorded
                : !requested ? EntityRequestStatus.NotRequested
                : artifact.Length == 0 ? EntityRequestStatus.Waiting : EntityRequestStatus.Ready;
            Assert.Equal(expected, plan.Inspect(row));
            var result = probe.Execute(job, new("receipt"), new("attempt"));
            Assert.Equal(expected == EntityRequestStatus.Ready, result.Outcome);
            if (expected == EntityRequestStatus.Ready)
            {
                Assert.Equal(("k2", new Input("rendered")), effect.Prepare(row));
                Assert.True(effect.Retains(result.State, "k2", "receipt"));
                Assert.False(effect.Retains(result.State, "k1", "receipt"));
            }
            else
                Assert.Throws<InvalidOperationException>(() => effect.Prepare(row));
        }
    }

    [Fact]
    public async Task ReceiptComparisonRunsOnlyOnCompletionAndPreservesIndependentGuards()
    {
        await using var fixture = new Fixture(live: false);
        var effect = fixture.PublishWithSource();
        var ready = new Job("a", "one", "r", "p", true, "artifact", "");
        EntityRequestStatus Inspect(Job job) => effect.Definition.Inspect(ObservationValue.FromObject(job));
        Assert.Equal(3, effect.Definition.Conditions.Length);
        Assert.Equal(EntityRequestStatus.NotRequested, Inspect(ready with { Publish = false }));
        Assert.Equal(EntityRequestStatus.Waiting, Inspect(ready with { Rendered = "" }));
        Assert.Equal(EntityRequestStatus.Recorded, Inspect(ready with { Published = "url" }));
        Assert.Equal(EntityRequestStatus.Ready, Inspect(ready));
        Assert.Equal(("p", new Input("artifact")), effect.Prepare(ObservationValue.FromObject(ready)));

        var probe = OfflineTransition.Prepare(effect.Record);
        var wrong = probe.Execute(ready, new("url", "other"), new("wrong"));
        Assert.False(wrong.Outcome);
        Assert.Equal(ready, wrong.State);
        Assert.False(probe.Execute(ready, new("", "artifact"), new("missing")).Outcome);
        Assert.Equal(ready with { Published = "url" },
            probe.Execute(ready, new("url", "artifact"), new("correct")).State);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task MismatchedReceiptParksWithoutAdvancingAndMatchingLookupRecovers()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var source = "other";
        var calls = new List<string>();
        using var client = Client((request, _) =>
        {
            calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new Receipt("url", source))
            });
        });
        using var worker = fixture.SourceWorker(client);
        Assert.Equal(0, await worker.RunOnceAsync());
        await fixture.Sql("UPDATE #table SET artifact='artifact', publish=false WHERE tenant='one'");
        Assert.Equal(0, await worker.RunOnceAsync());
        Assert.Empty(calls);
        await fixture.Sql("UPDATE #table SET publish=true WHERE tenant='one'");
        Assert.Equal(new DeliveryBatch(0, 0, 1, 0), await worker.RunBatchAsync());
        Assert.True((await fixture.Claim()).Parked);
        Assert.Equal("artifact//7,//8", await fixture.Status());
        Assert.Equal(0, await worker.RunOnceAsync());

        // Reconcile the provider record, then release the parked row with the same key.
        source = "artifact";
        await fixture.Due();
        Assert.Equal(new DeliveryBatch(1, 0, 0, 0), await worker.RunBatchAsync());
        Assert.Equal("artifact/url/8,//8", await fixture.Status());
        Assert.Equal(0, await worker.RunOnceAsync());
        Assert.Equal(["GET /publications/existing-publish", "GET /publications/existing-publish"], calls);
    }

    [Fact]
    public async Task SameReceiptMayReplayButOnlyAnEmptyTargetIsEligible()
    {
        await using var fixture = new Fixture(live: false);
        var effect = fixture.ReplayablePublish();
        var ready = new Job("a", "one", "r", "p", true, "artifact", "");
        var recorded = ready with { Published = "url" };
        EntityRequestStatus Inspect(Job job) => effect.Definition.Inspect(ObservationValue.FromObject(job));

        Assert.Equal(3, effect.Definition.Conditions.Length);
        Assert.Equal(EntityRequestStatus.Ready, Inspect(ready));
        Assert.NotEqual(EntityRequestStatus.Ready, Inspect(ready with { Publish = false }));
        Assert.NotEqual(EntityRequestStatus.Ready, Inspect(ready with { Rendered = "" }));
        Assert.Equal(EntityRequestStatus.Recorded, Inspect(recorded));
        Assert.Throws<NotSupportedException>(() => effect.Record.Definition.StateConditions());

        var probe = OfflineTransition.Prepare(effect.Record);
        var initial = probe.Execute(ready, new("url"), new("first"));
        Assert.True(initial.Outcome);
        Assert.Equal(recorded, initial.State);
        var replay = probe.Execute(recorded, new("url"), new("repeat"));
        Assert.True(replay.Outcome);
        Assert.Equal(recorded, replay.State);
        var conflict = probe.Execute(recorded, new("different"), new("conflict"));
        Assert.False(conflict.Outcome);
        Assert.Equal(recorded, conflict.State);
        Assert.False(probe.Execute(ready, new(""), new("empty")).Outcome);
    }

    [Fact]
    public void ReplayRecognitionRequiresBothDeclaredFieldsAndEquality()
    {
        var jobs = new DomainModelBuilder().Entity<Job>("studio/receipts");
        var api = new Exports();
        EntityRequestEffect<Job,Input,Receipt,bool> Declare(Transition<Job,Receipt,bool> record) =>
            jobs.RequestEffect(api.Publish, key: j => j.PublishKey, input: j => new(j.Rendered),
                record: record, receipt: j => j.Published, reference: r => r.Reference);

        var reversed = jobs.Transition<Receipt,bool>(new("reverse"), new("1"), t => t
            .Requires((j, r) => r.Reference == j.Published || "" == j.Published, (_, _) => false).Return(true));
        Assert.Single(Declare(reversed).Definition.Conditions);
        var wrongTarget = jobs.Transition<Receipt,bool>(new("other"), new("1"), t => t
            .Requires((j, r) => j.Rendered == "" || j.Rendered == r.Reference, (_, _) => false).Return(true));
        var wrongReference = jobs.Transition<Receipt,bool>(new("source"), new("1"), t => t
            .Requires((j, r) => j.Published == "" || j.Published == r.Source, (_, _) => false).Return(true));
        var differentFields = jobs.Transition<Receipt,bool>(new("different"), new("1"), t => t
            .Requires((j, r) => j.Published == "" || j.Rendered == r.Reference, (_, _) => false).Return(true));
        var inequality = jobs.Transition<Receipt,bool>(new("unequal"), new("1"), t => t
            .Requires((j, r) => j.Published == "" || j.Published != r.Reference, (_, _) => false).Return(true));
        var nonempty = jobs.Transition<Receipt,bool>(new("sentinel"), new("1"), t => t
            .Requires((j, r) => j.Published == "pending" || j.Published == r.Reference, (_, _) => false).Return(true));
        foreach (var unsupported in new[] { wrongTarget, wrongReference, differentFields, inequality, nonempty })
            Assert.Throws<NotSupportedException>(() => Declare(unsupported));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ReplayGuardNeverRedispatchesAfterRecordingEvenOnWorkerReplacement()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("UPDATE #table SET artifact='ready' WHERE tenant='one'");
        var calls = new List<string>();
        using var client = Client((request, _) =>
        {
            calls.Add(request.Method.Method);
            return Task.FromResult(request.Method == HttpMethod.Get
                ? new HttpResponseMessage(HttpStatusCode.NotFound) : Accepted("url"));
        });
        using (var first = fixture.ReplayWorker(client))
            Assert.Equal(1, await first.RunOnceAsync());
        await fixture.Due();
        using var replacement = fixture.ReplayWorker(client);
        Assert.Equal(0, await replacement.RunOnceAsync());
        Assert.Equal(["GET", "POST"], calls);
        Assert.Equal("ready/url/8,//8", await fixture.Status());
    }

    [Fact]
    public void ProviderInspectionLowersEachDeclaredRequestWithoutAClient()
    {
        Cohesive.Execution.IExecutionDocumentSource model = new Exports();
        var documents = model.ExecutionDocuments;
        Assert.NotEmpty(documents);
        Assert.Equal(documents.Count, documents.Select(d => d.Reference).Distinct().Count());
        Assert.Equal(documents.Select(d => d.Reference), model.ExecutionDocuments.Select(d => d.Reference));
        Assert.Contains(documents, d => d.Metadata.DefinitionId.Value.Contains("render", StringComparison.Ordinal));
        Assert.Contains(documents, d => d.Metadata.DefinitionId.Value.Contains("publish", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitFlagsSelectTheSameRowsAsTheTransition(bool publish)
    {
        var jobs = new DomainModelBuilder().Entity<Job>("studio/flags");
        var api = new Exports();
        var job = new Job("a", "one", "r", "p", publish, "artifact", "");
        var guards = new System.Linq.Expressions.Expression<Func<Job, Receipt, bool>>[]
        {
            (j, _) => j.Publish == true, (j, _) => true == j.Publish,
            (j, _) => j.Publish != false, (j, _) => false != j.Publish,
            (j, _) => j.Publish == false, (j, _) => false == j.Publish,
            (j, _) => j.Publish != true, (j, _) => true != j.Publish
        };
        for (var i = 0; i < guards.Length; ++i)
        {
            var record = jobs.Transition<Receipt, bool>(new($"flags/{i}"), new("1"), t => t
                .Requires(guards[i], (_, _) => false)
                .Requires((j, r) => j.Published == "" && r.Reference != "", (_, _) => false)
                .Set(new("save"), j => j.Published, (_, r) => r.Reference).Return(true));
            var effect = jobs.RequestEffect(api.Publish, key: j => j.PublishKey, input: j => new(j.Rendered),
                record: record, receipt: j => j.Published, reference: r => r.Reference);
            var expected = guards[i].Compile()(job, new("ready"));
            Assert.Equal(expected, effect.Definition.Inspect(ObservationValue.FromObject(job)) == EntityRequestStatus.Ready);
            Assert.Equal(expected, OfflineTransition.Prepare(record).Execute(job, new("ready"), new("apply")).Outcome);
        }
    }

    [Fact]
    public void ReversedReceiptComparisonDoesNotConcealAStateOnlyRequirement()
    {
        var jobs = new DomainModelBuilder().Entity<Job>("studio/reversed");
        var transition = jobs.Transition<Receipt,bool>(new("compare"), new("1"), t => t
            .Requires((job, receipt) => receipt.Source == job.Rendered && job.Publish, (_, _) => false)
            .Return(true));
        var required = Assert.Single(transition.Definition.StateConditions());
        Assert.Equal(FieldPath.FromField("Publish"), Assert.IsType<FieldExpr>(required.Predicate).Path);
        var probe = OfflineTransition.Prepare(transition);
        var job = new Job("a", "one", "r", "p", true, "artifact", "");
        Assert.True(probe.Execute(job, new("url", "artifact"), new("valid")).Outcome);
        Assert.False(probe.Execute(job, new("url", "other"), new("invalid")).Outcome);
        Assert.False(probe.Execute(job with { Publish = false }, new("url", "artifact"), new("blocked")).Outcome);
    }

    [Fact]
    public void MixedAndSplitsButMixedOrAndUnsupportedStateTermsFailClosed()
    {
        var jobs = new DomainModelBuilder().Entity<Job>("studio/guards");
        var api = new Exports();
        var mixed = jobs.Transition<Receipt,bool>(new("mixed"), new("1"), t => t
            .Requires((j, r) => j.Publish && r.Reference != "", (_, _) => false).Return(true));
        var either = jobs.Transition<Receipt,bool>(new("either"), new("1"), t => t
            .Requires((j, r) => j.Publish || r.Reference != "", (_, _) => false).Return(true));
        var unsupported = jobs.Transition<Receipt,bool>(new("unsupported"), new("1"), t => t
            .Requires((j, _) => j.Tenant != "one", (_, _) => false).Return(true));
        var conflict = jobs.Transition<Receipt,bool>(new("conflict"), new("1"), t => t
            .Requires((j, _) => j.Published != "", (_, _) => false).Return(true));
        EntityRequestEffect<Job,Input,Receipt,bool> Declare(Transition<Job,Receipt,bool> record) =>
            jobs.RequestEffect(api.Publish, key: j => j.PublishKey, input: j => new(j.Rendered),
                record: record, receipt: j => j.Published, reference: r => r.Reference);
        var mixedEffect = Declare(mixed);
        var plan = mixedEffect.Definition;
        var job = new Job("a", "one", "r", "p", true, "artifact", "");
        Assert.Equal(EntityRequestStatus.Ready, plan.Inspect(ObservationValue.FromObject(job)));
        var probe = OfflineTransition.Prepare(mixedEffect.Record);
        Assert.False(probe.Execute(job, new(""), new("empty-response")).Outcome);
        Assert.True(probe.Execute(job, new("accepted"), new("receipt")).Outcome);
        Assert.Equal(2, plan.Conditions.Length);
        Assert.Contains(plan.Conditions, test => test.Test == EffectFieldTest.True && test.Node != null);
        Assert.Contains("combines state and input", Assert.Throws<NotSupportedException>(() => Declare(either)).Message);
        Assert.Throws<NotSupportedException>(() => Declare(unsupported));
        Assert.Throws<ArgumentException>(() => Declare(conflict));
        Assert.Throws<ArgumentException>(() => jobs.RequestEffect(api.Publish,
            key: j => j.Published, input: j => new(j.Rendered), record: mixed,
            receipt: j => j.Published, reference: r => r.Reference));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task OnlyEligibleJobsReachTheProviderAcrossMixedStates()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("""
            UPDATE #table SET artifact='ready', url='done';
            INSERT INTO #table VALUES ('b','one','rb','pb',false,'ready','',1),
                                      ('c','one','rc','pc',true,'ready','',1),
                                      ('d','one','rd','pd',true,'','',1);
            """);
        var paths = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var client = Client((request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Accepted("ref"));
        });
        using var worker = fixture.Worker(client);
        Assert.Equal(2, await worker.RunOnceAsync());
        Assert.Equal(["/publications/pc", "/renders/rd"], paths.Order(StringComparer.Ordinal));
        await fixture.Due();
        Assert.Equal(1, await worker.RunOnceAsync());
        Assert.Contains("/publications/pd", paths);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LookupOfPriorAttemptNeverAuthorizesANewSubmission(bool committed)
    {
        using var client = Client((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/publications/pk", request.RequestUri!.AbsolutePath);
            return Task.FromResult(committed ? Accepted("stored") : new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        var provider = new Exports().Publish.BindIdempotentJson(client, "publish", "publications");
        var (found, result) = await provider.LookupAsync("pk");
        Assert.Equal(committed, found);
        Assert.Equal(committed ? "stored" : null, result?.Reference);
    }

    [Theory]
    [InlineData(true, "1", "published", 1)]
    [InlineData(true, "1", "new-reply", 2)]
    [InlineData(false, "1", "published", 2)]
    [InlineData(true, "2", "published", 2)]
    public async Task RequiredDeliveryChecksExactRequestsEvenWithNoRoutes(bool publishOnly, string revision, string result, int count)
    {
        await using var fixture = new Fixture(live: false);
        using var client = Client((_, _) => throw new Xunit.Sdk.XunitException("Unexpected HTTP"));
        var error = Assert.Throws<MissingDeliveryHandlerException>(() =>
            fixture.RequireExports(client, publishOnly, new Exports(revision, result)));
        Assert.Equal("delivery.missingHandler", error.Code);
        Assert.Equal(count, error.Missing.Count);
        Assert.Contains($"studio/requests/render@{revision}", error.Message);
        if (count == 2)
            Assert.Contains($"studio/requests/publish@{revision}", error.Message);
        using var complete = fixture.Worker(client);
        using var partial = fixture.ReplayWorker(client);
    }

    [Fact]
    public async Task DuplicateTargetNamesBothRequestsAndTheColumn()
    {
        await using var fixture = new Fixture(live: false);
        using var client = Client((_, _) => throw new Xunit.Sdk.XunitException("Unexpected HTTP"));
        var conflict = Assert.Throws<DuplicateDeliveryTargetException>(() => fixture.Duplicate(client));
        Assert.Contains("render", conflict.Message);
        Assert.Contains("publish", conflict.Message);
        Assert.Contains("url", conflict.Message);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PreflightReadsMappedAndWorkerColumnsWithoutStartingDelivery()
    {
        await using var fixture = new Fixture();
        using var client = Client((_, _) => throw new Xunit.Sdk.XunitException("Unexpected HTTP"));
        using var worker = fixture.Worker(client);
        await Assert.ThrowsAsync<PostgresSchemaValidationException>(fixture.CheckMappings);
        await fixture.Seed();
        var before = await fixture.Status();
        await fixture.CheckMappings();
        await worker.ValidateSchemaAsync();
        Assert.Equal(before, await fixture.Status());
        Assert.Null(worker.ExecuteTask);
        await fixture.Sql("ALTER TABLE #table DROP COLUMN next_attempt");
        await fixture.CheckMappings();
        var workerDrift = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => worker.ValidateSchemaAsync());
        Assert.Equal("next_attempt", workerDrift.Column);
        await fixture.Sql("ALTER TABLE #table DROP COLUMN observation_version");
        var missing = await Assert.ThrowsAsync<PostgresSchemaValidationException>(fixture.CheckMappings);
        Assert.Equal("observation_version", missing.Column);
        Assert.Contains("Missing column", missing.Message);
        Assert.Equal(PostgresSchemaDiagnosticCodes.ColumnMismatch, missing.Code);
    }

    [Fact]
    public async Task RetryDuringOutageNeverClaimsAndDoesNotChangeManualChecks()
    {
        await using var fixture = new Fixture(false, "Host=127.0.0.1;Port=1;Timeout=1");
        using var client = Client((_, _) => throw new Xunit.Sdk.XunitException("Unexpected HTTP"));
        using var strict = fixture.Worker(client);
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => strict.StartAsync(default));
        using var retry = fixture.Worker(client, new() { RetryTransientStartup = true });
        await retry.StartAsync(default);
        Assert.False(((IStartupReadiness)retry).IsStartupReady);
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => retry.RunOnceAsync());
        await retry.StopAsync(default);
        Assert.False(retry.IsSchemaValidated);
        Assert.True(retry.ExecuteTask!.IsCompleted);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task StartupRejectsSchemaDriftBeforeSending()
    {
        await using var fixture = new Fixture();
        using var client = Client((_, _) => throw new Xunit.Sdk.XunitException("Unexpected HTTP"));
        using var worker = fixture.Worker(client, new() { RetryTransientStartup = true });
        await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => worker.StartAsync(default));
        await fixture.Seed();
        foreach (var ddl in new[] {
            "ALTER TABLE #table DROP COLUMN next_attempt",
            "ALTER TABLE #table ADD next_attempt timestamp NOT NULL DEFAULT now()",
            "ALTER TABLE #table ALTER next_attempt TYPE timestamptz, DROP CONSTRAINT #table_pkey" })
        {
            await fixture.Sql(ddl);
            await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => worker.StartAsync(default));
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task MalformedKeysAndConstraintFailuresDoNotInterruptHealthyPeers()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("""
            UPDATE #table SET source_key=' ' WHERE tenant='one';
            INSERT INTO #table VALUES ('b','one','..','b',false,'','',1),
                                      ('c','one','reject','c',false,'','',1),
                                      ('d','one','good','d',false,'','',1);
            ALTER TABLE #table ADD CHECK (job_id <> 'c' OR artifact = '');
            """);
        var paths = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var client = Client((request, _) =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(Accepted("rendered"));
        });
        using var worker = fixture.Worker(client, new());
        Assert.Equal(new DeliveryBatch(1, 0, 3, 0), await worker.RunBatchAsync());
        Assert.Equal(["/renders/good", "/renders/reject"], paths.Order(StringComparer.Ordinal));
        Assert.Equal(0, await worker.RunOnceAsync());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ChangedOutstandingKeyParksBeforeLookupAndBackoffSurvivesRestart()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var calls = 0;
        using var client = Client((_, _) =>
        {
            calls++;
            throw new HttpRequestException("Unavailable");
        });
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            using var worker = fixture.Worker(client);
            Assert.Equal(new DeliveryBatch(0, 1, 0, 0), await worker.RunBatchAsync());
            Assert.Equal(("existing-render", attempt, false, attempt == 3), await fixture.Claim());
            await fixture.Due();
        }
        await fixture.Sql("UPDATE #table SET source_key='rotated' WHERE tenant='one'");
        using var next = fixture.Worker(client);
        Assert.Equal(new DeliveryBatch(0, 0, 1, 0), await next.RunBatchAsync());
        Assert.Equal(("existing-render", 4, true, true), await fixture.Claim());
        Assert.Equal(3, calls);
        await fixture.Sql("UPDATE #table SET source_key=delivery_key, delivery_attempts=0, next_attempt=now() WHERE tenant='one'");
        Assert.Equal(("existing-render", 0, false, false), await fixture.Claim());
        using var unavailable = fixture.Worker(client);
        Assert.Equal(new DeliveryBatch(0, 1, 0, 0), await unavailable.RunBatchAsync());
        Assert.Equal(("existing-render", 1, false, false), await fixture.Claim());
        await fixture.Due();
        using var good = Client((_, _) => Task.FromResult(Accepted("retained")));
        using var repaired = fixture.Worker(good);
        Assert.Equal(new DeliveryBatch(1, 0, 0, 0), await repaired.RunBatchAsync());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task UnexpectedFaultAndFailedParkLeaveLeaseRecoverableWhilePeersCommit()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("""
            ALTER TABLE #table ADD CONSTRAINT prevent_parking CHECK (next_attempt <> 'infinity');
            INSERT INTO #table VALUES ('b','one','healthy','unused',false,'','',1);
            """);
        using var client = Client((request, _) => request.RequestUri!.AbsolutePath == "/renders/healthy"
            ? Task.FromResult(Accepted("ok"))
            : throw new NullReferenceException("Unexpected application error"));
        using var worker = fixture.Worker(client);
        Assert.Equal(new DeliveryBatch(1, 1, 0, 0), await worker.RunBatchAsync());
        Assert.Equal(("existing-render", 1, false, false), await fixture.Claim());
        Assert.Equal(0, await worker.RunOnceAsync());
        await fixture.Sql("ALTER TABLE #table DROP CONSTRAINT prevent_parking");
        await fixture.Due();
        Assert.Equal(new DeliveryBatch(0, 0, 1, 0), await worker.RunBatchAsync());
        Assert.Equal(("existing-render", 2, true, true), await fixture.Claim());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task HostedWorkerContinuesPollingAfterParkingFails()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("""
            ALTER TABLE #table ADD CHECK (next_attempt <> 'infinity');
            INSERT INTO #table VALUES ('b','one','healthy','unused',false,'','',1);
            """);
        var reachedPeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath != "/renders/healthy")
                throw new NullReferenceException("Unexpected callback failure");
            reachedPeer.TrySetResult();
            return Task.FromResult(Accepted("ok"));
        });
        using var worker = fixture.Worker(client, new() { Parallelism = 1, RetryAfter = TimeSpan.FromMinutes(1) });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        try
        {
            Assert.True(((IStartupReadiness)worker).IsStartupReady);
            await reachedPeer.Task.WaitAsync(timeout.Token);
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.Equal(("existing-render", 1, false, false), await fixture.Claim());
        }
        finally { await worker.StopAsync(timeout.Token); }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task HistoricalNullAndBlankKeysBlockTheEntirePartitionBeforeStartup()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        // A migration can precede the NOT NULL and schema checks that protect live delivery.
        await fixture.Sql("""
            ALTER TABLE #table ALTER COLUMN source_key DROP NOT NULL;
            INSERT INTO #table VALUES ('b','one',NULL,'unused',false,'','',1),
                                      ('c','one','rc','  ',true,'ready','',1),
                                      ('d','one',NULL,'unused',false,'done','',1);
            """);
        using var client = Client((_, _) => throw new InvalidOperationException("No HTTP"));
        using var worker = fixture.Worker(client);
        Assert.Equal((2L, 0L), await fixture.Backfill(worker.KeyBackfillSql));
        Assert.Equal(("", 0, false, false), await fixture.Claim());
        Assert.Equal((0L, 1L), await fixture.Backfill(worker.KeyBackfillSql, "two"));
        await fixture.Sql("UPDATE #table SET output_key='pc' WHERE job_id='c'");
        Assert.Equal((1L, 0L), await fixture.Backfill(worker.KeyBackfillSql));
        await fixture.Sql("UPDATE #table SET source_key='rb' WHERE job_id='b'");
        Assert.Equal((0L, 3L), await fixture.Backfill(worker.KeyBackfillSql));
        Assert.Equal((0L, 0L), await fixture.Backfill(worker.KeyBackfillSql));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task BackfillPinsOnlyEligibleUnpinnedRowsIncludingLeasesAndRespectsPartition()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("""
            UPDATE #table SET next_attempt=now()+interval '1 hour' WHERE tenant='one';
            INSERT INTO #table VALUES ('b','one','rb','pb',true,'ready','',1),
                                      ('c','one','rc','pc',false,'ready','',1),
                                      ('d','one','rd','pd',true,'ready','done',1);
            INSERT INTO #table VALUES ('e','one','re','pe',true,'','',1,'infinity','earlier',7);
            """);
        using var client = Client((_, _) => throw new Xunit.Sdk.XunitException("No provider calls expected"));
        using var worker = fixture.Worker(client);
        Assert.Null(await worker.InspectAsync("missing"));
        Assert.Equal(new PostgresDeliveryState(0, false, true, false, null), await worker.InspectAsync("a"));
        Assert.Equal((0L, 2L), await fixture.Backfill(worker.KeyBackfillSql));
        Assert.Equal((0L, 0L), await fixture.Backfill(worker.KeyBackfillSql));
        Assert.Equal(new PostgresDeliveryState(0, false, true, true, true), await worker.InspectAsync("a"));
        Assert.Equal(new PostgresDeliveryState(0, false, true, true, true), await worker.InspectAsync("b"));
        Assert.Equal(new PostgresDeliveryState(0, false, false, false, null), await worker.InspectAsync("c"));
        Assert.Equal(new PostgresDeliveryState(0, false, false, false, null), await worker.InspectAsync("d"));
        Assert.Equal(new PostgresDeliveryState(7, true, true, true, false), await worker.InspectAsync("e"));
        Assert.Equal(("existing-render", 0, false, true), await fixture.Claim());
        Assert.Equal((0L, 1L), await fixture.Backfill(worker.KeyBackfillSql, "two"));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task HistoricalBackfillDetectsChangedSelectorAndInspectionSurvivesRestart()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        await fixture.Sql("ALTER TABLE #table ADD delivery_park_reason text");
        var options = new PostgresDeliveryOptions { PersistParkReason = true };
        using var client = Client((_, _) => throw new Xunit.Sdk.XunitException("No provider calls expected"));
        using var original = fixture.Worker(client, options);
        using var changed = fixture.Worker(client, options, changedKey: true);
        Assert.NotEqual(original.KeyBackfillSql, changed.KeyBackfillSql);
        Assert.Equal((0L, 1L), await fixture.Backfill(original.KeyBackfillSql));
        Assert.Equal((0L, 0L), await fixture.Backfill(changed.KeyBackfillSql));
        Assert.Equal(new PostgresDeliveryState(0, false, true, true, false), await changed.InspectAsync("a"));
        Assert.Equal(new DeliveryBatch(0, 0, 1, 0), await changed.RunBatchAsync());
        using var restart = fixture.Worker(client, options, changedKey: true);
        var parked = await restart.InspectAsync("a");
        Assert.Equal(new PostgresDeliveryState(1, true, true, true, false)
            { ParkReason = DeliveryParkReason.OutstandingKeyChanged }, parked);
        Assert.DoesNotContain("existing-", JsonSerializer.Serialize(parked));
        Assert.Equal(new PostgresDeliveryState(1, true, true, true, true)
            { ParkReason = DeliveryParkReason.OutstandingKeyChanged }, await original.InspectAsync("a"));
        Assert.Equal(("existing-render", 1, true, true), await fixture.Claim());
        Assert.Equal("//7,//8", await fixture.Status());
    }

    [Fact]
    public void OnlyObservationFieldsCanUseTheImplicitRoot()
    {
        var jobs = new DomainModelBuilder().Entity<Job>("studio/roots");
        var definition = jobs.Transition<Job,bool>(new("roots"), new("1"), t => t
            .Requires((job, input) => job.Publish && input.Publish, (_, _) => false).Return(true)).Definition;
        var rule = Assert.Single(definition.Preconditions);
        var field = new FieldExpr(FieldPath.FromField("Publish"));
        TransitionDefinition With(FieldExpr expression) => new(definition.Input, definition.Observation, definition.Outcome,
            [new(rule.Id, expression, rule.Rejection)], definition.Body);
        Assert.Single(With(field).StateConditions());
        Assert.Single(With(field with { Binding = TransitionBindingIds.Observation }).StateConditions());
        Assert.Empty(With(field with { Binding = TransitionBindingIds.Input }).StateConditions());
        Assert.Throws<NotSupportedException>(() => With(field with { Binding = new("other") }).StateConditions());
    }

    [JsonConverter(typeof(JsonStringEnumConverter<DecisionState>))]
    public enum DecisionState { Pending, Accepted, Refused }
    public sealed record Review(string Id, string Tenant, string Key, DecisionState State, string Reference);
    public sealed record Refusal(string Code);
    public sealed record Disposition(DecisionState State, string Reference);

    [Fact]
    public void RetainedKeysRejectStaticOverwritesEvenInsideBranches()
    {
        var jobs = new DomainModelBuilder().Entity<Review>("studio/guarded");
        var api = new Exports();
        var clear = jobs.Transition<Receipt, bool>(new("studio/clear"), new("1"), t => t
            .Set(j => j.Key, "").Return(true));
        var error = Assert.Throws<ArgumentException>(() => jobs.RequestEffect(api.Render,
            j => j.Key, j => new Input(j.Id), clear, j => j.Reference, r => r.Reference));
        Assert.Contains("studio/clear", error.Message);
        Assert.Contains("retained provider key 'Key'", error.Message);
        var replace = jobs.Transition<Disposition, bool>(new("studio/change"), new("1"), t => t
            .Requires((j, _) => j.State == DecisionState.Pending, (_, _) => false)
            .Choose(new("branch"), choice => choice
                .Case(new("yes"), (j, _) => j.Reference == "", b => b
                    .Set(new("rotate"), j => j.Key, "sensitive").Return(true))
                .Fallback(new("no"), b => b.Return(false))));
        var nested = Assert.Throws<ArgumentException>(() => jobs.DecisionEffect(api.Render.Failure<Refusal>("refused"),
            j => j.Key, j => new Input(j.Id), replace, retained: j => new Disposition(j.State, j.Reference)));
        Assert.Contains("rotate", nested.Message);
        Assert.DoesNotContain("sensitive", nested.Message);
    }

    [Fact]
    public void RequestAndDecisionUseSameEnumAndTextGates()
    {
        var jobs = new DomainModelBuilder().Entity<Review>("studio/guards");
        var api = new Exports();
        var provider = new Exports().Render.Failure<Refusal>("refused");
        var complete = jobs.Transition<Receipt, bool>(new("studio/record"), new("1"), t => t
            .Requires((j, r) => DecisionState.Pending == j.State && j.Key != "" && j.Reference == "" &&
                "one" == j.Tenant && r.Reference != "", (_, _) => false)
            .Set(new("reference"), j => j.Reference, (_, r) => r.Reference).Return(true));
        var request = jobs.RequestEffect(api.Render, j => j.Key, j => new Input(j.Id),
            complete, j => j.Reference, r => r.Reference);
        var decide = jobs.Transition<Disposition, bool>(new("studio/decide"), new("1"), t => t
            .Requires((j, _) => j.State == DecisionState.Pending && j.Key != "" &&
                j.Reference == "" && j.Tenant == "one", (_, _) => false)
            .Set(new("state"), j => j.State, (_, r) => r.State).Return(true));
        var decision = jobs.DecisionEffect(provider,
            j => j.Key, j => new Input(j.Id), decide, retained: j => new Disposition(j.State, j.Reference));
        var pending = new Review("a", "one", "k", DecisionState.Pending, "");
        foreach (var row in new[] { pending, pending with { State = DecisionState.Refused },
                     pending with { Tenant = "two" }, pending with { Key = "" }, pending with { Reference = "url" } })
        {
            var value = ObservationValue.FromObject(row);
            Assert.Equal(row == pending, request.Definition.Inspect(value) == EntityRequestStatus.Ready);
            Assert.Equal(row == pending, decision.IsPending(value));
        }
        var probe = OfflineTransition.Prepare(complete);
        Assert.False(probe.Execute(pending, new(""), new("empty")).Outcome);
        Assert.True(probe.Execute(pending, new("url"), new("ok")).Outcome);
    }

    sealed class ParkingLog : ILogger
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format) => Entries.Add(format(state, error));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task DurableReasonIsFencedWithParkingAndClearedOnRepair()
    {
        await using var fixture = new Fixture();
        await fixture.Seed();
        var options = new PostgresDeliveryOptions { PersistParkReason = true };
        using var client = Client((_, _) => Task.FromResult(Accepted("secret-reference")));
        var log = new ParkingLog();
        using var wrong = fixture.Worker(client, options, wrongTransition: true, log: log);
        await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => wrong.StartAsync(default));
        await fixture.Sql("ALTER TABLE #table ADD delivery_park_reason text");
        Assert.Equal(new DeliveryBatch(0, 0, 1, 0), await wrong.RunBatchAsync());
        var entry = Assert.Single(log.Entries);
        Assert.Contains("ReceiptMismatch", entry);
        Assert.DoesNotContain("secret-reference", entry);
        Assert.DoesNotContain("existing-render", entry);
        using var restarted = fixture.Worker(client, options);
        Assert.Equal(DeliveryParkReason.ReceiptMismatch, (await restarted.InspectAsync("a"))!.ParkReason);
        await fixture.Sql("UPDATE #table SET delivery_park_reason='future' WHERE tenant='one'");
        Assert.Equal(DeliveryParkReason.Unknown, (await restarted.InspectAsync("a"))!.ParkReason);
        await fixture.Due();
        Assert.Null((await restarted.InspectAsync("a"))!.ParkReason);
        Assert.Equal(new DeliveryBatch(1, 0, 0, 0), await restarted.RunBatchAsync());
        await fixture.Sql("UPDATE #table SET next_attempt='infinity' WHERE tenant='one'");
        Assert.Null((await restarted.InspectAsync("a"))!.ParkReason);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task EnumGateLimitsDispatchAndComputedKeyMismatchParksAfterRollback()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = $"guarded_{Guid.NewGuid():N}";
        var jobs = new DomainModelBuilder().Entity<Review>("studio/guarded");
        var storage = PostgresPersistenceBindings.Define(new("studio"), b =>
            b.Entity(jobs, PostgresEntityRepositoryMapping.For(jobs).Table("public", table)
                .Identity(j => j.Id, "id").Partition(j => j.Tenant, "tenant").Column(j => j.Key, "key")
                .Column(j => j.State, "state").Column(j => j.Reference, "reference").Build())).Bind(db, "studio");
        var complete = jobs.Transition<Receipt, bool>(new("studio/complete"), new("1"), t => t
            .Requires((j, _) => j.State == DecisionState.Pending && j.Key != "" && j.Reference == "", (_, _) => false)
            .Set(new("store"), j => j.Reference, (_, r) => r.Reference)
            .Set(new("computed"), j => j.Key, (_, r) => r.Source).Return(true));
        var request = new Exports().Render;
        var effect = jobs.RequestEffect(request, j => j.Key, j => new Input(j.Id), complete, j => j.Reference, r => r.Reference);
        using var client = Client((_, _) => Task.FromResult(Accepted("receipt")));
        using var worker = storage.DeliverFrom(jobs, "one", NullLogger.Instance,
            routes => routes.Bind(effect, request.BindIdempotentJson(client, "render", "renders")),
            new() { PersistParkReason = true });
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, key text NOT NULL, state text NOT NULL,
                    reference text NOT NULL, observation_version bigint NOT NULL, next_attempt timestamptz NOT NULL DEFAULT now(),
                    delivery_key text, delivery_attempts integer NOT NULL DEFAULT 0, delivery_park_reason text, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('a','one','k','Pending','',7), ('b','one','x','Refused','',9);
                """);
            await setup.ExecuteNonQueryAsync();
            Assert.True((await worker.InspectAsync("a"))!.Eligible);
            Assert.False((await worker.InspectAsync("b"))!.Eligible);
            Assert.Equal(new DeliveryBatch(0, 0, 1, 0), await worker.RunBatchAsync());
            Assert.Equal(DeliveryParkReason.CompletionKeyMismatch, (await worker.InspectAsync("a"))!.ParkReason);
            await using var query = db.CreateCommand($"SELECT key || '/' || reference || '/' || observation_version FROM {table} WHERE id='a'");
            Assert.Equal("k//7", await query.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void DecisionRequiresAPendingGuardAndADeclaredFailure()
    {
        var jobs = new DomainModelBuilder().Entity<Review>("studio/review");
        var unrestricted = jobs.Transition<Disposition, bool>(new("studio/unconditional"), new("1"), t => t
            .Set(new("save-state"), j => j.State, (_, result) => result.State).Return(true));
        var guarded = jobs.Transition<Disposition, bool>(new("studio/guarded"), new("1"), t => t
            .Requires((j, _) => j.State == DecisionState.Pending, (_, _) => false)
            .Set(new("save-state"), j => j.State, (_, result) => result.State).Return(true));
        Assert.Throws<ArgumentException>(() => jobs.DecisionEffect(new Exports().Render.Failure<Refusal>("refused"),
            j => j.Key, j => new Input(j.Id), unrestricted, j => new Disposition(j.State, j.Reference)));
        Assert.Throws<NotSupportedException>(() => jobs.DecisionEffect(new Exports().Render,
            j => j.Key, j => new Input(j.Id), guarded, j => new Disposition(j.State, j.Reference)));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task AcceptedDecisionRetainsReference() => CheckDecision(refuse: false, corrupt: false);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task RefusalIsTerminalWithoutInventingAReceipt() => CheckDecision(refuse: true, corrupt: false);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task WrongRetainedDecisionRollsBackAndParks() => CheckDecision(refuse: true, corrupt: true);

    static (DomainEntity<Review> Jobs, PostgresPersistenceRegistration Storage, RequestHandle<Input,Receipt> Request,
        EntityDecisionEffect<Review,Input,Receipt,Disposition,bool> Effect) ReviewMapping(
        NpgsqlDataSource database, string table, bool corrupt = false)
    {
        var jobs = new DomainModelBuilder().Entity<Review>("studio/review");
        var mappings = PostgresPersistenceBindings.Define(new("studio"), b =>
            b.Entity(jobs, PostgresEntityRepositoryMapping.For(jobs).Table("public", table)
                .Identity(j => j.Id, "id").Partition(j => j.Tenant, "tenant").Column(j => j.Key, "key")
                .Column(j => j.State, "state").Column(j => j.Reference, "reference").Build()));
        var storage = mappings.Bind(database, "studio");
        var complete = jobs.Transition<Disposition, bool>(new("studio/complete"), new("1"), t => t
            .Requires((j, _) => j.State == DecisionState.Pending, (_, _) => false)
            .Set(new("save-state"), j => j.State, (_, result) => result.State)
            .Set(new("save-result"), j => j.Reference, (_, result) => result.Reference).Return(true));
        var request = new Exports().Render.Failure<Refusal>("refused");
        var effect = jobs.DecisionEffect(request, key: j => j.Key, input: j => new Input(j.Id),
            record: complete, retained: j => new Disposition(j.State, corrupt ? "wrong" : j.Reference));
        return (jobs, storage, request, effect);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task FallbackCommitsUnderTheClaimFenceAndResumesAfterReplacement()
    {
        var connection = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!;
        await using var database = NpgsqlDataSource.Create(connection);
        var table = $"review_{Guid.NewGuid():N}";
        var (jobs, storage, request, effect) = ReviewMapping(database, table);
        async Task Sql(string text)
        {
            await using var command = database.CreateCommand(text);
            await command.ExecuteNonQueryAsync();
        }
        var calls = new List<string>();
        using var first = Client(async (_, _) =>
        {
            calls.Add("first");
            if (calls.Count == 1)
                await Sql($"UPDATE {table} SET next_attempt = now() WHERE tenant = 'one'");
            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                { Content = JsonContent.Create(new Refusal("declined")) };
        });
        using var second = Client((message, _) =>
        {
            calls.Add("second/" + message.Method);
            return Task.FromResult(calls.Count == 3 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Accepted("winner"));
        });
        IdempotentJsonRequest<Input,ProviderDecision<Receipt,Refusal>> Bind(HttpClient client) =>
            request.BindIdempotentJson<Refusal>(client, "review", "lookup", "refused", HttpStatusCode.UnprocessableEntity);
        PostgresDeliveryWorker Worker() => storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
            routes.Bind(effect, new RequestProviderFallback<Input,Receipt,Refusal>(
                new(("first","v1",Bind(first)),("second","v1",Bind(second))), (_, reason) => reason.Code == "declined"),
                win => new Disposition(DecisionState.Accepted, win.Receipt.Reference),
                _ => new Disposition(DecisionState.Refused, "")));
        try
        {
            await Sql($"""
                CREATE TABLE {table}(id text, tenant text, key text NOT NULL, state text NOT NULL,
                    reference text NOT NULL, observation_version bigint NOT NULL, next_attempt timestamptz NOT NULL DEFAULT now(),
                    delivery_key text, delivery_attempts integer NOT NULL DEFAULT 0, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('a','one','route2:first/v1,second/v1:k','Pending','',7);
                """);
            using (var worker = Worker())
            {
                await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => worker.ValidateSchemaAsync());
                await Sql($"ALTER TABLE {table} ADD COLUMN delivery_fallback text");
                Assert.Equal(1, (await worker.RunBatchAsync()).Superseded);
                Assert.False((await worker.InspectAsync("a"))!.HasFallbackCheckpoint);
                var progress = await worker.RunBatchAsync();
                Assert.Equal(1, progress.Advanced);
                Assert.Equal(1, progress.Claimed);
                Assert.Equal(0, progress.Recorded);
                Assert.Equal(["first", "first"], calls);
                Assert.Equal(1, (await worker.RunBatchAsync()).Deferred);
            }
            using var replacement = Worker();
            Assert.True((await replacement.InspectAsync("a"))!.HasFallbackCheckpoint);
            await Sql($"UPDATE {table} SET next_attempt = now()");
            Assert.Equal(1, (await replacement.RunBatchAsync()).Recorded);
            Assert.Equal(["first", "first", "second/GET", "second/GET"], calls);
            Assert.Equal(new PostgresDeliveryState(0, false, false, false, null), await replacement.InspectAsync("a"));
            await using var query = database.CreateCommand($"SELECT state || '/' || reference || '/' || observation_version FROM {table}");
            Assert.Equal("Accepted/winner/8", await query.ExecuteScalarAsync());
            await Sql($"INSERT INTO {table} (id, tenant, key, state, reference, observation_version, delivery_fallback) VALUES ('b','one','route2:first/v1,second/v1:x','Pending','',1,'broken')");
            Assert.Equal(1, (await replacement.RunBatchAsync()).Parked);
            Assert.Equal(4, calls.Count);
        }
        finally
        {
            await Sql($"DROP TABLE IF EXISTS {table}");
        }
    }

    static async Task CheckDecision(bool refuse, bool corrupt)
    {
        var connection = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!;
        await using var database = NpgsqlDataSource.Create(connection);
        var table = $"review_{Guid.NewGuid():N}";
        var (jobs, storage, request, effect) = ReviewMapping(database, table, corrupt);
        var pending = new Review("a", "one", "k", DecisionState.Pending, "");
        Assert.True(effect.IsPending(ObservationValue.FromObject(pending)));
        Assert.False(effect.Retains(pending, "k", new(DecisionState.Pending, "")));
        Assert.False(effect.Retains(pending with { State = DecisionState.Refused }, "other", new(DecisionState.Refused, "")));
        var methods = new List<HttpMethod>();
        using var client = Client((message, _) =>
        {
            methods.Add(message.Method);
            return Task.FromResult(refuse ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                { Content = JsonContent.Create(new Refusal("declined")) } : Accepted("receipt"));
        });
        var provider = request.BindIdempotentJson<Refusal>(client, "review", "lookup", "refused", HttpStatusCode.UnprocessableEntity);
        using var worker = storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
            routes.Bind(effect, provider, result => result switch
            {
                ProviderDecision<Receipt, Refusal>.Accepted ok => new Disposition(DecisionState.Accepted, ok.Receipt.Reference),
                ProviderDecision<Receipt, Refusal>.Rejected { Reason.Code: "declined" } => new(DecisionState.Refused, ""),
                _ => throw new JsonException()
            }));
        try
        {
            await using var setup = database.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, key text NOT NULL, state text NOT NULL,
                    reference text NOT NULL, observation_version bigint NOT NULL, next_attempt timestamptz NOT NULL DEFAULT now(),
                    delivery_key text, delivery_attempts integer NOT NULL DEFAULT 0, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('a','one','k','Pending','',7);
                """);
            await setup.ExecuteNonQueryAsync();
            var batch = await worker.RunBatchAsync();
            Assert.Equal(corrupt ? 1 : 0, batch.Parked);
            Assert.Equal(corrupt ? 0 : 1, batch.Recorded);
            Assert.Equal(0, await worker.RunOnceAsync());
            Assert.Equal(HttpMethod.Get, Assert.Single(methods));
            await using var query = database.CreateCommand($"SELECT state || '/' || reference || '/' || observation_version FROM {table}");
            Assert.Equal(corrupt ? "Pending//7" : refuse ? "Refused//8" : "Accepted/receipt/8", await query.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = database.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }
    public sealed record Resolution(string Key, string Original, DecisionState State, string Reference);

    static EntityDecisionEffect<Review,Input,Receipt,Resolution,bool> Consume(
        DomainEntity<Review> jobs, RequestHandle<Input,Receipt> request)
    {
        var complete = jobs.Transition<Resolution,bool>(new("studio/consume"), new("1"), t => t
            .Requires((j, d) => j.State == DecisionState.Pending && j.Key == d.Key && j.Reference == d.Original, (_, _) => false)
            .Set(new("save-state"), j => j.State, (_, d) => d.State)
            .Set(new("save-result"), j => j.Reference, (_, d) => d.Reference)
            .Set(j => j.Key, "")
            .Return(true));
        return jobs.DecisionEffect(request, j => j.Key, j => new Input(j.Reference), complete,
            consumed: (j, key, input) => new Resolution(key, input.Source, j.State, j.Reference));
    }

    [Fact]
    public void ConsumptionRequiresClearedKeyAndExactTerminalReadback()
    {
        var effect = Consume(new DomainModelBuilder().Entity<Review>("studio/review"),
            new Exports().Render.Failure<Refusal>("refused"));
        var done = new Review("a", "one", "", DecisionState.Accepted, "done");
        var resolution = new Resolution("k", "old", done.State, done.Reference);
        Assert.True(effect.ConsumesKey);
        Assert.Throws<InvalidOperationException>(() => effect.Retains(done, "k", resolution));
        Assert.True(effect.Retains(done, "k", new("old"), resolution));
        Assert.False(effect.Retains(done, "other", new("old"), resolution));
        Assert.False(effect.Retains(done, "k", new("other"), resolution));
        Assert.False(effect.Retains(done with { Reference = "wrong" }, "k", new("old"), resolution));
        Assert.False(effect.Retains(done with { Key = "k" }, "k", new("old"), resolution));
        Assert.False(effect.Retains(done with { Key = "next" }, "k", new("old"), resolution));
        Assert.False(effect.Retains(done with { State = DecisionState.Pending }, "k", new("old"),
            resolution with { State = DecisionState.Pending }));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ConsumedPostReplaysWithCappedLeaseAndFencesEarlierReplies()
    {
        await using var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = $"consume_{Guid.NewGuid():N}";
        var jobs = new DomainModelBuilder().Entity<Review>("studio/review");
        var storage = PostgresPersistenceBindings.Define(new("studio"), b =>
            b.Entity(jobs, PostgresEntityRepositoryMapping.For(jobs).Table("public", table)
                .Identity(j => j.Id, "id").Partition(j => j.Tenant, "tenant").Column(j => j.Key, "key")
                .Column(j => j.State, "state").Column(j => j.Reference, "reference").Build())).Bind(database, "studio");
        var request = new Exports().Render.Failure<Refusal>("refused");
        var effect = Consume(jobs, request);
        var posts = new List<(string Key, string Source)>();
        using var client = Client(async (message, ct) =>
        {
            var key = message.Headers.GetValues("Idempotency-Key").Single();
            var input = await message.Content!.ReadFromJsonAsync<Input>(ct);
            posts.Add((key, input!.Source));
            if (posts.Count == 1) throw new HttpRequestException("lost after commit");
            if (key == "late")
                await Sql($"UPDATE {table} SET key='next', delivery_key=NULL, observation_version=10, next_attempt=now()");
            return key == "next" ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Accepted("new");
        });
        var provider = request.BindIdempotentPost(client, "render", "refused", HttpStatusCode.UnprocessableEntity, new Refusal("declined"));
        PostgresDeliveryWorker Worker() => storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
            routes.Bind(effect, provider, (key, input, result) => result switch
            {
                ProviderDecision<Receipt,Refusal>.Accepted ok => new Resolution(key, input.Source, DecisionState.Accepted, ok.Receipt.Reference),
                ProviderDecision<Receipt,Refusal>.Rejected => new Resolution(key, input.Source, DecisionState.Refused, input.Source),
                _ => throw new JsonException()
            }), new() { MaximumRetryDelay = TimeSpan.FromSeconds(3) });

        async Task Sql(string sql)
        {
            await using var command = database.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        async Task<object?> Scalar(string sql)
        {
            await using var command = database.CreateCommand(sql);
            return await command.ExecuteScalarAsync();
        }
        try
        {
            await Sql($"""
                CREATE TABLE {table}(id text, tenant text, key text NOT NULL, state text NOT NULL,
                    reference text NOT NULL, observation_version bigint NOT NULL, next_attempt timestamptz NOT NULL DEFAULT now(),
                    delivery_key text, delivery_attempts integer NOT NULL DEFAULT 0, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('a','one','k','Pending','old',7,now(),NULL,10);
                """);
            using (var first = Worker())
                Assert.Equal(1, (await first.RunBatchAsync()).Deferred);
            Assert.Equal(true, await Scalar($"SELECT delivery_key='k' AND next_attempt <= clock_timestamp()+interval '3 seconds' FROM {table}"));
            await Sql($"UPDATE {table} SET next_attempt=now()");
            using var restarted = Worker();
            Assert.Equal(1, (await restarted.RunBatchAsync()).Recorded);
            Assert.Equal(true, await Scalar($"SELECT key='' AND delivery_key IS NULL AND delivery_attempts=0 AND state='Accepted' AND reference='new' AND observation_version=8 FROM {table}"));
            Assert.Equal(0, await restarted.RunOnceAsync());
            await Sql($"UPDATE {table} SET key='late', state='Pending', observation_version=9");
            Assert.Equal(1, (await restarted.RunBatchAsync()).Superseded);
            Assert.Equal(1, (await restarted.RunBatchAsync()).Recorded);
            Assert.Equal(true, await Scalar($"SELECT key='' AND delivery_key IS NULL AND state='Refused' AND reference='new' AND observation_version=11 FROM {table}"));
            Assert.Equal([("k","old"), ("k","old"), ("late","new"), ("next","new")], posts);
        }
        finally
        {
            await Sql($"DROP TABLE IF EXISTS {table}");
        }
    }
}
