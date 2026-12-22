using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Adapters.AspNet.Entities;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PublishedReceiptResumesWithStableIdentityAndFiltersOtherEvents()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "wh_" + Guid.NewGuid().ToString("N");
        await using var app = WebApplication.Create();
        app.Urls.Add("http://127.0.0.1:0");
        await using var create = db.CreateCommand($"CREATE SCHEMA {schema}");
        await create.ExecuteNonQueryAsync();
        try
        {
            var store = await PostgresCommandStore.OpenAsync(meters, app.Services, db, "meters", "lab", "one",
                PostgresSchemaInitialization.CreateIfMissing, schema);
            await using var seed = db.CreateCommand($"INSERT INTO {schema}.meters(id,tenant,reading,observation_version) VALUES ('a','one',3,1)");
            await seed.ExecuteNonQueryAsync();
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
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
