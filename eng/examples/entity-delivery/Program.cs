using System.Net;
using System.Net.Http.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

#region Requires
var jobs = new DomainModelBuilder().Entity<Job>("studio/job");
var render = jobs.Transition<Receipt, bool>(new("studio/render"), new("1"), t => t
    .Requires((j, r) => j.Artifact == "" && r.Reference != null && r.Reference != "", (_, _) => false)
    .Set(new("store-artifact"), j => j.Artifact, (_, r) => r.Reference).Return(true));
var publish = jobs.Transition<Receipt, bool>(new("studio/publish"), new("1"), t => t
    .Requires((j, r) => j.Artifact != "" && j.Url == "" && r.Reference != null && r.Reference != "", (_, _) => false)
    .Set(new("store-url"), j => j.Url, (_, r) => r.Reference).Return(true));
#endregion Requires

#region RequestEffect
var api = new Studio();
var rendering = jobs.RequestEffect(api.Render, key: j => j.RenderKey, input: j => new(j.Id),
    record: render, receipt: j => j.Artifact, reference: r => r.Reference);
var publishing = jobs.RequestEffect(api.Publish, key: j => j.PublishKey, input: j => new(j.Artifact),
    record: publish, receipt: j => j.Url, reference: r => r.Reference);
#endregion RequestEffect

await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("STUDIO_DB")
    ?? throw new InvalidOperationException("Set STUDIO_DB to a disposable PostgreSQL database."));
var table = "jobs_" + Guid.NewGuid().ToString("N");
#region PostgresEntityRepositoryMapping
var mapping = PostgresEntityRepositoryMapping.For(jobs).Table("public", table)
    .Identity(j => j.Id, "job_id").Partition(j => j.Tenant, "tenant")
    .Column(j => j.RenderKey, "render_key").Column(j => j.PublishKey, "publish_key")
    .Column(j => j.Artifact, "artifact").Column(j => j.Url, "url").Build();
var storage = PostgresPersistenceBindings.Define(new("exports"), p => p.Entity(jobs, mapping))
    .Bind(db, authority: "studio");
#endregion PostgresEntityRepositoryMapping
var provider = new Provider();
using var client = new HttpClient(provider) { BaseAddress = new("https://studio.invalid/") };
#region DeliverFrom
using var worker = storage.DeliverFrom(jobs, "one", NullLogger.Instance, routes =>
{
    routes.Bind(rendering, api.Render.BindIdempotentJson(client, "render", "renders"));
    routes.Bind(publishing, api.Publish.BindIdempotentJson(client, "publish", "publications"));
}, options: new PostgresDeliveryOptions
{
    // RetryAfter defaults to max(2 s, RequestTimeout + 250 ms). A cap must cover that lease.
    RequestTimeout = TimeSpan.FromSeconds(2)
});
#endregion DeliverFrom

// Demo only. An application admits the job and stable keys in its own transaction.
await Sql($"""
    CREATE TABLE public.{table}(job_id text, tenant text, render_key text NOT NULL, publish_key text NOT NULL,
        artifact text NOT NULL, url text NOT NULL, observation_version bigint NOT NULL,
        next_attempt timestamptz NOT NULL DEFAULT now(), delivery_key text, delivery_attempts integer NOT NULL DEFAULT 0,
        PRIMARY KEY(tenant,job_id));
    INSERT INTO public.{table} VALUES ('clip','one','render-1','publish-1','','',1);
    """);
try
{
    if ((await worker.RunBatchAsync()).Deferred != 1) throw new Exception("Expected a lost render reply.");
    await Sql($"UPDATE public.{table} SET next_attempt=now()"); // Advance the retry for this demo.
    if ((await worker.RunBatchAsync()).Recorded != 1 || (await worker.RunBatchAsync()).Recorded != 1 ||
        (await worker.RunOnceAsync()) != 0 || provider.Posts != 2)
        throw new Exception("Expected recovery then publication.");
    await using var read = db.CreateCommand($"SELECT url FROM public.{table} WHERE artifact='movie'");
    if (await read.ExecuteScalarAsync() is not "https://studio.invalid/movie") throw new Exception("Wrong URL.");
    Console.WriteLine("Recovered render and published with two POSTs.");
}
finally { await Sql($"DROP TABLE public.{table}"); }

async Task Sql(string statement)
{
    await using var cmd = db.CreateCommand(statement);
    await cmd.ExecuteNonQueryAsync();
}

sealed record Job(string Id, string Tenant, string RenderKey, string PublishKey, string Artifact, string Url);
sealed record Input(string Source);
sealed record Receipt(string Reference);

sealed class Studio : IntegrationModel<Input>
{
    public RequestHandle<Input, Receipt> Render { get; }
    public RequestHandle<Input, Receipt> Publish { get; }

    public Studio() : base("studio", "1")
    {
        Render = Request<Input>("render").Result<Receipt>("rendered")
            .Recovery(Recovery("render-key").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
        Publish = Request<Input>("publish").Result<Receipt>("published")
            .Recovery(Recovery("publish-key").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
    }
}

sealed class Provider : HttpMessageHandler
{
    readonly Dictionary<string, Receipt> results = new();
    public int Posts { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Get)
            return results.TryGetValue(path, out var prior) ? Ok(prior) : new(HttpStatusCode.NotFound);
        Posts++;
        var key = request.Headers.GetValues("Idempotency-Key").Single();
        var input = await request.Content!.ReadFromJsonAsync<Input>(ct);
        if ((path, key, input?.Source) == ("/render", "render-1", "clip"))
        {
            if (results.TryAdd("/renders/render-1", new("movie")))
                throw new HttpRequestException("Reply lost after commit.");
            return Ok(results["/renders/render-1"]);
        }
        if ((path, key, input?.Source) != ("/publish", "publish-1", "movie")) throw new Exception("Wrong request.");
        results.TryAdd("/publications/publish-1", new("https://studio.invalid/movie"));
        return Ok(results["/publications/publish-1"]);
    }

    static HttpResponseMessage Ok(Receipt receipt) => new(HttpStatusCode.OK) { Content = JsonContent.Create(receipt) };
}
