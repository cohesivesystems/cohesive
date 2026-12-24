using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.AspNet;
using Cohesive.Adapters.AspNet.Entities;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Storage;
using Cohesive.Prelude;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;
using Cohesive.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresWebhookTests
{
    public record Meter(string Id, string Tenant, int Reading);
    public record Change(string Key, int Delta);
    public record Recorded(int Start, int Delta);
    [JsonConverter(typeof(JsonStringEnumConverter<Code>))]
    public enum Code { Applied, Invalid, Limit }

    readonly DomainEntity<Meter> meters = new DomainModelBuilder().Version("1").Entity<Meter>("meters");
    readonly EntityEvent<Meter, Recorded> recorded;
    readonly EntityCommand<Meter, Change, Code> change;

    public PostgresWebhookTests()
    {
        recorded = meters.Event<Recorded>();
        var unrelated = meters.Event<Recorded>(new("other"), new("1"));
        change = meters.Command<Change, Code>(t => t
            .Requires((_, c) => c.Delta > 0, (_, _) => Code.Invalid)
            .Requires((_, c) => c.Delta < 10, (_, _) => Code.Limit)
            .Set(m => m.Reading, (m, c) => m.Reading + c.Delta)
            .Emit(unrelated.Contract, (m, c) => new Recorded(m.Reading, c.Delta))
            .Emit(recorded.Contract, (m, c) => new Recorded(m.Reading, c.Delta))
            .Return(Code.Applied));
    }

    [Fact]
    public void BodylessCommandUsesTheParameterlessTransitionContract()
    {
        void Reset(TransitionBuilder<Meter, Unit, Code> steps) =>
            steps.Set(m => m.Reading, 0).Return(Code.Applied);
        var command = meters.Command<Code>(Reset, id: "meters/reset", revision: "2");
        var transition = meters.Transition<Code>(new("meters/reset"), new("2"), Reset);
        var explicitUnit = meters.Command<Unit, Code>(Reset, id: "meters/reset", revision: "2");
        Assert.Equal(transition.Reference, command.Transition.Reference);
        Assert.Equal(transition.Reference, explicitUnit.Transition.Reference);
        Assert.Throws<ArgumentNullException>(() => meters.Command<Unit, Code>(Reset));
        Assert.True(command.Transition.Compile().IsSuccessful);
        Assert.Throws<ArgumentException>(() => meters.Command<Code>(Reset, id: " "));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task BodylessPostSharesReceiptsWithDirectExecutionAndNeverReemitsOnReplay() =>
        WithStore(async (db, schema, store) =>
        {
            var reset = meters.Command<Code>(t => t
                .Requires((m, _) => m.Reading > 0, (_, _) => Code.Limit)
                .Set(m => m.Reading, 0)
                .Emit(recorded.Contract, (m, _) => new Recorded(m.Reading, 0))
                .Return(Code.Applied), id: "meters/reset");
            Assert.True(reset.Emits(recorded));
            var allowed = true;
            OperationContext? authorized = null;
            OperationContext? request = null;
            var command = new PreparedEntityCommand<Meter, Unit, Code>(reset, store.Repository, new("lab", "one"),
                (context, _) =>
                {
                    authorized = context;
                    return ValueTask.FromResult(allowed);
                });
            var builder = WebApplication.CreateBuilder();
            builder.Services.AddRequestOperationContext();
            await using var app = builder.Build();
            app.UseRequestOperationContext();
            app.Use((http, next) =>
            {
                request = http.RequestServices.GetRequiredService<OperationContext>();
                return next(http);
            });
            app.Urls.Add("http://127.0.0.1:0");
            app.MapCommand("/{id}/reset", command, http => http.Request.Headers["Idempotency-Key"].ToString(),
                (meter, _) => Results.Ok(meter), (id, code) => Results.Conflict($"{id}/{code}"), retryConflicts: 2);
            app.MapCommand(command, _ => "third", (m, _) => Results.Ok(m), "lab",
                r => r.NotRejected(Code.Applied).NotRejected(Code.Invalid).Conflict(Code.Limit, "Empty", "Already reset"),
                pattern: "/{id}/clear");
            await app.StartAsync();
            var endpoints = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).ToArray();
            Assert.Equal(2, endpoints.Length);
            Assert.All(endpoints, endpoint => Assert.Null(endpoint.Metadata.GetMetadata<IAcceptsMetadata>()));
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/a/reset", null)).StatusCode);
            client.DefaultRequestHeaders.Add("Idempotency-Key", "first");
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/missing/reset", null)).StatusCode);
            var first = await client.PostAsync("/a/reset", null);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Equal(0, (await first.Content.ReadFromJsonAsync<Meter>())!.Reading);
            Assert.NotNull(request);
            Assert.Same(request, authorized);
            var replay = await command.ExecuteAsync("a", "first", OperationContext.Create());
            Assert.Equal(EntityTransitionOperationDisposition.Replayed, replay.Operation!.Disposition);
            allowed = false;
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/a/reset", null)).StatusCode);
            allowed = true;
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/a/reset", null)).StatusCode);
            client.DefaultRequestHeaders.Clear();
            client.DefaultRequestHeaders.Add("Idempotency-Key", "second");
            var rejected = await client.PostAsync("/a/reset", null);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.Equal("a/Limit", await rejected.Content.ReadFromJsonAsync<string>());
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync("/a/clear", null)).StatusCode);
            await using var count = db.CreateCommand($"SELECT count(*) FROM {schema}.meters_events_emissions");
            Assert.Equal(1L, await count.ExecuteScalarAsync());
        });

    [Fact]
    public void SubscriptionFiltersHaveStablePortableIdentity()
    {
        var source = change.Subscribe("reader", recorded);
        var filtered = source.Where(f => f.Start > 3);
        Assert.Null(source.Filter);
        Assert.Null(source.FilterFingerprint);
        Assert.NotNull(filtered.Filter);
        Assert.NotNull(filtered.FilterFingerprint);
        Assert.Equal(filtered.FilterFingerprint, source.Where(other => other.Start > 3).FilterFingerprint);
        Assert.NotEqual(filtered.FilterFingerprint, source.Where(f => f.Start > 4).FilterFingerprint);
        Assert.NotEqual(filtered.FilterFingerprint, filtered.Where(f => f.Delta == 1).FilterFingerprint);
        Assert.Throws<ArgumentNullException>(() => source.Where(null!));
        Assert.Throws<Cohesive.Authoring.ExpressionAuthoringException>(() => source.Where(f => Arbitrary(f.Start)));
    }

    static bool Arbitrary(int _) => throw new InvalidOperationException("Host code must never execute.");

    [Fact]
    public void ConfiguredEqualityFreezesTheSameFilterAsALiteral()
    {
        var source = change.Subscribe("reader", recorded).After(new("anchor"));
        var configured = 2;
        var filter = source.WhereEquals(e => e.Delta, configured).Where(e => e.Start > 0);
        configured++;
        Assert.Equal(source.StartAfter, filter.StartAfter);
        Assert.Null(source.Filter);
        Assert.Equal(source.Where(e => e.Delta == 2).Where(e => e.Start > 0).FilterFingerprint, filter.FilterFingerprint);
        Assert.NotEqual(source.WhereEquals(e => e.Delta, configured).Where(e => e.Start > 0).FilterFingerprint, filter.FilterFingerprint);
        Assert.Throws<ArgumentNullException>(() => source.WhereEquals<int>(null!, 2));
        Assert.Throws<Cohesive.Authoring.ExpressionAuthoringException>(() => source.WhereEquals(e => Arbitrary(e.Start), true));
        var run = OfflineTransition.Prepare(change.Transition);
        var accepted = run.Execute(new("a", "one", 3), new("key", 2), new("preview"));
        Assert.Equal(2, accepted.Decision.Emissions.Length);
        Assert.Single(accepted.Decision.Emissions, filter.Matches);
        Assert.DoesNotContain(run.Execute(new("a", "one", 3), new("key", 3), new("other")).Decision.Emissions, filter.Matches);
        Assert.Empty(run.Execute(new("a", "one", 3), new("key", 0), new("invalid")).Decision.Emissions);
    }

    public record Routed(string Site);

    [Fact]
    public void ConfiguredStringFilterMatchesEachProposedEmissionIndependently()
    {
        var routed = meters.Event<Routed>();
        var publish = meters.Command<Change, Code>(t => t
            .Emit(routed.Contract, (m, input) => new Routed(m.Tenant))
            .Emit(routed.Contract, (m, input) => new Routed(input.Key))
            .Return(Code.Applied), id: "meters/route");
        var all = publish.Subscribe("sites", routed);
        var site = "east";
        var selected = all.WhereEquals(f => f.Site, site);
        Assert.Equal(all.Where(f => f.Site == "east").FilterFingerprint, selected.FilterFingerprint);
        Assert.Throws<ArgumentNullException>(() => all.WhereEquals(f => f.Site, null!));
        var result = OfflineTransition.Prepare(publish.Transition)
            .Execute(new("a", "East", 1), new("east", 2), new("preview"));
        Assert.Collection(result.Decision.Emissions,
            first => Assert.False(selected.Matches(first)),
            second => Assert.True(selected.Matches(second)));
    }

    [Fact]
    public void OfflineMatchSkipsOtherRevisionsAndRejectsDamagedMatchingFacts()
    {
        var source = change.Subscribe("reader", recorded);
        var run = OfflineTransition.Prepare(change.Transition);
        var emissions = run.Execute(new("a", "one", 3), new("key", 2), new("preview")).Decision.Emissions;
        var fact = Assert.Single(emissions, source.Matches);
        var contract = fact.Contract;
        Assert.Throws<ArgumentNullException>(() => source.Matches(null!));
        Assert.False(source.Matches(new(fact.Node, new(contract.DefinitionId, new("next"), contract.Fingerprint), fact.Payload)));
        var drift = new ExecutionDefinitionReference(contract.DefinitionId, contract.RevisionId, change.Transition.Reference.Fingerprint);
        Assert.Throws<InvalidDataException>(() => source.Matches(new(fact.Node, drift, fact.Payload)));
        Assert.Throws<InvalidDataException>(() => source.Matches(new(fact.Node, contract, PortableValue.Unknown(fact.Payload.Contract))));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task FilterSelectsStoredFactsAndCheckpointsExcludedCommits() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            // Commit all inputs before attaching a subscriber. Only the middle event qualifies.
            var context = OperationContext.Create(cancellationToken: ct);
            await command.ExecuteAsync("a", new("one", 2), "one", context);
            await command.ExecuteAsync("a", new("two", 3), "two", context);
            await command.ExecuteAsync("a", new("three", 1), "three", context);
            var page = await store.Repository.ReadOutbox(context, 0);
            Assert.Equal(3, page.Length);
            var all = change.Subscribe("reader", recorded);
            var selected = all.Where(f => f.Start >= 5).Where(f => f.Delta > 1);
            var facts = page.SelectMany(row => row.Commit.Envelopes).ToArray();
            Assert.Equal(3, facts.Count(e => all.TryRead(e, out _)));
            var middle = all.WhereEquals(e => e.Delta, 3);
            var run = OfflineTransition.Prepare(change.Transition);
            bool Predict(int delta) => run.Execute(new("a", "one", 0), new("key", delta), new("preview"))
                .Decision.Emissions.Any(middle.Matches);
            Assert.Equal(new[] { 2, 3, 1 }.Select(Predict),
                page.Select(row => row.Commit.Envelopes.Any(e => middle.TryRead(e, out _))));
            Assert.Single(facts, e => selected.TryRead(e, out _));
            var delivered = new ConcurrentQueue<Recorded>();
            async Task Read(EntityEventSubscription<Meter, Recorded> subscription)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var worker = store.SubscribeAsync(subscription, (_, fact, _) =>
                {
                    delivered.Enqueue(fact);
                    return Task.FromResult(true);
                }, stop.Token);
                await WaitForCheckpoint(db, schema, "reader", page[^1].Sequence, worker, ct);
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
            }
            await Read(selected);
            Assert.Equal(new Recorded(5, 3), Assert.Single(delivered));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SubscribeAsync(all, (_, _, _) => Task.FromResult(true), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SubscribeAsync(all.Where(f => f.Start < 5), (_, _, _) => Task.FromResult(true), ct));
            await Read(all.Where(x => x.Start >= 5).Where(x => x.Delta > 1));
            Assert.Single(delivered);
        });

    static async Task<List<T>> CollectAsync<T>(IAsyncEnumerable<T> source, CancellationToken ct)
    {
        var result = new List<T>();
        await foreach (var item in source.WithCancellation(ct)) result.Add(item);
        return result;
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task HistoryStopsAtEnumerationBoundaryAcrossPagesAndDoesNotBindAConsumer() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var ct = deadline.Token;
            var context = OperationContext.Create(cancellationToken: ct);
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            var history = store.ReadHistoryAsync(recorded, ct);
            Assert.Empty(await CollectAsync(history, ct));
            for (var i = 0; i < 101; i++)
                await command.ExecuteAsync("a", new($"read-{i}", 1), $"read-{i}", context);

            // The second page must not absorb a new commit while the reader is paused.
            var ids = new List<string>();
            await foreach (var entry in history)
            {
                if (ids.Count == 0)
                    await command.ExecuteAsync("a", new("later", 2), "later", context);
                Assert.Equal(new Recorded(3 + ids.Count, 1), entry.Fact);
                ids.Add(entry.Id.Value);
            }
            Assert.Equal(101, ids.Count);
            Assert.Equal(ids.Count, ids.Distinct().Count());
            var again = await CollectAsync(history, ct);
            Assert.Equal(102, again.Count);
            Assert.Equal(ids, again.Take(101).Select(row => row.Id.Value));
            Assert.Equal(new Recorded(104, 2), again[^1].Fact);
            var filtered = change.Subscribe("unbound", recorded).Where(f => f.Delta == 2).After(again[0].Id);
            Assert.Equal(again[^1], Assert.Single(await CollectAsync(store.ReadHistoryAsync(filtered), ct)));
            await using var count = db.CreateCommand($"""
                SELECT (SELECT count(*) FROM {schema}.meters_subscribers) + (SELECT count(*) FROM {schema}.meters_delivery)
                """);
            Assert.Equal(0L, await count.ExecuteScalarAsync(ct));
        });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task HistoryRespectsScopeBoundaryIntegrityAndCancellation() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            var context = OperationContext.Create(cancellationToken: ct);
            await command.ExecuteAsync("a", new("one", 1), "one", context);
            await command.ExecuteAsync("a", new("two", 2), "two", context);
            var page = await store.Repository.ReadOutbox(context);
            var source = change.Subscribe("read", recorded);
            var unrelated = page[0].Commit.Envelopes[0].Context.EmissionId;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CollectAsync(store.ReadHistoryAsync(source.After(unrelated)), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CollectAsync(store.ReadHistoryAsync(source.After(new("missing"))), ct));
            var other = new DomainModelBuilder().Entity<Meter>("other").Event<Recorded>(recorded.Id, recorded.Revision);
            await Assert.ThrowsAsync<ArgumentException>(() => CollectAsync(store.ReadHistoryAsync(other), ct));
            await using var services = new ServiceCollection().BuildServiceProvider();
            var foreign = await PostgresCommandStore.OpenAsync(meters, services, db, "meters", "other", "one", schema: schema);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CollectAsync(foreign.ReadHistoryAsync(recorded), ct));

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            await using var reader = store.ReadHistoryAsync(recorded).GetAsyncEnumerator(stop.Token);
            Assert.True(await reader.MoveNextAsync());
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.MoveNextAsync().AsTask());

            await using var corrupt = db.CreateCommand($"UPDATE {schema}.meters_events_commits SET content_hash='incorrect'");
            await corrupt.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CollectAsync(store.ReadHistoryAsync(recorded), ct));
        });

    [Fact]
    public void PositionAndFilterComposeInEitherOrder()
    {
        var all = change.Subscribe("reader", recorded);
        var positioned = all.After(new("first")).Where(f => f.Delta > 1);
        var reversed = all.Where(f => f.Delta > 1).After(new("first"));
        Assert.Null(all.StartAfter);
        Assert.Equal("first", positioned.StartAfter?.Value);
        Assert.Equal(positioned.StartAfter, reversed.StartAfter);
        Assert.Equal(positioned.FilterFingerprint, reversed.FilterFingerprint);
        Assert.Throws<ArgumentException>(() => all.After(default));
        Assert.Throws<InvalidOperationException>(() => positioned.After(new("second")));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ExclusiveStartChecksContractBeforeBindingAndPinsTheBoundary() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var context = OperationContext.Create(cancellationToken: ct);
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            await command.ExecuteAsync("a", new("one", 3), "one", context);
            await command.ExecuteAsync("a", new("two", 1), "two", context);
            await command.ExecuteAsync("a", new("three", 4), "three", context);
            var page = await store.Repository.ReadOutbox(context);
            var source = change.Subscribe("from", recorded).Where(f => f.Delta > 2);
            var anchor = page[1].Commit.Envelopes[1].Context.EmissionId;
            var positioned = source.After(anchor);
            // A boundary identifies an event in the source, even when the filter excludes it.
            var delivered = new ConcurrentQueue<string>();
            Task Run(EntityEventSubscription<Meter, Recorded> subscription, CancellationToken token) =>
                store.SubscribeAsync(subscription, (id, _, _) =>
                {
                    delivered.Enqueue(id.Value);
                    return Task.FromResult(true);
                }, token);

            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source.After(new("unknown")), ct));
            var unrelated = page[1].Commit.Envelopes[0].Context.EmissionId;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source.After(unrelated), ct));
            await using var count = db.CreateCommand($"SELECT count(*) FROM {schema}.meters_subscribers");
            Assert.Equal(0L, await count.ExecuteScalarAsync(ct));
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var worker = Run(positioned, stop.Token);
            await WaitForCheckpoint(db, schema, "from", page[2].Sequence, worker, ct);
            // Even a running reader with the same name and advanced checkpoint cannot hide history.
            var retained = await CollectAsync(store.ReadHistoryAsync(positioned), ct);
            Assert.Equal(page[2].Commit.Envelopes[1].Context.EmissionId, Assert.Single(retained).Id);
            Assert.Equal(2, (await CollectAsync(store.ReadHistoryAsync(source), ct)).Count);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
            Assert.Equal(page[2].Commit.Envelopes[1].Context.EmissionId.Value, Assert.Single(delivered));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(source, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Run(source.After(page[0].Commit.Envelopes[1].Context.EmissionId), ct));
        });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task HostedBoundaryRejectsForeignAuthorityAndChangesBeforeStarting() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            var context = OperationContext.Create(cancellationToken: ct);
            await command.ExecuteAsync("a", new("one", 2), "one", context);
            var row = Assert.Single(await store.Repository.ReadOutbox(context));
            var source = change.Subscribe("hosted", recorded);
            var positioned = source.After(row.Commit.Envelopes[1].Context.EmissionId);

            async Task Start(PostgresCommandStore reader, EntityEventSubscription<Meter, Recorded> subscription)
            {
                var hook = subscription.ToWebhook(new Uri("http://127.0.0.1:1/unused"), (_, fact) => fact);
                await using var provider = new ServiceCollection().AddPostgresWebhook(hook, _ => reader).BuildServiceProvider();
                var worker = provider.GetRequiredService<IHostedService>();
                await worker.StartAsync(ct);
                await worker.StopAsync(ct);
            }

            await using var services = new ServiceCollection().BuildServiceProvider();
            var foreign = await PostgresCommandStore.OpenAsync(meters, services, db, "meters", "other", "one", schema: schema);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Start(foreign, positioned));
            await Start(store, positioned);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Start(store, source));
            await Start(store, positioned);
            await using var count = db.CreateCommand($"SELECT count(*) FROM {schema}.meters_delivery WHERE subscriber='hosted'");
            Assert.Equal(0L, await count.ExecuteScalarAsync(ct));
        });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task StartInsideCommitRetriesOnlyTheSuffixAndResumesAtLiveEvents() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var context = OperationContext.Create(cancellationToken: ct);
            var pair = meters.Command<Change, Code>(t => t
                .Set(m => m.Reading, (m, c) => m.Reading + c.Delta)
                .Emit(recorded.Contract, (m, c) => new Recorded(m.Reading, c.Delta))
                .Emit(recorded.Contract, (m, c) => new Recorded(m.Reading, c.Delta + 1))
                .Return(Code.Applied));
            var command = new PreparedEntityCommand<Meter, Change, Code>(pair, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            await command.ExecuteAsync("a", new("one", 2), "one", context);
            var first = Assert.Single(await store.Repository.ReadOutbox(context));
            var anchor = first.Commit.Envelopes[0].Context.EmissionId;
            var suffix = first.Commit.Envelopes[1].Context.EmissionId;
            var source = pair.Subscribe("split", recorded).After(anchor);
            var historical = Assert.Single(await CollectAsync(store.ReadHistoryAsync(source), ct));
            Assert.Equal(suffix, historical.Id);
            Assert.Equal(new Recorded(3, 3), historical.Fact);
            var delivered = new ConcurrentQueue<string>();
            async Task Read(bool live)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var worker = store.SubscribeAsync(source, (id, _, _) =>
                {
                    delivered.Enqueue(id.Value);
                    return Task.FromResult(delivered.Count > 1);
                }, stop.Token);
                var through = first.Sequence;
                if (live)
                {
                    await command.ExecuteAsync("a", new("two", 5), "two", context);
                    through = Assert.Single(await store.Repository.ReadOutbox(context, first.Sequence)).Sequence;
                }
                await WaitForCheckpoint(db, schema, "split", through, worker, ct);
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker);
            }
            await Read(false);
            await Read(true);
            var next = Assert.Single(await store.Repository.ReadOutbox(context, first.Sequence));
            Assert.Equal([suffix.Value, suffix.Value, .. next.Commit.Envelopes.Select(e => e.Context.EmissionId.Value)],
                delivered.ToArray());
        });

    static async Task WaitForCheckpoint(NpgsqlDataSource db, string schema, string name, long expected,
        Task worker, CancellationToken ct)
    {
        await using var through = db.CreateCommand($"SELECT through FROM {schema}.meters_delivery WHERE subscriber=$1 AND subject='a'");
        through.Parameters.AddWithValue(name);
        do
        {
            await Task.Delay(30, ct);
            if (worker.IsCompleted) await worker;
        } while ((long?)await through.ExecuteScalarAsync(ct) != expected);
    }

    [Fact]
    public void ContractAndDuplicateChecksRunBeforeHosting()
    {
        var revision = meters.Event<Recorded>(recorded.Id, new("2"));
        var foreign = new DomainModelBuilder().Entity<Meter>("other").Event<Recorded>(recorded.Id, recorded.Revision);
        Assert.Throws<ArgumentException>(() => change.Subscribe("one", revision));
        Assert.Throws<ArgumentException>(() => change.Subscribe("one", foreign));
        var source = change.Subscribe("one", recorded);
        Assert.Throws<ArgumentException>(() => source.ToWebhook(new Uri("file:///tmp/event"), (_, e) => e));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            source.ToWebhook(new Uri("https://example.org"), (_, e) => e, HttpStatusCode.Found));
        var webhook = source.ToWebhook(new Uri("https://example.org"), (_, e) => e);
        var services = new ServiceCollection().AddPostgresWebhook(webhook, _ => throw new Exception());
        Assert.Throws<ArgumentException>(() => services.AddPostgresWebhook(webhook, _ => throw new Exception()));
    }

    [Fact]
    public async Task AttemptSignsExactBytesWithTheRecipientCredentialAndRetainsIdentity()
    {
        await using var app = WebApplication.Create();
        app.Urls.Add("http://127.0.0.1:0");
        var requests = new ConcurrentQueue<(string Label, string Signature, string Id, byte[] Body)>();
        app.MapPost("/", async (HttpContext ctx) =>
        {
            using var buffer = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer);
            var headers = ctx.Request.Headers;
            requests.Enqueue((headers["X-Webhook-Key-Id"].ToString(), headers["X-Webhook-Signature"].ToString(),
                headers["Idempotency-Key"].ToString(), buffer.ToArray()));
            return Results.NoContent();
        });
        await app.StartAsync();
        int calls = 0;
        var hook = change.Subscribe("one", recorded).ToWebhook(new Uri(app.Urls.Single()), (id, e) =>
        {
            calls++;
            return new { id, e.Delta, text = "café & tea" };
        });
        Assert.Throws<ArgumentNullException>(() => hook.SignWith(null!));
        Assert.Throws<ArgumentException>(() => new WebhookSigningKey("bad\nheader", new byte[32]));
        Assert.Throws<ArgumentException>(() => new WebhookSigningKey("id", new byte[31]));
        var secret = RandomNumberGenerator.GetBytes(32);
        var copy = secret.ToArray();
        var first = hook.SignWith(new("a", secret));
        Array.Clear(secret);
        var next = RandomNumberGenerator.GetBytes(32);
        var rotated = first.SignWith(new("b", next));
        foreach (var sender in new[] { first, rotated, first, hook })
            Assert.True(await sender.DeliverAsync(new("event"), new(1, 2), default));
        Assert.Equal(4, calls);
        var observed = requests.ToArray();
        Assert.Equal(new[] { "a", "b", "a", "" }, observed.Select(r => r.Label));
        foreach (var item in observed)
        {
            Assert.Equal("event", item.Id);
            Assert.Equal(observed[0].Body, item.Body);
            if (item.Label == "")
                Assert.Empty(item.Signature);
            else
            {
                using var verifier = new HMACSHA256(item.Label == "a" ? copy : next);
                Assert.Equal("v1=" + Convert.ToHexStringLower(verifier.ComputeHash(item.Body)), item.Signature);
            }
        }
    }

    [Fact]
    public async Task OnlyDeclaredStatusAcknowledgesAndRedirectsAreNeverFollowed()
    {
        await using var app = WebApplication.Create();
        app.Urls.Add("http://127.0.0.1:0");
        var hits = 0;
        app.MapPost("/redirect", () => Results.Redirect("/receive", preserveMethod: true));
        app.MapPost("/receive", () =>
        {
            Interlocked.Increment(ref hits);
            return Results.Accepted();
        });
        app.MapPost("/slow", async (HttpContext ctx) =>
            await Task.Delay(TimeSpan.FromSeconds(2), ctx.RequestAborted));
        await app.StartAsync();
        var source = change.Subscribe("one", recorded);
        var address = new Uri(app.Urls.Single());
        var redirect = source.ToWebhook(new Uri(address, "redirect"), (_, fact) => fact);
        Assert.False(await redirect.DeliverAsync(new("a"), new(3, 1), default));
        Assert.Equal(0, hits);
        var receive = source.ToWebhook(new Uri(address, "receive"), (_, fact) => fact);
        Assert.False(await receive.DeliverAsync(new("a"), new(3, 1), default));
        var accept = source.ToWebhook(receive.Destination, (_, fact) => fact, HttpStatusCode.Accepted);
        Assert.True(await accept.DeliverAsync(new("a"), new(3, 1), default));
        var slow = source.ToWebhook(new Uri(address, "slow"), (_, fact) => fact, timeout: TimeSpan.FromMilliseconds(100));
        Assert.False(await slow.DeliverAsync(new("a"), new(3, 1), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            slow.DeliverAsync(new("a"), new(3, 1), new CancellationToken(true)));
    }

    [Fact]
    public void PolicyPinsPortableFiltersAndRejectsAmbiguousMembership()
    {
        var address = new Uri("https://example.org/events");
        var a = change.Subscribe("a", recorded).WhereEquals(e => e.Delta, 2).Where(e => e.Start > 0);
        var b = change.Subscribe("b", recorded);
        var policy = new WebhookPolicy<Meter, Recorded>("live", recorded, [(b, address), (a, address)]);
        Assert.Equal(new WebhookPolicy<Meter, Recorded>("live", recorded, [(a, address), (b, address)]).Snapshot,
            policy.Snapshot);
        var hooks = policy.Restore(policy.Snapshot, (_, fact) => fact).ToArray();
        Assert.Equal(a.FilterFingerprint, hooks[0].Subscription.FilterFingerprint);
        Assert.Null(hooks[1].Subscription.Filter);
        Assert.Empty(policy.Recipients(null));
        Assert.Throws<ArgumentException>(() =>
            new WebhookPolicy<Meter, Recorded>("live", recorded, [(a, address), (a, address)]));
        Assert.Throws<ArgumentException>(() =>
            new WebhookPolicy<Meter, Recorded>("live", recorded, [(a.After(new("id")), address)]));
        Assert.Throws<ArgumentException>(() =>
            new WebhookPolicy<Meter, Recorded>("live", recorded, [(a, new Uri(address, "?token=x"))]));
        Assert.Throws<ArgumentException>(() =>
            new WebhookPolicy<Meter, Recorded>("live", meters.Event<Recorded>(new("other"), new("1")), [(a, address)]));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task PolicyRetiresOnlyAfterOriginalRecipientAcknowledgesAcrossRestart() =>
        WithStore(async (db, schema, store) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var context = OperationContext.Create(cancellationToken: ct);
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            var calls = new ConcurrentQueue<(string Path, string Key, int Delta)>();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var app = WebApplication.Create();
            app.Urls.Add("http://127.0.0.1:0");
            app.MapPost("/{path}", async (string path, Recorded body, HttpContext http) =>
            {
                calls.Enqueue((path, http.Request.Headers["Idempotency-Key"].ToString(), body.Delta));
                if (path == "old") await release.Task.WaitAsync(http.RequestAborted);
                return Results.NoContent();
            });
            await app.StartAsync(ct);
            var root = new Uri(app.Urls.Single());
            var target = change.Subscribe("target", recorded);
            var peer = change.Subscribe("peer", recorded);
            var old = new WebhookPolicy<Meter, Recorded>("moves", recorded,
                [(target.WhereEquals(e => e.Delta, 2), new(root, "old")), (peer, new(root, "peer"))]);
            var next = new WebhookPolicy<Meter, Recorded>("moves", recorded,
                [(target.WhereEquals(e => e.Delta, 3), new(root, "new"))]);

            async Task Run(WebhookPolicy<Meter, Recorded> policy, Func<Task> work)
            {
                await using var provider = new ServiceCollection()
                    .AddPostgresWebhookPolicy(policy, _ => store, (_, fact) => fact).BuildServiceProvider();
                var worker = provider.GetRequiredService<IHostedService>();
                await worker.StartAsync(ct);
                try { await work(); }
                finally { await worker.StopAsync(ct); }
            }

            async Task Until(string condition)
            {
                await using var check = db.CreateCommand($"SELECT {condition}");
                while (!Equals(await check.ExecuteScalarAsync(ct), true)) await Task.Delay(15, ct);
            }

            async Task Retired(long revision, long after)
            {
                while (true)
                {
                    var retained = await store.ReadPolicyVersionsAsync("moves", ct);
                    if (retained.Length == 1)
                    {
                        Assert.Equal(new PostgresSubscriptionVersion(revision, after, null), retained[0]);
                        return;
                    }
                    await Task.Delay(15, ct);
                }
            }

            var progress = $"{schema}.meters_delivery";
            await command.ExecuteAsync("a", new("past", 2), "past", context);
            await Run(old, async () =>
            {
                await command.ExecuteAsync("a", new("move", 2), "move", context);
                await Until($"(SELECT count(*) FROM {progress}) = 1");
                while (!calls.Any(c => c.Path == "old")) await Task.Delay(10, ct);
            });
            await Run(next, async () =>
            {
                Assert.Equal(new PostgresSubscriptionVersion[] { new(1, 1, 2), new(2, 2, null) },
                    await store.ReadPolicyVersionsAsync("moves", ct));
                await command.ExecuteAsync("a", new("changed", 3), "changed", context);
                while (calls.Count(c => c.Path == "old") < 2) await Task.Delay(10, ct);
                Assert.DoesNotContain(calls, c => c.Path == "new");
                release.SetResult();
                await Retired(2, 2);
                await Until($"(SELECT max(through) FROM {progress}) = 3");
            });
            await Run(next, () => Retired(2, 2));
            await Run(new("moves", recorded, []), async () =>
            {
                await command.ExecuteAsync("a", new("silent", 3), "silent", context);
                await Retired(3, 3);
            });
            await Run(old, async () =>
            {
                await Retired(4, 4);
                await command.ExecuteAsync("a", new("again", 1), "again", context);
                await Until($"(SELECT min(through) FROM {progress}) = 5");
            });
            Assert.Equal(new[] { 2, 1 }, calls.Where(c => c.Path == "peer").Select(c => c.Delta));
            Assert.Equal(3, Assert.Single(calls, c => c.Path == "new").Delta);
            var original = Assert.Single(calls.Where(c => c.Path == "old").Distinct());
            Assert.Equal(2, original.Delta);
            Assert.Equal(original.Key, calls.Single(c => c.Path == "peer" && c.Delta == 2).Key);
        });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task PolicyActivationWaitsForTheAppendGateAndRejectsCompetingOwnership() =>
        WithStore(async (db, schema, store) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = timeout.Token;
            var policy = new WebhookPolicy<Meter, Recorded>("live", recorded, []);
            await using var provider = new ServiceCollection()
                .AddPostgresWebhookPolicy(policy, _ => store, (_, fact) => fact).BuildServiceProvider();
            var worker = provider.GetRequiredService<IHostedService>();
            await using var writer = await db.OpenConnectionAsync(ct);
            await using var tx = await writer.BeginTransactionAsync(ct);
            await PostgresEntityRepository.LockOutbox(ct, new(schema, "meters_events"), writer, tx);
            var activation = worker.StartAsync(ct);
            await using var waiting = db.CreateCommand("""
                SELECT EXISTS (SELECT FROM pg_stat_activity WHERE $1=ANY(pg_blocking_pids(pid)))
                """);
            waiting.Parameters.AddWithValue(writer.ProcessID);
            while (!Equals(await waiting.ExecuteScalarAsync(ct), true)) await Task.Delay(15, ct);
            Assert.False(activation.IsCompleted);
            await tx.RollbackAsync(ct);
            await activation;
            Assert.Equal(new PostgresSubscriptionVersion(1, 0, null),
                Assert.Single(await store.ReadPolicyVersionsAsync("live", ct)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SubscribeAsync("live", (_, _) => Task.FromResult(true), ct));
            await worker.StopAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.SubscribeAsync("live", (_, _) => Task.FromResult(true), ct));
        });

    async Task WithStore(Func<NpgsqlDataSource, string, PostgresCommandStore, Task> test)
    {
        var schema = "wh_" + Guid.NewGuid().ToString("N");
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
            { ApplicationName = schema };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        await using var services = new ServiceCollection().BuildServiceProvider();
        await using var create = db.CreateCommand($"CREATE SCHEMA {schema}");
        await create.ExecuteNonQueryAsync();
        try
        {
            var store = await PostgresCommandStore.OpenAsync(meters, services, db, "meters", "lab", "one",
                PostgresSchemaInitialization.CreateIfMissing, schema);
            await using var seed = db.CreateCommand($"INSERT INTO {schema}.meters(id,tenant,reading,observation_version) VALUES ('a','one',3,1)");
            await seed.ExecuteNonQueryAsync();
            await test(db, schema, store);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task PublishedReceiptResumesWithStableIdentityAndFiltersOtherEvents() =>
        WithStore(async (db, schema, store) =>
        {
            await using var app = WebApplication.Create();
            app.Urls.Add("http://127.0.0.1:0");
            var permitted = true;
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(permitted));
            app.MapCommand(command, c => c.Key, (meter, _) => Results.Ok(meter), "lab",
                errors => errors.InvalidInput(Code.Invalid, "Invalid", "Positive only")
                    .Conflict(Code.Limit, "Limit", "Too much").NotRejected(Code.Applied));
            var calls = new ConcurrentQueue<(string Id, string Body)>();
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            app.MapPost("/receive", async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body);
                calls.Enqueue((ctx.Request.Headers["Idempotency-Key"].ToString(), await reader.ReadToEndAsync()));
                if (calls.Count != 1) return Results.NoContent();
                ready.TrySetResult();
                await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                return Results.NoContent();
            });
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            var first = new Change("one", 2);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/a/change", new Change("bad", 0))).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/a/change", new Change("large", 10))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/missing/change", first)).StatusCode);
            var applied = await client.PostAsJsonAsync("/a/change", first);
            Assert.Equal(5, (await applied.Content.ReadFromJsonAsync<Meter>())!.Reading);
            permitted = false;
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/a/change", first)).StatusCode);
            permitted = true;
            var replay = await client.PostAsJsonAsync("/a/change", first);
            Assert.Equal(5, (await replay.Content.ReadFromJsonAsync<Meter>())!.Reading);

            var hook = change.Subscribe("customer", recorded).ToWebhook(new Uri(client.BaseAddress, "receive"),
                (id, e) => new { eventId = id, e.Start, e.Delta });
            async Task StartAndStop(bool interrupt)
            {
                await using var provider = new ServiceCollection().AddPostgresWebhook(hook, _ => store).BuildServiceProvider();
                var sender = provider.GetRequiredService<IHostedService>();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await sender.StartAsync(default);
                if (interrupt) await ready.Task.WaitAsync(deadline.Token);
                else
                {
                    await using var progress = db.CreateCommand($"SELECT count(*) FROM {schema}.meters_delivery WHERE subscriber='customer' AND through > 0");
                    while ((long)(await progress.ExecuteScalarAsync(deadline.Token))! == 0)
                        await Task.Delay(25, deadline.Token);
                }
                await sender.StopAsync(deadline.Token);
            }
            await StartAndStop(true);
            await StartAndStop(false);
            var attempts = calls.ToArray();
            Assert.Equal(2, attempts.Length);
            Assert.Equal(attempts[0], attempts[1]);
            var body = JsonSerializer.Deserialize<JsonElement>(attempts[0].Body);
            Assert.Equal(attempts[0].Id, body.GetProperty("eventId").GetString());
            Assert.Equal(3, body.GetProperty("start").GetInt32());
            Assert.Equal(2, body.GetProperty("delta").GetInt32());
        });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task HistoryRetainsBytesAndDoesNotMoveTheAutomaticCursor() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var ct = deadline.Token;
            await using var receiver = WebApplication.Create();
            receiver.Urls.Add("http://127.0.0.1:0");
            var calls = new ConcurrentQueue<(string Id, string Body)>();
            receiver.MapPost("/", async (HttpContext ctx) =>
            {
                using var reader = new StreamReader(ctx.Request.Body);
                calls.Enqueue((ctx.Request.Headers["Idempotency-Key"].ToString(), await reader.ReadToEndAsync()));
                return calls.Count == 2 ? Results.StatusCode(503) : Results.NoContent();
            });
            await receiver.StartAsync(ct);
            var changed = false;
            var hook = change.Subscribe("consumer", recorded).ToWebhook(new Uri(receiver.Urls.Single()),
                (id, fact) => new { id, fact.Start, changed });
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            await using var sender = WebApplication.Create();
            sender.Urls.Add("http://127.0.0.1:0");
            sender.MapCommand(command, c => c.Key, (meter, _) => Results.Ok(meter), "lab",
                errors => errors.InvalidInput(Code.Invalid, "Invalid", "Positive only")
                    .Conflict(Code.Limit, "Limit", "Too much").NotRejected(Code.Applied));
            await sender.StartAsync(ct);
            using var client = new HttpClient { BaseAddress = new Uri(sender.Urls.Single()) };
            using var receipt = await client.PostAsJsonAsync("/a/change", new Change("one", 2), ct);
            receipt.EnsureSuccessStatusCode();
            async Task<long> Position()
            {
                await using var progress = db.CreateCommand($"SELECT through FROM {schema}.meters_delivery WHERE subscriber='consumer'");
                return (long?)await progress.ExecuteScalarAsync(ct) ?? 0;
            }
            for (var pass = 0; pass < 2; pass++)
            {
                var history = new PostgresWebhookHistory(db, schema);
                await history.InitializeAsync(ct);
                await using var provider = new ServiceCollection().AddSingleton(history)
                    .AddPostgresWebhook(hook, _ => store, historyRecipient: "alice").BuildServiceProvider();
                var worker = provider.GetRequiredService<IHostedService>();
                await worker.StartAsync(ct);
                while (await Position() == 0) await Task.Delay(25, ct);
                var position = await Position();
                var id = new Cohesive.Execution.EmissionId(calls.First().Id);
                Assert.Null(await history.RedeliverAsync("bob", id, ct));
                Assert.Empty(await history.ReadAsync("bob", id, ct));
                Assert.Null(await history.RedeliverAsync("alice", new("missing"), ct));
                changed = true;
                Assert.Equal(pass == 1, await history.RedeliverAsync("alice", id, ct));
                var entries = await history.ReadAsync("alice", id, ct);
                Assert.Equal(pass + 2, entries.Count);
                Assert.Equal(entries.Count, entries.Select(x => x.Id).Distinct().Count());
                Assert.False(entries[0].Manual);
                Assert.Equal(WebhookAttemptOutcome.Acknowledged, entries[0].Outcome);
                Assert.All(entries.Skip(1), entry => Assert.True(entry.Manual));
                Assert.Equal(WebhookAttemptOutcome.Failed, entries[1].Outcome);
                if (pass == 1) Assert.Equal(WebhookAttemptOutcome.Acknowledged, entries[2].Outcome);
                Assert.Equal(position, await Position());
                await worker.StopAsync(ct);
            }
            Assert.Equal(3, calls.Count);
            Assert.Single(calls.Distinct());
        });

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task OneReaderOwnsTheNameAndReplacementMustMatchTheRetainedBinding() =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            await using var services = new ServiceCollection().BuildServiceProvider();
            var other = await PostgresCommandStore.OpenAsync(meters, services, db, "meters", "lab", "one", schema: schema);
            var subscription = change.Subscribe("customer", recorded);
            var destination = new Uri("https://example.org/inbox?key=private");
            var webhook = subscription.ToWebhook(destination, (id, e) => e);
            // The prior schema retained only progress. Initial registration must leave it untouched.
            await using var seed = db.CreateCommand($"INSERT INTO {schema}.meters_delivery VALUES ('customer','legacy',42)");
            await seed.ExecuteNonQueryAsync(ct);

            async Task Start(WebhookDelivery<Meter, Recorded> hook, bool conflict)
            {
                await using var provider = new ServiceCollection().AddPostgresWebhook(hook, _ => other).BuildServiceProvider();
                var reader = provider.GetRequiredService<IHostedService>();
                if (conflict)
                {
                    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.StartAsync(ct));
                    Assert.DoesNotContain("private", error.Message);
                    return;
                }
                await reader.StartAsync(ct);
                await reader.StopAsync(ct);
            }

            await using var first = new ServiceCollection().AddPostgresWebhook(webhook, _ => store).BuildServiceProvider();
            var original = first.GetRequiredService<IHostedService>();
            await original.StartAsync(ct);
            await Start(webhook, conflict: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.SubscribeAsync("customer", (_, _) => Task.FromResult(true), ct));
            await original.StopAsync(ct);

            await Start(subscription.ToWebhook(new Uri("https://example.org/other"), (id, e) => e), conflict: true);
            await Start(subscription.Where(e => e.Delta > 1).ToWebhook(destination, (id, e) => e), conflict: true);
            var otherEvent = meters.Event<Recorded>(new("other"), new("1"));
            await Start(change.Subscribe("customer", otherEvent).ToWebhook(destination, (id, e) => e), conflict: true);
            await Start(subscription.ToWebhook(destination, (id, e) => e, HttpStatusCode.OK), conflict: true);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.SubscribeAsync(subscription, (_, _, _) => Task.FromResult(true), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                other.SubscribeAsync("customer", (_, _) => Task.FromResult(true), ct));
            await Start(webhook, conflict: false);
            await using var check = db.CreateCommand($"SELECT through FROM {schema}.meters_delivery WHERE subject='legacy'");
            Assert.Equal(42L, await check.ExecuteScalarAsync(ct));
            await using var pin = db.CreateCommand($"SELECT binding FROM {schema}.meters_subscribers WHERE subscriber='customer'");
            Assert.DoesNotContain("private", (string)(await pin.ExecuteScalarAsync(ct))!);
        });

    sealed class ReaderLog : ILoggerProvider, ILogger
    {
        public TaskCompletionSource<(LogLevel Level, string Message)> Entry { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            var message = format(state, error);
            if (message.StartsWith("Webhook reader ", StringComparison.Ordinal))
                Entry.TrySetResult((level, message));
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task ProjectionFailureStopsOnlyTheHostedReader() => CheckReaderFailure(Fault.Projection);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task MissingCursorTableDoesNotStopTheCommandApi() => CheckReaderFailure(Fault.MissingTable);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task TransientCheckpointFailureResumesFromDurableProgress() => CheckReaderFailure(Fault.Checkpoint);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public Task LostSessionReacquiresTheLeaseAndResumesDelivery() => CheckReaderFailure(Fault.Disconnect);

    enum Fault { Projection, MissingTable, Checkpoint, Disconnect }

    Task CheckReaderFailure(Fault failure) =>
        WithStore(async (db, schema, store) =>
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var ct = deadline.Token;
            var builder = WebApplication.CreateBuilder();
            var log = new ReaderLog();
            builder.Logging.ClearProviders().AddProvider(log);
            await using var receiver = WebApplication.Create();
            receiver.Urls.Add("http://127.0.0.1:0");
            var attempts = new ConcurrentQueue<string>();
            receiver.MapPost("/", (HttpContext http) =>
            {
                attempts.Enqueue(http.Request.Headers["Idempotency-Key"].ToString());
                return Results.NoContent();
            });
            await receiver.StartAsync(ct);
            var webhook = change.Subscribe("customer", recorded).ToWebhook(new Uri(receiver.Urls.Single()),
                (id, e) => failure == Fault.Projection ? throw new InvalidOperationException("private") : e);
            builder.Services.AddPostgresWebhook(webhook, _ => store);
            await using var app = builder.Build();
            app.Urls.Add("http://127.0.0.1:0");
            var command = new PreparedEntityCommand<Meter, Change, Code>(change, store.Repository, new("lab", "one"),
                (_, _) => ValueTask.FromResult(true));
            app.MapCommand(command, c => c.Key, (meter, _) => Results.Ok(meter), "lab",
                errors => errors.InvalidInput(Code.Invalid, "Invalid", "Positive only")
                    .Conflict(Code.Limit, "Limit", "Too much").NotRejected(Code.Applied));
            await app.StartAsync(ct);
            if (failure == Fault.Disconnect)
            {
                // Target only the advisory-lock holder tagged with this test's random application name.
                await using var terminate = db.CreateCommand("""
                    SELECT pg_terminate_backend(pid) FROM pg_stat_activity
                    WHERE application_name=$1 AND pid IN
                        (SELECT pid FROM pg_locks WHERE locktype='advisory' AND granted)
                    """);
                terminate.Parameters.AddWithValue(schema);
                Assert.True(await terminate.ExecuteScalarAsync(ct) is true);
            }
            if (failure == Fault.MissingTable)
            {
                await using var hide = db.CreateCommand($"ALTER TABLE {schema}.meters_delivery RENAME TO hidden");
                await hide.ExecuteNonQueryAsync(ct);
            }
            if (failure == Fault.Checkpoint)
            {
                // Sequences survive rollback. Refuse just the first acknowledgement after actual delivery.
                await using var fail = db.CreateCommand($"""
                    CREATE SEQUENCE {schema}.acks;
                    CREATE FUNCTION {schema}.fail_once() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN
                        IF nextval('{schema}.acks') = 1 THEN RAISE serialization_failure; END IF;
                        RETURN NEW;
                    END $$;
                    CREATE TRIGGER fail_once BEFORE INSERT ON {schema}.meters_delivery
                    FOR EACH ROW EXECUTE FUNCTION {schema}.fail_once();
                    """);
                await fail.ExecuteNonQueryAsync(ct);
            }
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/a/change", new Change("one", 2), ct)).StatusCode);
            var entry = await log.Entry.Task.WaitAsync(ct);
            if (failure != Fault.Disconnect)
                Assert.Contains(failure switch
                {
                    Fault.Projection => nameof(InvalidOperationException),
                    Fault.MissingTable => "42P01",
                    Fault.Checkpoint => "40001",
                    _ => throw new ArgumentOutOfRangeException(nameof(failure))
                }, entry.Message);
            Assert.DoesNotContain("private", entry.Message);
            Assert.False(app.Lifetime.ApplicationStopping.IsCancellationRequested);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/a/change", new Change("two", 1), ct)).StatusCode);
            if (failure is Fault.Checkpoint or Fault.Disconnect)
            {
                Assert.Equal(LogLevel.Warning, entry.Level);
                await using var progress = db.CreateCommand($"SELECT max(through) FROM {schema}.meters_delivery");
                while (await progress.ExecuteScalarAsync(ct) is not long through || through < 2)
                    await Task.Delay(25, ct);
                var ids = attempts.ToArray();
                Assert.Equal(failure == Fault.Checkpoint ? 3 : 2, ids.Length);
                if (failure == Fault.Checkpoint) Assert.Equal(ids[0], ids[1]);
                Assert.NotEqual(ids[0], ids[^1]);
            }
            else
            {
                Assert.Equal(LogLevel.Error, entry.Level);
                Assert.Empty(attempts);
                var table = failure == Fault.MissingTable ? "hidden" : "meters_delivery";
                await using var progress = db.CreateCommand($"SELECT count(*) FROM {schema}.{table}");
                Assert.Equal(0L, await progress.ExecuteScalarAsync(ct));
            }
            await app.StopAsync(ct);
        });
}
