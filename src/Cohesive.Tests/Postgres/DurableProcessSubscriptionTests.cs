using System.Net;
using System.Net.Http.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Processes.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using ActionProtocol = Cohesive.Execution.RequestProtocol<string, Cohesive.Execution.RequestProtocolOutcome<string>>;

namespace Cohesive.Tests.Postgres;

internal sealed class Reactions : IntegrationModel<string>
{
    internal DurableProcessRequests Requests { get; } = new();
    internal ActionProtocol Hold { get; }
    internal ActionProtocol Undo { get; }
    internal ActionProtocol Finish { get; }

    internal Reactions(HttpClient client) : base("reactions", "1")
    {
        var hold = Declare("hold");
        var undo = Declare("undo");
        var finish = Declare("finish");
        Hold = Bind(hold, "hold");
        Undo = Bind(undo, "undo");
        Finish = Bind(finish, "finish");

        RequestHandle<string, string> Declare(string name) =>
            Request<string>(name).Result<string>("receipt").Failure<string>("declined")
                .Recovery(Recovery(name + "-key").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                    .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
        ActionProtocol Bind(RequestHandle<string, string> action, string path) =>
            Requests.Bind(action, action.BindIdempotentJson(client, path, "receipts"),
                result => result == "no", TimeSpan.FromSeconds(1));
    }
}

[Process("reactions/activate", revision: "1")]
internal sealed partial class React(Reactions actions) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string input)
    {
        var scope = process.Scope("change", actions.Requests.Bindings, "manual").CompensateOnFailure();
        var ticket = await scope.Effect(actions.Hold, input, compensate: actions.Undo, onRefused: "declined", id: new("hold"));
        await scope.Effect(actions.Finish, ticket, onRefused: "compensated", id: new("finish"));
        return "done";
    }
}

[Process("reactions/repeated", revision: "1")]
internal sealed partial class RepeatedReaction(Reactions actions) : ProcessModel<string, string>
{
    protected override async ProcessTask<string> Execute(ProcessContext process, string input)
    {
        var scope = process.Scope("change", actions.Requests.Bindings, "manual").CompensateOnFailure();
        var ticket = await scope.Effect(actions.Hold, input, compensate: actions.Undo, onRefused: "declined", id: new("hold"));
        await scope.Effect(actions.Hold, ticket, onRefused: "compensated", id: new("again"));
        return "done";
    }
}

public sealed partial class AtomicPublicationTests
{
    sealed class Endpoint : HttpMessageHandler
    {
        internal readonly List<(string Key, string Input)> Calls = [];
        internal readonly TaskCompletionSource<string> Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? Committed;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
                return request.RequestUri!.AbsolutePath.EndsWith("/" + Committed, StringComparison.Ordinal) && Committed != null
                    ? new(HttpStatusCode.OK) { Content = JsonContent.Create("ticket") } : new(HttpStatusCode.NotFound);
            var key = request.Headers.GetValues("Idempotency-Key").Single();
            Calls.Add((key, (await request.Content!.ReadFromJsonAsync<string>(ct))!));
            if (request.RequestUri!.AbsolutePath == "/hold")
            {
                Committed = key;
                Held.TrySetResult(key);
                await Task.Delay(Timeout.Infinite, ct);
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(request.RequestUri!.AbsolutePath == "/finish" ? "no" : "ok") };
        }
    }

    [Fact]
    public void DurableProcessSubscriptionRejectsUnboundEffects()
    {
        using var client = new HttpClient(new Endpoint()) { BaseAddress = new("https://example.test/") };
        var actions = new Reactions(client);
        var source = Change.Subscribe("workflow");
        var reaction = source.StartDurable(new React(actions), actions.Requests, "old",
            (_, _, setting, _) => ValueTask.FromResult(setting));
        Assert.NotEmpty(reaction.Plan.Definition.Nodes);
        var repeated = Assert.Throws<ArgumentException>(() => source.StartDurable(
            new RepeatedReaction(actions), actions.Requests, "old", (_, _, setting, _) => ValueTask.FromResult(setting)));
        Assert.Contains("reuse a provider key", repeated.Message);
        Assert.Throws<ArgumentException>(() => source.StartDurable(new React(actions), new DurableProcessRequests(), "old",
            (_, _, setting, _) => ValueTask.FromResult(setting)));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task DurableProcessSubscriptionResumesAndCompensatesFromOriginalReceipt()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var context = OperationContext.Create(cancellationToken: ct);
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "reaction_" + Guid.NewGuid().ToString("N");
        async Task Sql(string sql)
        {
            await using var cmd = db.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await Sql($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.stock(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            CREATE TABLE {schema}.orders(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            INSERT INTO {schema}.stock VALUES ('sku','local',4,0);
            INSERT INTO {schema}.orders VALUES ('one','local',false,0), ('two','local',false,0),
                ('new','local',false,0), ('past','local',false,0);
            """);
        try
        {
            var storage = await Bindings(schema, PostgresSchemaInitialization.CreateIfMissing).BindAsync(db, "shop");
            var store = storage.Publications(Change);
            var producer = Prepare(storage);
            var endpoint = new Endpoint();
            using var client = new HttpClient(endpoint) { BaseAddress = new("https://example.test/") };
            var projections = 0;
            async Task Run(string route, Func<PostgresProcessMonitor<string, string>, Task> work)
            {
                var actions = new Reactions(client);
                var reaction = Change.Subscribe("workflow").StartDurable(new React(actions), actions.Requests,
                    route, (_, _, setting, _) =>
                    {
                        Interlocked.Increment(ref projections);
                        return ValueTask.FromResult(setting);
                    });
                await using var host = new ServiceCollection().AddPostgresDurableProcessSubscription(reaction, _ => store)
                    .BuildServiceProvider();
                var worker = host.GetRequiredService<IHostedService>();
                await worker.StartAsync(ct);
                try { await work(host.GetRequiredKeyedService<PostgresProcessMonitor<string, string>>("workflow")); }
                finally { await worker.StopAsync(ct); }
            }
            await Run("old", async monitor =>
            {
                Assert.Null(await monitor.ReadAsync(context, "sku"));
                Assert.True((await producer.ExecuteAsync(context, "one")).RequireResult());
                await endpoint.Held.Task.WaitAsync(ct);
                Assert.NotNull((await monitor.ReadAsync(context, "sku"))!.Pending);
            });
            await Run("new", async monitor =>
            {
                var status = await monitor.ReadAsync(context, "sku");
                while (status!.Terminal == ExecutionTerminalOutcomeKind.None)
                {
                    await Task.Delay(50, ct);
                    status = await monitor.ReadAsync(context, "sku");
                }
                Assert.Equal("old", status.Input);
                Assert.Equal("compensated", status.Result);
                Assert.Equal(1, projections);
                var key = status.Emission.Value;
                Assert.Equal([(key + "-hold", "old"), (key + "-finish", "ticket"), (key + "-undo", "ticket")], endpoint.Calls);
            });
        }
        finally { await Sql($"DROP SCHEMA {schema} CASCADE"); }
    }
}
