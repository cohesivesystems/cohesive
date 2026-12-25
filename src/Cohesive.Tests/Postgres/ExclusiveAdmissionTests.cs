using System.Net;
using System.Net.Http.Json;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Integrations.Authoring;
using Cohesive.Transitions.Authoring;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

public sealed partial class AtomicPublicationTests
{
    sealed class FinishGate : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get) return new(HttpStatusCode.NotFound);
            if (request.RequestUri!.AbsolutePath == "/finish")
            {
                Waiting.TrySetResult();
                await Resume.Task.WaitAsync(ct);
            }
            return new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(request.RequestUri.AbsolutePath == "/hold" ? "ticket" : "ok")
            };
        }
    }

    [Fact]
    public void ExclusiveAdmissionRequiresTheExactSourceAndOneReleaseRule()
    {
        using var client = new HttpClient(new FinishGate()) { BaseAddress = new("https://example.test/") };
        var actions = new Reactions(client);
        var reaction = Change.Subscribe("workflow").StartDurable(new React(actions), actions.Requests,
            "route", (_, _, setting, _) => ValueTask.FromResult(setting));
        var required = reaction.RequireExclusiveAdmission("done");
        Assert.Null(reaction.ExclusiveReleaseResult);
        Assert.NotNull(required.ExclusiveReleaseResult);
        Assert.Throws<InvalidOperationException>(() => required.RequireExclusiveAdmission("other"));
        Assert.Throws<ArgumentNullException>(() => reaction.RequireExclusiveAdmission(null!));
        var other = Reserve.WhenChanged(s => s.Units, Stocks.Event<StockChanged>(new("unrelated"), new("1")),
            (a, b) => new StockChanged(a.Units, b.Units));
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("shop"),
            b => b.PublishChanges(Stocks, other, "local", required)));
        Assert.Throws<ArgumentException>(() => PostgresPersistenceBindings.Define(new("shop"),
            b => b.PublishChanges(Stocks, Change, "local", reaction)));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ExclusiveAdmissionReleasesOnlyAfterMatchingSuccess() => ExerciseAdmission(false);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ExclusiveAdmissionLateCompletionCannotClearSuccessor() => ExerciseAdmission(true);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ExclusiveAdmissionRetainsUnmatchedTerminal() => ExerciseAdmission(false, releaseOn: "other");

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ReactionRollsBackMissingRouteAndReleasesOnlyMatchingSuccess() =>
        ExerciseAdmission(false, routed: true);

    static async Task ExerciseAdmission(bool superseded, string releaseOn = "done", bool routed = false)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var context = OperationContext.Create(cancellationToken: ct);
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "exclusive_" + Guid.NewGuid().ToString("N");
        var subject = Guid.NewGuid().ToString("N");
        async Task<object?> Sql(string sql)
        {
            await using var cmd = db.CreateCommand(sql);
            return await cmd.ExecuteScalarAsync(ct);
        }
        await Sql($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.stock(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
            INSERT INTO {schema}.stock VALUES ('{subject}','local',4,0);
            """);
        try
        {
            var handler = new FinishGate();
            using var client = new HttpClient(handler) { BaseAddress = new("https://example.test/") };
            var actions = new Reactions(client);
            var change = Stocks.Transition<Stock, bool>(new("shop/change"), new("1"),
                t => t.Set(s => s.Units, (_, input) => input.Units).Return(true))
                .WhenChanged(s => s.Units, Change.Event, (a, b) => new StockChanged(a.Units, b.Units));
            var source = change.Subscribe("workflow");
            var reaction = routed
                ? source.StartDurable(new React(actions), actions.Requests,
                    admission: Routes(new Dispatch(4, 3, "route"), new Dispatch(3, 2, "next")),
                    input: (_, _, route) => route.Address)
                : source.StartDurable(new React(actions), actions.Requests,
                    "route", (_, _, setting, _) => ValueTask.FromResult(setting)).RequireExclusiveAdmission(releaseOn);
            var storage = await PostgresPersistenceBindings.Define(new("shop"), b =>
            {
                b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table(schema, "stock")
                    .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
                b.PublishChanges(Stocks, change, "local", reaction, routed ? null : fact => fact.After > 0,
                    PostgresSchemaInitialization.CreateIfMissing);
            }).BindAsync(db, "shop");
            var store = storage.Publications(change);
            var different = change.Subscribe("other").StartDurable(new React(actions), actions.Requests,
                "route", (_, _, setting, _) => ValueTask.FromResult(setting)).RequireExclusiveAdmission("done");
            await using var unbound = new ServiceCollection().AddPostgresDurableProcessSubscription(different, _ => store)
                .BuildServiceProvider();
            Assert.Throws<InvalidOperationException>(() => unbound.GetRequiredService<IHostedService>());
            var command = storage.PrepareAtomic(change.Transition, input => input.Id, new("shop", "local"),
                (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5));
            await using var host = new ServiceCollection().AddPostgresDurableProcessSubscription(reaction, _ => store)
                .BuildServiceProvider();
            var worker = host.GetRequiredService<IHostedService>();
            await worker.StartAsync(ct);
            try
            {
                Assert.True((await command.ExecuteAsync(context, new("missing", "local", 3))).IsSubjectMissing);
                Assert.True((await command.ExecuteAsync(context, new(subject, "local", 0))).IsAdmissionRejected);
                Assert.Equal(4, await Sql($"SELECT units FROM {schema}.stock"));
                Assert.True((await command.ExecuteAsync(context, new(subject, "local", 3))).RequireResult());
                await handler.Waiting.Task.WaitAsync(ct);
                Assert.True((await command.ExecuteAsync(context, new(subject, "local", 3))).RequireResult());
                Assert.True((await command.ExecuteAsync(context, new(subject, "local", 2))).IsAdmissionRejected);
                Assert.Equal(3, await Sql($"SELECT units FROM {schema}.stock"));
                var claim = $"cohesive.subscription_process_claims WHERE subject='{subject}'";
                var original = Assert.IsType<string>(await Sql($"SELECT emission FROM {claim}"));
                if (superseded)
                    Assert.Equal("next", await Sql($"UPDATE cohesive.subscription_process_claims SET emission='next' WHERE subject='{subject}' RETURNING emission"));
                handler.Resume.TrySetResult();
                // Cursor advancement witnesses completion of the release attempt.
                var table = await Sql($"SELECT tablename FROM pg_tables WHERE schemaname='{schema}' AND tablename LIKE '%_delivery'");
                while (await Sql($"SELECT through FROM {schema}.\"{table}\" WHERE subject='{subject}'") is null)
                    await Task.Delay(20, ct);
                var retained = superseded ? "next" : releaseOn == "done" ? null : original;
                Assert.Equal(retained, await Sql($"SELECT emission FROM {claim}"));
                var next = await command.ExecuteAsync(context, new(subject, "local", 2));
                Assert.Equal(retained is not null, next.IsAdmissionRejected);
                if (retained is null) Assert.True(next.RequireResult());
            }
            finally { await worker.StopAsync(ct); }
        }
        finally
        {
            await Sql($"DROP SCHEMA {schema} CASCADE");
        }
    }
}
