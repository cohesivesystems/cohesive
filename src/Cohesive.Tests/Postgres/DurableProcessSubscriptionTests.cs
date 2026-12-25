using System.Net;
using System.Net.Http.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Execution;
using Cohesive.Integrations.Authoring;
using Cohesive.Processes.Authoring;
using Cohesive.Transitions.Authoring;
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

    internal Reactions(HttpClient client, bool compact = false) : base("reactions", "1")
    {
        if (compact)
        {
            var api = DurableJson<string, string, string>(client, "receipts", (_, response) => response,
                result => result == "no", TimeSpan.FromDays(1), TimeSpan.FromSeconds(1), failure: "declined");
            Hold = api.Operation("hold", result => result == "ticket");
            Undo = api.Operation("undo", result => result == "ok");
            Finish = api.Operation("finish", result => result == "ok");
            Requests = api.Bind();
            return;
        }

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
        var scope = process.Scope("change", actions.Requests.Bindings, "manual").CompensateOnFailure()
            .CompensateOnCancellation("cancelled");
        var ticket = await scope.Effect(actions.Hold, input, compensate: actions.Undo, onRefused: "declined", id: new("hold"));
        await scope.Finish(actions.Finish, ticket, onRefused: "compensated", id: new("finish"));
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
    sealed class Endpoint(bool interruptUndo = false) : HttpMessageHandler
    {
        internal readonly List<(string Key, string Input)> Calls = [];
        internal readonly TaskCompletionSource<string> Held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Undone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly Dictionary<string, string> receipts = new(StringComparer.Ordinal);
        internal bool RecoveredUndo { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                var lookup = Uri.UnescapeDataString(request.RequestUri!.Segments.Last());
                if (!receipts.TryGetValue(lookup, out var receipt)) return new(HttpStatusCode.NotFound);
                if (lookup.EndsWith("-undo", StringComparison.Ordinal)) RecoveredUndo = true;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(receipt) };
            }
            var key = request.Headers.GetValues("Idempotency-Key").Single();
            Calls.Add((key, (await request.Content!.ReadFromJsonAsync<string>(ct))!));
            // Lookup must report every committed disposition, including refusals and corrections.
            var path = request.RequestUri!.AbsolutePath;
            var result = path switch
            {
                "/hold" => "ticket",
                "/finish" => "no",
                "/undo" => "ok",
                _ => throw new InvalidOperationException("Unexpected provider operation.")
            };
            receipts.TryAdd(key, result);
            if (path == "/hold")
            {
                Held.TrySetResult(key);
                await Task.Delay(Timeout.Infinite, ct);
            }
            if (interruptUndo && path == "/undo" && Undone.TrySetResult())
                await Task.Delay(Timeout.Infinite, ct);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(receipts[key]) };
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

    sealed class TestGateway : IntegrationModel<string>
    {
        internal TestGateway() : base("adjustments", "1") { }

        internal DurableJsonRequests<string, string, string> Json(HttpClient client, string lookup = "lookup") =>
            DurableJson<string, string, string>(client, lookup, (_, r) => r, r => r == "no", TimeSpan.FromDays(1));
    }

    [Fact]
    public void DurableProcessSubscriptionValidatesPathsAndFreezesTheWholeGateway()
    {
        using var client = new HttpClient(new Endpoint()) { BaseAddress = new("https://example.test/") };
        var model = new TestGateway();
        Assert.Throws<ArgumentException>(() => model.Json(client, "https://invalid.test/"));
        var api = model.Json(client);
        Assert.Throws<InvalidOperationException>(() => api.Bind());
        Assert.Throws<ArgumentException>(() => api.Operation("adjust", _ => true, "adjust?override=1"));
        api.Operation("adjust", _ => true, "v2/adjust");
        Assert.Throws<ArgumentException>(() => api.Operation("adjust", _ => true));
        Assert.Same(api.Bind(), api.Bind());
        Assert.Throws<InvalidOperationException>(() => api.Operation("late", _ => true));
        Assert.Single(model.RequestContracts);
    }

    [Fact]
    public void DurableProcessSubscriptionShorthandPreservesContractsAndPlan()
    {
        using var client = new HttpClient(new Endpoint()) { BaseAddress = new("https://example.test/") };
        var original = new Reactions(client);
        var compact = new Reactions(client, compact: true);
        Assert.Equal(original.RequestContracts.ToArray(), compact.RequestContracts.ToArray());
        ExecutionDefinitionReference Plan(Reactions model) => Change.Subscribe("workflow")
            .StartDurable(new React(model), model.Requests, "old", (_, _, r, _) => ValueTask.FromResult(r))
            .Plan.DefinitionReference;
        Assert.Equal(Plan(original), Plan(compact));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task DurableProcessSubscriptionResumesAndCompensatesFromOriginalReceipt() =>
        VerifyReplacement(requiredEntity: false);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task DurableProcessSubscriptionWaitsForSamePartitionThenReusesPersistedInput() =>
        VerifyReplacement(requiredEntity: true);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task DurableProcessSubscriptionWithdrawsOnlyTheObservedRequest() =>
        VerifyReplacement(requiredEntity: false, withdraw: true);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task DurableProcessSubscriptionReconcilesLostCompensationReply() =>
        VerifyReplacement(requiredEntity: false, interruptUndo: true);

    async Task VerifyReplacement(bool requiredEntity, bool withdraw = false, bool interruptUndo = false)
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
            var endpoint = new Endpoint(interruptUndo);
            using var client = new HttpClient(endpoint) { BaseAddress = new("https://example.test/") };
            if (requiredEntity)
            {
                var actions = new Reactions(client, compact: true);
                var foreign = new DomainModelBuilder().Entity<AtomicOrder.Order>("shop/order");
                var invalid = Change.Subscribe("unmapped").StartDurable(new React(actions), actions.Requests,
                    "old", foreign, _ => "one", (_, _, _, setting) => setting);
                Assert.Equal(foreign.Definition.StateShape.QualifiedId, invalid.RequiredEntity);
                await using var host = new ServiceCollection().AddPostgresDurableProcessSubscription(invalid, _ => store)
                    .BuildServiceProvider();
                var error = Assert.Throws<InvalidOperationException>(() => host.GetRequiredService<IHostedService>());
                Assert.Contains("exact entity", error.Message);
            }
            var contracts = new Reactions(client);
            var projections = 0;
            var missed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reads = 0;
            async Task Run(string route, Func<PostgresProcessMonitor<string, string>, Task> work)
            {
                var actions = new Reactions(client, compact: requiredEntity);
                var source = Change.Subscribe("workflow");
                var target = new React(actions);
                var reaction = requiredEntity
                    ? source.StartDurable(target, actions.Requests, route, AtomicOrder.Orders,
                        fact =>
                        {
                            if (Interlocked.Increment(ref reads) == 2) missed.TrySetResult();
                            return "target-" + fact.After;
                        }, (_, _, order, setting) =>
                        {
                            Interlocked.Increment(ref projections);
                            return order.Tenant == "local" && order.Reserved ? setting : "wrong";
                        })
                    : source.StartDurable(target, actions.Requests, route, (_, _, setting, _) =>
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
            if (requiredEntity)
                await Sql($"INSERT INTO {schema}.orders VALUES ('target-3','other',false,0)");
            await Run("old", async monitor =>
            {
                Assert.Null(await monitor.ReadAsync(context, "sku"));
                Assert.True((await producer.ExecuteAsync(context, "one")).RequireResult());
                if (requiredEntity)
                {
                    // Two key evaluations establish a completed miss without a timing assumption.
                    await missed.Task.WaitAsync(ct);
                    Assert.Empty(endpoint.Calls);
                    Assert.Null(await monitor.ReadAsync(context, "sku"));
                    await Sql($"INSERT INTO {schema}.orders VALUES ('target-3','local',true,0)");
                }
                await endpoint.Held.Task.WaitAsync(ct);
                var pending = (await monitor.ReadAsync(context, "sku"))!;
                Assert.NotNull(pending.Pending);
                if (withdraw)
                {
                    var id = pending.Emission.Value;
                    Task<ReactionCancellation> Cancel(string subject, string emission, ActionProtocol step) =>
                        monitor.CancelIfPendingAsync(context, subject, emission, step.Request, "alice", "console");
                    Assert.Equal(ReactionCancellation.Missing, await Cancel("other", id, contracts.Hold));
                    Assert.Equal(ReactionCancellation.Conflict, await Cancel("sku", "stale", contracts.Hold));
                    Assert.Equal(ReactionCancellation.Conflict, await Cancel("sku", id, contracts.Finish));
                    Assert.False((await monitor.ReadAsync(context, "sku"))!.Cancelling);
                    // Racing withdrawals all address the same exact pending request.
                    var replies = await Task.WhenAll(Enumerable.Range(0, 6)
                        .Select(_ => Cancel("sku", id, contracts.Hold)));
                    Assert.All(replies, reply => Assert.Equal(ReactionCancellation.Pending, reply));
                    Assert.True((await monitor.ReadAsync(context, "sku"))!.Cancelling);
                    Assert.Equal(ReactionCancellation.Pending, await Cancel("sku", id, contracts.Hold));
                }
            });
            if (requiredEntity)
                await Sql($"DELETE FROM {schema}.orders WHERE id='target-3' AND tenant='local'");
            var initialReads = reads;
            // Stop after the compensation commits but before its reply reaches the worker.
            if (interruptUndo)
                await Run("replacement", _ => endpoint.Undone.Task.WaitAsync(ct));
            await Run("new", async monitor =>
            {
                var status = await monitor.ReadAsync(context, "sku");
                while (status!.Terminal == ExecutionTerminalOutcomeKind.None)
                {
                    await Task.Delay(50, ct);
                    status = await monitor.ReadAsync(context, "sku");
                }
                Assert.Equal("old", status.Input);
                if (withdraw)
                {
                    Assert.Equal(ExecutionTerminalOutcomeKind.Cancelled, status.Terminal);
                    Assert.False(status.Cancelling);
                    var id = status.Emission.Value;
                    Assert.Equal(ReactionCancellation.Cancelled, await monitor.CancelIfPendingAsync(
                        context, "sku", id, contracts.Hold.Request, "alice", "console"));
                    Assert.Equal([(id + "-hold", "old"), (id + "-undo", "ticket")], endpoint.Calls);
                    return;
                }
                Assert.Equal("compensated", status.Result);
                if (interruptUndo) Assert.True(endpoint.RecoveredUndo);
                Assert.Equal(1, projections);
                Assert.Equal(initialReads, reads);
                var key = status.Emission.Value;
                Assert.Equal([(key + "-hold", "old"), (key + "-finish", "ticket"), (key + "-undo", "ticket")], endpoint.Calls);
            });
        }
        finally { await Sql($"DROP SCHEMA {schema} CASCADE"); }
    }
}
