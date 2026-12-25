using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Cohesive.Adapters.Elastic;
using Elastic.Clients.Elasticsearch;
using System.Runtime.CompilerServices;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Sql;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Storage.Materialization;
using Npgsql;

namespace Cohesive.Tests.Postgres;

// The scan meter observes every user table, so concurrent test teardown invalidates its baseline.
[CollectionDefinition("Publication scan counters", DisableParallelization = true)]
public sealed class PublicationScanCollection { }

[Collection("Publication scan counters")]
public sealed class HostedPerInputIndexTests
{
    public sealed record Stock(string Location, int Units);
    public sealed record Row(int Units);

    sealed class Reader(NpgsqlDataSource db, string table, RelationQuery<string, Row[]>? query = null) : IRelationQueryReader<string, Row[]>
    {
        public RelationQuery<string, Row[]> Definition { get; } = query ?? Query();
        public RelationQueryConsistency Consistency => RelationQueryConsistency.SingleSnapshot;
        static RelationQuery<string, Row[]> Query()
        {
            var q = RelationQuery.Expression();
            var location = q.Parameter<string>("location");
            return q.Source<Stock>().Where(s => s.Location == location.Value).Select(s => new Row(s.Units))
                .BuildArrayQuery(new("test/index"), new("Rows"), location);
        }

        public async Task<Row[]> ReadAsync(string key, CancellationToken ct = default)
        {
            await using var cmd = db.CreateCommand($"SELECT units FROM {table} WHERE location=$1");
            cmd.Parameters.AddWithValue(key);
            return await cmd.ExecuteScalarAsync(ct) is int units ? [new(units)] : [];
        }

        public async IAsyncEnumerable<string> Keys([EnumeratorCancellation] CancellationToken ct)
        {
            await using var cmd = db.CreateCommand($"SELECT location FROM {table}");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) yield return r.GetString(0);
        }
    }

    sealed class Target : IPerInputIndexTarget<string, Row[]>
    {
        public MaterializationTargetId Id { get; } = new(Guid.NewGuid().ToString("N"));
        public Dictionary<(string, string), Row[]> Values { get; } = [];
        public string? Active { get; private set; }
        public (string Generation, string Key)? FailReplacement { get; set; }
        public bool LoseReplaceAck { get; set; }
        public bool LosePromotionAck { get; set; }
        public volatile bool Offline;
        public int Ensures { get; private set; }
        public Task EnsureGenerationAsync(MaterializationGenerationId generation, CancellationToken ct)
        {
            Ensures++;
            if (Offline) throw new IOException("target unavailable");
            return Task.CompletedTask;
        }

        public Task ReplaceAsync(MaterializationGenerationId generation, string key, Row[] rows, CancellationToken ct)
        {
            if (FailReplacement == (generation.Value, key)) throw new IOException("baseline unavailable");
            Values[(generation.Value, key)] = rows;
            if (LoseReplaceAck)
            {
                LoseReplaceAck = false;
                throw new IOException("lost replacement acknowledgment");
            }
            return Task.CompletedTask;
        }

        public Task PromoteAsync(MaterializationGenerationId? previous, MaterializationGenerationId next, CancellationToken ct)
        {
            Assert.True(Active == previous?.Value || Active == next.Value);
            Active = next.Value;
            if (LosePromotionAck)
            {
                LosePromotionAck = false;
                throw new IOException("lost promotion acknowledgment");
            }
            return Task.CompletedTask;
        }
    }

    sealed class NativeFactAttribute : FactAttribute
    {
        public NativeFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")))
                Skip = "Requires a disposable PostgreSQL database.";
        }
    }

    public sealed record Detail(string ParentLocation);

    sealed class SearchFactAttribute : FactAttribute
    {
        public SearchFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")) ||
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("COHESIVE_ELASTIC_TEST_URL")))
                Skip = "Requires disposable PostgreSQL and Elasticsearch stores.";
        }
    }

    [SearchFact]
    public async Task ServesSourceDuringBlockedElasticsearchPublicationThenCatchesUpWithoutRewritingOtherPages()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var name = "pick" + Guid.NewGuid().ToString("N");
        await using var create = db.CreateCommand($"CREATE TABLE {name}(location text PRIMARY KEY,units int NOT NULL); INSERT INTO {name} VALUES('A',1),('B',2)");
        await create.ExecuteNonQueryAsync();
        var source = new Reader(db, name);
        var url = new Uri(Environment.GetEnvironmentVariable("COHESIVE_ELASTIC_TEST_URL")!);
        var client = new ElasticsearchClient(url);
        var target = new ElasticPerInputPages<Row>(client, name);
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new("pick"), source.Definition)
                .PrepareIndex(source, source.Keys, target))
            .Watch<Stock>(new SqlQualifiedTable("public", name))
            .PublishOnDemand(error =>
            {
                if (error is not ElasticMaterializationTransportException { Retryable: true }) return false;
                blocked.TrySetResult();
                return true;
            }, TimeSpan.FromMilliseconds(50));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await target.EnsureGenerationAsync(new("g1"), ct);
        using var http = new HttpClient { BaseAddress = url };
        async Task SetBlock(bool enabled)
        {
            using var response = await http.PutAsJsonAsync($"{name}-g1/_settings", new { index = new { blocks = new { write = enabled } } }, ct);
            response.EnsureSuccessStatusCode();
        }

        await SetBlock(true);
        await worker.StartAsync(ct);
        try
        {
            await worker.RequestPublicationAsync(ct);
            await blocked.Task.WaitAsync(ct);
            Assert.Equal(0, (await worker.StatusAsync(ct)).Active);
            await using var change = db.CreateCommand($"UPDATE {name} SET units=units+1 WHERE location='A'");
            await change.ExecuteNonQueryAsync(ct);
            Assert.Equal(2, Assert.Single(await source.ReadAsync("A", ct)).Units);
            await SetBlock(false);
            while ((await worker.StatusAsync(ct)).Active == 0) await Task.Delay(20, ct);
            Assert.Equal(2, Assert.Single((await target.ReadAsync("A", ct))!.Rows).Units);
            var prior = await client.GetAsync<ElasticPerInputPages<Row>.Page>(name, "B", ct);
            Assert.True(prior.Found);
            await change.ExecuteNonQueryAsync(ct);
            while (Assert.Single((await target.ReadAsync("A", ct))!.Rows).Units != 3) await Task.Delay(20, ct);
            var after = await client.GetAsync<ElasticPerInputPages<Row>.Page>(name, "B", ct);
            Assert.Equal(prior.Version, after.Version);
        }
        finally
        {
            await worker.StopAsync(ct);
        }
    }

    [NativeFact]
    public async Task AdmitsFirstPublicationDuringOutageAndRecoversWithoutAnotherRequest()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "s_" + Guid.NewGuid().ToString("N");
        await using var sql = db.CreateCommand($"CREATE TABLE {table}(location text PRIMARY KEY,units int NOT NULL); INSERT INTO {table} VALUES('A',1),('B',2)");
        await sql.ExecuteNonQueryAsync();
        var source = new Reader(db, table);
        var target = new Target { Offline = true };
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PostgresPerInputIndex<Row[]> Build() =>
            new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new("pages"), source.Definition)
                .PrepareIndex(source, source.Keys, target))
                .Watch<Stock>(new SqlQualifiedTable("public", table))
                .PublishOnDemand(error =>
                {
                    retry.TrySetResult();
                    return error is IOException;
                }, TimeSpan.FromMilliseconds(20));

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using (var first = Build())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => first.RequestPublicationAsync(ct));
            await first.InitializeAsync(ct);
            Assert.False(await first.RunOnceAsync(ct));
            Assert.False(await first.BeginAsync(20, ct));
            Assert.Equal(new PerInputIndexStatus(0, null, 0, 0), await first.StatusAsync(ct));
            await Task.WhenAll(first.RequestPublicationAsync(ct), first.RequestPublicationAsync(ct));
            Assert.Equal(new PerInputIndexStatus(0, 1, 0, 0), await first.StatusAsync(ct));
            Assert.Equal(0, target.Ensures);
            await Assert.ThrowsAsync<IOException>(() => first.RunOnceAsync(ct));
            Assert.Equal(1, target.Ensures);
        }

        using var worker = Build();
        await worker.StartAsync(ct);
        try
        {
            await retry.Task.WaitAsync(ct);
            await using var update = db.CreateCommand($"UPDATE {table} SET units=9 WHERE location='A'");
            await update.ExecuteNonQueryAsync(ct);
            target.Offline = false;
            while ((await worker.StatusAsync(ct)).Active == 0) await Task.Delay(10, ct);
            await worker.RequestPublicationAsync(ct);
            Assert.Equal(new PerInputIndexStatus(1, null, 2, 0), await worker.StatusAsync(ct));
        }
        finally
        {
            await worker.StopAsync(ct);
        }
        Assert.Equal("g1", target.Active);
        Assert.Equal(9, Assert.Single(target.Values[("g1", "A")]).Units);
        Assert.Equal(2, Assert.Single(target.Values[("g1", "B")]).Units);
        using var restart = Build();
        await restart.InitializeAsync(ct);
        await restart.RequestPublicationAsync(ct);
        Assert.False(await restart.RunOnceAsync(ct));
        Assert.Equal(1, (await restart.StatusAsync(ct)).Active);
    }

    [NativeFact]
    public async Task ObservedPublicationPairsOneSnapshotWithDurableRetryAndReceipt()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var table = "observed_" + Guid.NewGuid().ToString("N");
        async Task Sql(string statement)
        {
            await using var cmd = db.CreateCommand(statement);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await Sql($"""
            CREATE TABLE {table}(location text PRIMARY KEY, units int NOT NULL, version text);
            INSERT INTO {table} VALUES ('A',1,NULL),('B',1,NULL);
            CREATE TABLE {table}_outbox(version text PRIMARY KEY, retries int NOT NULL);
            """);
        var keys = new Reader(db, table);
        var text = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal));
        var storage = PostgresPersistenceBindings.Define(new("stock"), tables =>
            tables.ReadTable<Stock>(table, t => t.Identity(x => x.Location, text)));
        var reader = storage.Bind(db, "test").Query(keys.Definition, 10, 1024);
        var target = new Target();
        var binding = Materialization.DefinePerInput(new("observed"), keys.Definition).PrepareIndex(reader, keys.Keys, target);
        var failEnqueue = false;
        var snapshotRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<PublicationEdit<string>?> Read(NpgsqlTransaction tx, string key, CancellationToken token)
        {
            Assert.Equal(System.Data.IsolationLevel.RepeatableRead, tx.IsolationLevel);
            await using var cmd = new NpgsqlCommand($"SELECT version FROM {table} WHERE location=$1", tx.Connection, tx);
            cmd.Parameters.AddWithValue(key);
            if (await cmd.ExecuteScalarAsync(token) is not string version) return null;
            if (version == "race")
            {
                snapshotRead.TrySetResult();
                await resume.Task.WaitAsync(token);
            }
            return new(version, DateTimeOffset.UtcNow, key);
        }
        async Task Enqueue(NpgsqlTransaction tx, PublicationReceipt<string> receipt, CancellationToken token)
        {
            Assert.Equal(receipt.Input, receipt.Source.Context);
            Assert.Equal("g1", receipt.Generation.Value);
            Assert.True(receipt.Lag >= TimeSpan.Zero);
            await using var cmd = new NpgsqlCommand($"INSERT INTO {table}_outbox VALUES ($1,$2)", tx.Connection, tx);
            cmd.Parameters.AddWithValue(receipt.Source.Id);
            cmd.Parameters.AddWithValue(receipt.Retries);
            await cmd.ExecuteNonQueryAsync(token);
            if (failEnqueue) throw new InvalidOperationException("outbox unavailable");
        }
        PostgresPerInputIndex<Row[]> Build() => new PostgresPerInputIndex<Row[]>(db, binding)
            .WatchMapped<Stock>().PublishOnDemand(e => e is IOException);
        using (var original = Build())
        {
            await original.InitializeAsync(ct);
            await original.RequestPublicationAsync(ct);
            while (await original.RunOnceAsync(ct)) { }
            Assert.Throws<InvalidOperationException>(() => original.ObservePublication<string>(Read, Enqueue));
        }
        using (var first = Build().ObservePublication<string>(Read, Enqueue))
        {
            Assert.Throws<InvalidOperationException>(() => first.ObservePublication<string>(Read, Enqueue));
            await first.InitializeAsync(ct);
            await Sql($"UPDATE {table} SET units=2,version='first' WHERE location='A'");
            target.LoseReplaceAck = true;
            await Assert.ThrowsAsync<IOException>(() => first.RunOnceAsync(ct));
        }
        using var worker = Build().ObservePublication<string>(Read, Enqueue);
        // A trigger has written to dirty. A restart of an upgraded index must not need ACCESS EXCLUSIVE.
        await using (var source = await db.OpenConnectionAsync(ct))
        await using (var transaction = await source.BeginTransactionAsync(ct))
        {
            await using var update = new NpgsqlCommand($"UPDATE {table} SET units=10 WHERE location='B'", source, transaction);
            await update.ExecuteNonQueryAsync(ct);
            using var restart = CancellationTokenSource.CreateLinkedTokenSource(ct);
            restart.CancelAfter(TimeSpan.FromSeconds(3));
            await worker.InitializeAsync(restart.Token);
            await transaction.RollbackAsync(ct);
        }
        failEnqueue = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunOnceAsync(ct));
        failEnqueue = false;
        Assert.True(await worker.RunOnceAsync(ct));
        await Sql($"UPDATE {table} SET units=3,version='obsolete' WHERE location='B'");
        target.LoseReplaceAck = true;
        await Assert.ThrowsAsync<IOException>(() => worker.RunOnceAsync(ct));
        await Sql($"UPDATE {table} SET units=4,version='race' WHERE location='B'");
        var step = worker.RunOnceAsync(ct);
        await snapshotRead.Task.WaitAsync(ct);
        var writer = Sql($"UPDATE {table} SET units=5,version='later' WHERE location='B'");
        resume.SetResult();
        Assert.True(await step);
        Assert.Equal(4, Assert.Single(target.Values[("g1", "B")]).Units);
        await writer;
        Assert.True(await worker.RunOnceAsync(ct));
        Assert.Equal(5, Assert.Single(target.Values[("g1", "B")]).Units);
        await Sql($"UPDATE {table} SET version=NULL WHERE location='A'");
        Assert.True(await worker.RunOnceAsync(ct));
        Assert.False(await worker.RunOnceAsync(ct));
        await using var audit = db.CreateCommand($"SELECT string_agg(version||retries, ',' ORDER BY version) FROM {table}_outbox");
        Assert.Equal("first1,later0,race0", await audit.ExecuteScalarAsync(ct));

        Assert.True(await worker.BeginAsync(1000, ct));
        await Sql($"UPDATE {table} SET units=6,version='during' WHERE location='B'");
        target.FailReplacement = ("g2", "A");
        await Assert.ThrowsAsync<IOException>(() => worker.RunOnceAsync(ct));
        Assert.Equal(6, Assert.Single(target.Values[("g1", "B")]).Units);
        Assert.Equal("during0,first1,later0,race0", await audit.ExecuteScalarAsync(ct));
        target.FailReplacement = null;
        Assert.True(await worker.RunOnceAsync(ct));
        Assert.True(target.Values.ContainsKey(("g2", "A")));
        Assert.Equal("during0,first1,later0,race0", await audit.ExecuteScalarAsync(ct));

        PublicationReceipt<PublicationContext>? staged = null;
        PostgresPerInputIndex<Row[]> Tagged() => Build().CaptureContext<Stock>("stock")
            .ObservePublication("venue", "terminal", (_, receipt, _) =>
            {
                staged = receipt;
                return Task.CompletedTask;
            });
        using var upgraded = Tagged();
        await upgraded.InitializeAsync(ct);
        const string trace = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-00";
        await using (var conn = await db.OpenConnectionAsync(ct))
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await PublicationContext.SetAsync(tx, "venue", trace, "v2", "api", DateTimeOffset.UtcNow, ct);
            await using var change = new NpgsqlCommand($"""
                SET LOCAL venue.started_at='not a date';
                UPDATE {table} SET units=7 WHERE location='A'
                """, conn, tx);
            await change.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        target.LoseReplaceAck = true;
        await Assert.ThrowsAsync<IOException>(() => upgraded.RunOnceAsync(ct));
        Assert.Null(staged);
        using var retry = Tagged();
        await retry.InitializeAsync(ct);
        Assert.True(await retry.RunOnceAsync(ct));
        Assert.Equal(1, staged!.Retries);
        Assert.Equal(new PublicationContext("api","stock",trace,"v2"), staged.Source.Context);
    }

    const string ValidTrace = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01";

    [Fact]
    public void ParsesPublicationHeadersWithoutSuppressingUnsampledMetrics()
    {
        foreach (var value in new[] { ValidTrace, ValidTrace[..^1] + "0" })
        {
            Assert.True(PublicationContext.TryParseTraceparent(value, out var sampled));
            Assert.Equal(value == ValidTrace, sampled);
            var tag = PublicationTag.FromHeaders("venue", value, "v:2", "api", DateTimeOffset.UtcNow);
            Assert.Equal("v:2", tag!.Version);
            Assert.Equal(sampled, new PublicationContext("api", "seat", value, "v:2").IsSampled());
        }
        foreach (var value in new[] { null, "", ValidTrace + "\n", ValidTrace.ToUpperInvariant(),
            ValidTrace[..^1] + "2", "01" + ValidTrace[2..], ValidTrace + "," + ValidTrace,
            "00-" + new string('0', 32) + ValidTrace[35..], ValidTrace[..36] + new string('0', 16) + "-01" })
        {
            Assert.False(PublicationContext.TryParseTraceparent(value, out var sampled));
            Assert.False(sampled);
            Assert.Null(PublicationTag.FromHeaders("venue", value, "v", "api", DateTimeOffset.UtcNow));
        }
        Assert.Null(PublicationTag.FromHeaders("venue", ValidTrace, "", "api", DateTimeOffset.UtcNow));
    }

    [NativeFact]
    public async Task OutboxStagesOnCommitAndReplaysExactBytesFromAnotherHost()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var fixture = new Cohesive.Adapters.Elastic.Testing.ElasticPublicationFixture("venues", "venues-g1");
        var queue = "t_" + Guid.NewGuid().ToString("N");
        using var writer = new PublicationOutbox(db, queue, fixture.CollectorUrl);
        using var disabled = new PublicationOutbox(db, queue, null);
        using var reader = new PublicationOutbox(db, queue, fixture.CollectorUrl);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        await writer.InitializeAsync(ct);
        try
        {
            await using var conn = await db.OpenConnectionAsync(ct);
            await using (var rolled = await conn.BeginTransactionAsync(ct))
                await writer.StageAsync(rolled, new { Value = "rolled back" }, ct);
            await using (var tx = await conn.BeginTransactionAsync(ct))
            {
                await disabled.StageAsync(tx, new { Value = "ignored" }, ct);
                await writer.StageAsync(tx, new { Value = "committed" }, ct);
                await tx.CommitAsync(ct);
            }
            fixture.FailExports();
            await reader.StartAsync(ct);
            await fixture.WaitForDeliveryAsync(1, ct: ct);
            await using var count = db.CreateCommand($"SELECT count(*) FROM public.cohesive_delivery_{queue}");
            while ((long)(await count.ExecuteScalarAsync(ct))! != 0) await Task.Delay(25, ct);
            await reader.StopAsync(ct);
            var exports = fixture.Exports.ToArray();
            Assert.Equal(new[] { 503, 204 }, exports.Select(e => e.Status));
            Assert.Equal("""{"value":"committed"}""", exports[0].Body);
            Assert.Equal(exports[0].Body, exports[1].Body);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE public.cohesive_delivery_{queue}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    sealed class DispatchLogger : ILogger<PublicationOutbox>
    {
        internal readonly TaskCompletionSource<Exception> Failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
        {
            if (error != null) Failure.TrySetResult(error);
        }
    }

    [NativeFact]
    public async Task OutboxReleasesTheOnlyConnectionAndFencesLateReplies()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
            { MaxPoolSize = 1, MinPoolSize = 0, Pooling = true };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        var queue = "q_" + Guid.NewGuid().ToString("N");
        var table = $"cohesive_delivery_{queue}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var attempts = 0;
        await using var app = WebApplication.Create();
        app.Urls.Add("http://127.0.0.1:0");
        app.MapPost("/", async (HttpContext request) =>
        {
            await request.Request.Body.CopyToAsync(Stream.Null, ct);
            switch (Interlocked.Increment(ref attempts))
            {
                case 1:
                    // Simulate a newer claim during the POST. Its deadline must survive the old 204.
                    await using (var renew = db.CreateCommand($"UPDATE public.{table} SET due=clock_timestamp()+interval '1 hour' WHERE id=1"))
                        await renew.ExecuteNonQueryAsync(ct);
                    return Results.NoContent();
                case 2: return Results.BadRequest();
                case 3: return Results.StatusCode(429);
                case 4:
                    // Force an undefined-table error during acknowledgement.
                    await using (var move = db.CreateCommand($"ALTER TABLE public.{table} RENAME TO {table}_away"))
                        await move.ExecuteNonQueryAsync(ct);
                    return Results.NoContent();
                default: return Results.NoContent();
            }
        });
        await app.StartAsync(ct);
        var log = new DispatchLogger();
        using var sender = new PublicationOutbox(db, queue, app.Urls.Single(), log);
        await sender.InitializeAsync(ct);
        try
        {
            await using (var conn = await db.OpenConnectionAsync(ct))
            await using (var tx = await conn.BeginTransactionAsync(ct))
            {
                for (var id = 1; id <= 3; id++) await sender.StageAsync(tx, new { id }, ct);
                await tx.CommitAsync(ct);
            }
            await sender.StartAsync(ct);
            var failure = await log.Failure.Task.WaitAsync(ct);
            Assert.Equal(PostgresErrorCodes.UndefinedTable, Assert.IsType<PostgresException>(failure).SqlState);
            await using var restore = db.CreateCommand($"""
                ALTER TABLE public.{table}_away RENAME TO {table};
                UPDATE public.{table} SET due=clock_timestamp() WHERE id=3 AND failures=1;
                """);
            await restore.ExecuteNonQueryAsync(ct);
            await using var pending = db.CreateCommand($"SELECT EXISTS (SELECT FROM public.{table} WHERE id=3)");
            while (await pending.ExecuteScalarAsync(ct) is true) await Task.Delay(25, ct);
            await using var audit = db.CreateCommand($"""
                SELECT count(*) FROM public.{table}
                WHERE (id=1 AND isfinite(due) AND due > now()+interval '30 minutes')
                   OR (id=2 AND due='infinity')
                """);
            Assert.Equal(2L, await audit.ExecuteScalarAsync(ct));
            Assert.Equal(5, attempts);
        }
        finally
        {
            await sender.StopAsync(CancellationToken.None);
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS public.{table},public.{table}_away");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [NativeFact]
    public async Task InspectionPreservesSharedCaptureColumnsAndRejectsAmbiguousExplanations()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var target = Guid.NewGuid().ToString("N");
        var schema = PostgresPublicationInspection.Schema(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target)));
        string Config(string other) => System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "shared",
            sources = new[] { "location", other }.Select(name => new { table = "\"public\".\"stock\"", column = $"\"{name}\"" })
        });
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.dirty(key text);
            CREATE TABLE {schema}.control AS SELECT true AS singleton, 1 AS active, NULL::int AS building,
                0::bigint AS completed, 0 AS rate, false AS preparing, false AS promoting, @config::text AS config;
            """);
        setup.Parameters.AddWithValue("config", Config("location"));
        await setup.ExecuteNonQueryAsync();
        try
        {
            var identical = await PostgresPublicationInspection.ExplainAsync(db, target, "stock", "A");
            Assert.Equal("location", Assert.Single(identical.CaptureColumns).Value);
            await using var change = db.CreateCommand($"UPDATE {schema}.control SET config=$1");
            change.Parameters.AddWithValue(Config("warehouse"));
            await change.ExecuteNonQueryAsync();
            var shared = await PostgresPublicationInspection.ReadAsync(db, target);
            Assert.Empty(shared.CaptureColumns);
            Assert.Equal(["location", "warehouse"], Assert.Single(shared.SharedCaptureColumns).Value);
            await Assert.ThrowsAsync<ArgumentException>(() => PostgresPublicationInspection.ExplainAsync(db, target, "stock", "A"));
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [NativeFact]
    public async Task MeasuresPublicationReadsAndRejectsDroppedTables()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!) { Pooling = false };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        var table = "reads_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {table} AS SELECT generate_series(1,20) n");
        await setup.ExecuteNonQueryAsync();
        var meter = await Cohesive.Adapters.Postgres.Testing.PublicationScanMeter.StartAsync(db);
        try
        {
            await using var connection = await db.OpenConnectionAsync();
            await using var scan = new NpgsqlCommand($"SELECT sum(n) FROM {table}", connection);
            await scan.ExecuteScalarAsync();
            await connection.CloseAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!(await meter.ReadByTableAsync(deadline.Token)).Any(row => row.Table == table && row.Sequential >= 20))
                await Task.Delay(50, deadline.Token);
            var reads = await meter.ReadByTableAsync(deadline.Token);
            var delta = Assert.Single(reads, row => row.Schema == "public" && row.Table == table);
            Assert.Equal(0, delta.Index);
            Assert.Equal(delta.Sequential, delta.Total);
            Assert.True(await meter.ReadAsync(deadline.Token) >= delta.Total);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE {table}");
            await drop.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => meter.ReadAsync());
    }

    [Fact]
    public async Task ReadinessRetriesConnectionErrorsAndRespectsDeadlines()
    {
        await using var fixture = new Cohesive.Adapters.Elastic.Testing.ElasticPublicationFixture("venues", "venues-g1");
        var attempts = 0;
        await fixture.WaitUntilReadyAsync(_ => ++attempts == 1
            ? throw new HttpRequestException() : Task.FromResult(attempts == 3));
        Assert.Equal(3, attempts);
        await Assert.ThrowsAsync<TimeoutException>(() => fixture.WaitForDeliveryAsync(1, TimeSpan.FromMilliseconds(50)));
        await Assert.ThrowsAsync<TimeoutException>(() => fixture.WaitUntilReadyAsync(
            _ => new TaskCompletionSource<bool>().Task, TimeSpan.FromMilliseconds(50)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.WaitUntilReadyAsync(
            _ => Task.FromResult(false), ct: new CancellationToken(true)));
    }

    [NativeFact]
    public async Task TaggedCommandCommitsOrRollsBackWithoutLeakingContext()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "tagged_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {table}(version text)");
        await setup.ExecuteNonQueryAsync();
        try
        {
            var tag = PublicationTag.FromHeaders("venue", ValidTrace, "v2", "api", DateTimeOffset.UtcNow);
            var sql = $"INSERT INTO {table} VALUES (nullif(current_setting('venue.source_version', true),'')) RETURNING version";
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PublicationContext.ExecuteTaggedAsync<int>(db, sql, tag, async (cmd, ct) =>
                {
                    Assert.Same(cmd.Connection, cmd.Transaction!.Connection);
                    Assert.Equal("v2", await cmd.ExecuteScalarAsync(ct));
                    throw new InvalidOperationException("refuse after update");
                }));
            Assert.Equal("v2", await PublicationContext.ExecuteTaggedAsync(db, sql, tag,
                (cmd, ct) => cmd.ExecuteScalarAsync(ct)));
            Assert.Equal(DBNull.Value, await PublicationContext.ExecuteTaggedAsync(db, sql, null,
                (cmd, ct) => cmd.ExecuteScalarAsync(ct)));
            await using var count = db.CreateCommand($"SELECT count(*) FROM {table}");
            Assert.Equal(2L, await count.ExecuteScalarAsync());
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE {table}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task ElasticPublicationFixtureExercisesCompressedClient()
    {
        await using var fixture = new Cohesive.Adapters.Elastic.Testing.ElasticPublicationFixture("venues", "venues-g1");
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(new Uri(fixture.Url))
            .EnableHttpCompression().MaximumRetries(0));
        var pages = new ElasticPerInputDocuments<Row,Row>(client, "venues", (_,row) => row);
        fixture.FailWrites("A");
        await Assert.ThrowsAsync<ElasticMaterializationTransportException>(() =>
            pages.ReplaceAsync(new("g1"), "A", new Row(1), default));
        Assert.Empty(fixture.Documents);
        fixture.AssertReplacement("A", 0);
        Assert.Throws<InvalidOperationException>(() => fixture.AssertRetries("A", 1));
        await pages.ReplaceAsync(new("g1"), "A", new Row(2), default);
        Assert.Equal(new Row(2), await pages.ReadAsync("A"));
        Assert.Equal(new[] { 503, 201 }, fixture.Writes.Select(w => w.Status));
        fixture.FailExports();
        using var http = new HttpClient();
        using var failed = await http.PostAsJsonAsync(fixture.CollectorUrl, new Row(2));
        using var sent = await http.PostAsJsonAsync(fixture.CollectorUrl, new Row(2));
        Assert.Equal(new[] { 503, 204 }, fixture.Exports.Select(x => x.Status));
        fixture.AssertReplacement("A");
        fixture.AssertRetries("A", 1);
        await fixture.WaitForDeliveryAsync(1);
        fixture.AssertDelivered(1);
        fixture.AssertExportRetries(1);
        var delivery = fixture.AssertDelivery<Row>("A", r => r.Units == 2, TimeSpan.FromMinutes(1));
        Assert.Equal(2, delivery.Record.Units);
        Assert.True(delivery.Delay >= TimeSpan.Zero);
        Assert.Throws<InvalidOperationException>(() =>
            fixture.AssertDelivery<Row>("A", r => r.Units == 3, TimeSpan.FromSeconds(1)));
        fixture.Writes.Enqueue(("early", 201, delivery.DeliveredAt - System.Diagnostics.Stopwatch.Frequency));
        Assert.Throws<InvalidOperationException>(() =>
            fixture.AssertDelivery<Row>("early", _ => true, TimeSpan.Zero));
        fixture.Writes.Enqueue(("late", 201, delivery.DeliveredAt + 1));
        Assert.Throws<InvalidOperationException>(() =>
            fixture.AssertDelivery<Row>("late", _ => true, TimeSpan.FromSeconds(1)));
        Assert.Throws<InvalidOperationException>(() => fixture.AssertExportRetries(0));
        fixture.Exports.Enqueue(("A", 204, 1));
        fixture.Exports.Enqueue(("A", 503, 2));
        fixture.Exports.Enqueue(("B", 204, 3));
        fixture.Exports.Enqueue(("A ", 204, 4));
        Assert.Throws<InvalidOperationException>(() => fixture.AssertExportRetries(2));
        fixture.Exports.Enqueue(("A", 503, 5));
        fixture.Exports.Enqueue(("A", 204, 6));
        fixture.AssertExportRetries(3);
        Assert.Throws<ArgumentOutOfRangeException>(() => fixture.AssertExportRetries(-1));
        Assert.Throws<InvalidOperationException>(() => fixture.AssertReplacement("B"));
        Assert.Throws<InvalidOperationException>(() => fixture.AssertDelivered(2));
        Assert.Throws<InvalidOperationException>(() => fixture.AssertRetries("A", 0));
        await pages.ReplaceAsync(new("g1"), "A", new Row(3), default);
        fixture.AssertReplacement("A", 2);
        Assert.Throws<InvalidOperationException>(() => fixture.AssertReplacement("A"));
        Assert.Empty(fixture.Unexpected);
    }

    [NativeFact]
    public async Task VenueExampleStagesOnlyActiveCorrections()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var schema = "venue_" + Guid.NewGuid().ToString("N");
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"))
            { SearchPath = schema + ",public" };
        await using var db = NpgsqlDataSource.Create(connection.ConnectionString);
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.stock(location text PRIMARY KEY, units int NOT NULL);
            INSERT INTO stock VALUES ('A',1);
            CREATE TABLE venue_edit(venue text PRIMARY KEY, id text NOT NULL, started_at timestamptz NOT NULL, origin text NOT NULL);
            CREATE TABLE venue_outbox(venue text, id text, origin text, lag_ms double precision, retries integer, PRIMARY KEY(venue,id));
            """);
        await setup.ExecuteNonQueryAsync(ct);
        var keys = new Reader(db, "stock");
        var text = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal));
        var storage = PostgresPersistenceBindings.Define(new("stock"), tables =>
            tables.ReadTable<Stock>("stock", t => t.Identity(x => x.Location, text), schema));
        var reader = storage.Bind(db, "test").Query(keys.Definition, 10, 1024);
        var target = new Target();
        var binding = Materialization.DefinePerInput(new("venue"), keys.Definition).PrepareIndex(reader, keys.Keys, target);
        using var index = new PostgresPerInputIndex<Row[]>(db, binding).WatchMapped<Stock>();
        global::Examples.VenueCapture.Observe(index);
        await index.InitializeAsync(ct);
        await using var change = db.CreateCommand("""
            UPDATE stock SET units=2;
            INSERT INTO venue_edit VALUES ('A','revision-7',clock_timestamp(),'desk');
            """);
        await change.ExecuteNonQueryAsync(ct);
        Assert.True(await index.RunOnceAsync(ct));
        await using var read = db.CreateCommand("""
            SELECT origin FROM venue_outbox WHERE venue='A' AND id='revision-7' AND retries=0 AND lag_ms>=0
            AND NOT EXISTS (SELECT 1 FROM venue_edit)
            """);
        Assert.Equal("desk", await read.ExecuteScalarAsync(ct));
    }

    public sealed record Owner(string Id, string Location);

    public sealed record MutableDetail(string OwnerId, int Units);

    [NativeFact]
    public async Task MappedCaptureDiscoversReferencedWritersAndRejectsViewDrift()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var schema = "views_" + Guid.NewGuid().ToString("N");
        async Task Sql(string sql)
        {
            await using var statement = db.CreateCommand(sql);
            await statement.ExecuteNonQueryAsync(ct);
        }
        await Sql($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.owner(ticket text PRIMARY KEY, site text NOT NULL);
            CREATE TABLE {schema}.flags(ref_id text PRIMARY KEY, enabled bool NOT NULL);
            CREATE TABLE {schema}.details(ref_id text PRIMARY KEY, units int NOT NULL);
            INSERT INTO {schema}.owner VALUES ('x','A');
            INSERT INTO {schema}.flags VALUES ('x',true);
            INSERT INTO {schema}.details VALUES ('x',1);
            CREATE VIEW {schema}.tickets AS SELECT o.ticket AS id, o.site FROM {schema}.owner o
                JOIN {schema}.flags f ON f.ref_id=o.ticket WHERE f.enabled;
            """);
        var q = RelationQuery.Expression();
        var location = q.Parameter<string>("location");
        var query = q.Source<Owner>().Where(o => o.Location == location.Value)
            .Join(q.Source<MutableDetail>(), (o,d) => o.Id == d.OwnerId)
            .Select((o,d) => new Row(d.Units)).BuildArrayQuery(new("test/mapped"), new("Rows"), location);
        var text = new PostgresRelationQueryColumnOptions(scalarType: PostgresRelationQueryScalarType.Text,
            textSemantics: new("C", PostgresRelationQueryTextEqualitySemantics.Ordinal));
        var storage = PostgresPersistenceBindings.Define(new("views"), tables =>
        {
            tables.ReadTable<Owner>("tickets", t => t.Identity(x => x.Id, text).Column(x => x.Location, text, "site"), schema);
            tables.ReadTable<MutableDetail>("details", t => t.Identity(x => x.OwnerId, text, "ref_id"), schema);
        });
        var reader = storage.Bind(db, "test").Query(query, 10, 1024);
        var target = new Target();
        var keys = new Reader(db, $"(SELECT site AS location FROM {schema}.owner) sites");
        var binding = Materialization.DefinePerInput(new("mapped"), query).PrepareIndex(reader, keys.Keys, target);
        PostgresPerInputIndex<Row[]> Index() => new(db, binding);

        using var missing = Index().WatchMappedThrough<MutableDetail, Owner>();
        var error = await Assert.ThrowsAsync<NotSupportedException>(() => missing.InitializeAsync(ct));
        Assert.Contains("id", error.Message);
        using var worker = Index().WatchMappedThrough<MutableDetail, Owner>(parentKeyColumn: "ticket");
        await worker.InitializeAsync(ct);
        Assert.Equal(1, Assert.Single(target.Values[("g1","A")]).Units);
        await Sql($"UPDATE {schema}.flags SET enabled=false");
        while (await worker.RunOnceAsync(ct)) { }
        Assert.Empty(target.Values[("g1","A")]);
        var receipts = new List<PublicationReceipt<PublicationContext>>();
        PostgresPerInputIndex<Row[]> Tagged() => Index().WatchMappedThrough<MutableDetail, Owner>(d => d.OwnerId, "ticket")
            .CaptureContext<MutableDetail>("detail")
            .ObservePublication("venue", "terminal", (_, receipt, _) =>
            {
                receipts.Add(receipt);
                return Task.CompletedTask;
            });
        using var restarted = Tagged();
        await restarted.InitializeAsync(ct);
        await Sql($"UPDATE {schema}.flags SET enabled=true; UPDATE {schema}.details SET units=3");
        while (await restarted.RunOnceAsync(ct)) { }
        Assert.Equal(3, Assert.Single(target.Values[("g1","A")]).Units);

        Assert.Empty(receipts);
        const string trace = "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01";
        await Sql($"""
            BEGIN; SET LOCAL venue.traceparent='{trace}'; SET LOCAL venue.source_version='rolled';
            UPDATE {schema}.details SET units=4; ROLLBACK;
            """);
        Assert.False(await restarted.RunOnceAsync(ct));
        await Sql($"""
            BEGIN; SET LOCAL venue.traceparent='{trace}'; SET LOCAL venue.source_version='first';
            UPDATE {schema}.details SET units=5; SET LOCAL venue.source_version='last';
            UPDATE {schema}.details SET units=6; COMMIT;
            """);
        var queued = await PostgresPublicationInspection.ReadAsync(db, target.Id.Value, ct);
        Assert.Equal("mapped", queued.Publication);
        Assert.Equal("Active", queued.State);
        Assert.Equal("g1", queued.ActiveGeneration);
        Assert.Contains(queued.IndirectSources, name => name.Contains("details"));
        Assert.Contains(queued.DirectSources, name => name.Contains("owner"));
        Assert.Equal(2, queued.PendingChanges);
        async Task<PublicationExplanation> Explain(string table, string key) =>
            (await PostgresPublicationInspection.ExplainAsync(db, target.Id.Value, table, key, ct)).Explanation!;
        var path = await Explain("details", "x");
        Assert.Equal("ref_id", path.CaptureColumn);
        Assert.Equal("ref_id", queued.CaptureColumns[path.Source]);
        Assert.Equal("A", path.Page);
        Assert.True(path.PendingChange);
        Assert.False(path.PagePending);
        Assert.Equal("Replace", path.ExpectedOperation);
        Assert.Null((await Explain("flags", "x' OR true --")).Page);
        await Assert.ThrowsAsync<ArgumentException>(() => Explain("unknown", "x"));
        using var resumed = Tagged();
        await resumed.InitializeAsync(ct);
        while (await resumed.RunOnceAsync(ct)) { }
        Assert.Equal(new PublicationContext("terminal","detail",trace,"last"), Assert.Single(receipts).Source.Context);
        Assert.Equal(6, Assert.Single(target.Values[("g1","A")]).Units);
        var drained = await PostgresPublicationInspection.ReadAsync(db, target.Id.Value, ct);
        Assert.Equal(0, drained.PendingChanges);
        Assert.Equal(0, drained.PendingInputs);
        Assert.False((await Explain("details", "x")).PendingChange);
        await Sql($"UPDATE {schema}.owner SET site='B'");
        Assert.True((await Explain("owner", "A")).PagePending);
        Assert.True((await Explain("details", "x")).PagePending);
        Assert.Equal("B", (await Explain("details", "x")).Page);
        await Sql($"UPDATE {schema}.details SET units=units");
        await Sql($"INSERT INTO {schema}.details SELECT 'extra-'||n, 1 FROM generate_series(1,1001) n");
        Assert.Null((await Explain("details", "absent")).PendingChange);
        Assert.True((await Explain("details", "x")).PendingChange);
        using var untagged = Index().WatchMappedThrough<MutableDetail, Owner>(parentKeyColumn: "ticket");
        await Assert.ThrowsAsync<InvalidOperationException>(() => untagged.InitializeAsync(ct));

        await Sql($"""
            CREATE OR REPLACE VIEW {schema}.tickets AS SELECT o.ticket AS id, o.site FROM {schema}.owner o
                JOIN {schema}.flags f ON f.ref_id=o.ticket WHERE NOT f.enabled;
            """);
        using var drift = Index().WatchMappedThrough<MutableDetail, Owner>(parentKeyColumn: "ticket");
        await Assert.ThrowsAsync<InvalidOperationException>(() => drift.InitializeAsync(ct));
        await Sql($"""
            CREATE TABLE {schema}.other(ticket text PRIMARY KEY, site text NOT NULL);
            CREATE OR REPLACE VIEW {schema}.tickets AS SELECT o.ticket AS id, o.site FROM {schema}.owner o
                JOIN {schema}.other b ON b.ticket=o.ticket AND b.site=o.site;
            """);
        using var ambiguous = Index().WatchMappedThrough<MutableDetail, Owner>(parentKeyColumn: "ticket");
        await Assert.ThrowsAsync<NotSupportedException>(() => ambiguous.InitializeAsync(ct));
        await Sql($"""
            CREATE OR REPLACE VIEW {schema}.tickets AS SELECT o.ticket AS id, o.site FROM {schema}.owner o
                JOIN {schema}.other b ON b.ticket=o.ticket;
            """);
        using var uncovered = Index().WatchMappedThrough<MutableDetail, Owner>(parentKeyColumn: "ticket");
        var dependency = await Assert.ThrowsAsync<NotSupportedException>(() => uncovered.InitializeAsync(ct));
        Assert.Contains("other", dependency.Message);
        Assert.Contains("ref_id", dependency.Message);
        await Sql($"""
            CREATE FUNCTION {schema}.eligible(text) RETURNS boolean LANGUAGE SQL AS 'SELECT true';
            CREATE OR REPLACE VIEW {schema}.tickets AS SELECT o.ticket AS id, o.site FROM {schema}.owner o
                WHERE {schema}.eligible(o.ticket);
            """);
        using var opaque = Index().WatchMappedThrough<MutableDetail, Owner>(parentKeyColumn: "ticket");
        await Assert.ThrowsAsync<NotSupportedException>(() => opaque.InitializeAsync(ct));
        await Sql($"DROP SCHEMA {schema} CASCADE");
    }

    [NativeFact]
    public async Task MutableLookupFencesPromotionAndResolvesMovesAfterCommit()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var schema = "move_" + Guid.NewGuid().ToString("N");
        var owner = $"{schema}.owner";
        var leaf = $"{schema}.leaf";
        var extra = $"{schema}.extra";
        async Task Sql(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync(ct);
        }
        await Sql($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {owner}(id text NOT NULL, location text NOT NULL);
            CREATE TABLE {leaf}(owner_id text NOT NULL, units int);
            CREATE TABLE {extra}(owner_id text NOT NULL, bonus int);
            INSERT INTO {owner} VALUES ('x','A');
            INSERT INTO {leaf} VALUES ('x',1);
            INSERT INTO {extra} VALUES ('x',0);
            """);
        var q = RelationQuery.Expression();
        var location = q.Parameter<string>("location");
        var query = q.Source<Owner>().Where(o => o.Location == location.Value)
            .Join(q.Source<MutableDetail>(), (o,d) => o.Id == d.OwnerId)
            .Select((o,d) => new Row(d.Units)).BuildArrayQuery(new("test/mutable"), new("Rows"), location);
        var reader = new Reader(db, $"""
            (SELECT location, units + coalesce(bonus,0) AS units FROM {owner} o
             JOIN {leaf} l ON o.id=l.owner_id LEFT JOIN {extra} e ON e.owner_id=o.id) joined
            """, query);
        var target = new Target();
        var binding = Materialization.DefinePerInput(new("pages"), query).PrepareIndex(reader, reader.Keys, target);
        PostgresPerInputIndex<Row[]> Worker() => new PostgresPerInputIndex<Row[]>(db, binding)
            .Watch<Owner>(new(schema, "owner"))
            .WatchThroughMutable<MutableDetail, Owner>(new(schema, "leaf"), "owner_id", "id", new SqlQualifiedTable(schema, "extra"))
            .PublishOnDemand(_ => false);
        using var unbound = new PostgresPerInputIndex<Row[]>(db, binding);
        Assert.Throws<InvalidOperationException>(() => unbound.WatchThroughMutable<MutableDetail, Owner>(
            new(schema, "leaf"), "owner_id", "id"));
        using var invalid = Worker();
        await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => invalid.InitializeAsync(ct));
        await Sql($"ALTER TABLE {owner} ADD PRIMARY KEY(id)");
        using var worker = Worker();
        await worker.InitializeAsync(ct);
        await worker.RequestPublicationAsync(ct);
        await worker.RunOnceAsync(ct); // Prepare.
        await worker.RunOnceAsync(ct); // Baseline A.
        await worker.RunOnceAsync(ct); // Persist promotion intent.

        await using var writer = await db.OpenConnectionAsync(ct);
        async Task Write(string statement)
        {
            await using var command = new NpgsqlCommand(statement, writer);
            await command.ExecuteNonQueryAsync(ct);
        }
        await Write($"BEGIN; UPDATE {extra} SET bonus=2");
        var promotion = worker.RunOnceAsync(ct);
        await using (var blocked = db.CreateCommand($"SELECT EXISTS(SELECT FROM pg_locks WHERE relation='{extra}'::regclass AND NOT granted)"))
            while (await blocked.ExecuteScalarAsync(ct) is false)
                await Task.Delay(10, ct);
        await Write("COMMIT");
        await promotion;
        Assert.Null(target.Active);
        while (await worker.RunOnceAsync(ct)) { }
        Assert.Equal(3, Assert.Single(target.Values[("g1","A")]).Units);

        // The leaf writer queues x before the move. Resolving during its trigger
        // against the old assignment would leave B stale after the writer commits.
        await Write($"BEGIN; UPDATE {leaf} SET units=7");
        await Sql($"UPDATE {owner} SET location='B'");
        while (await worker.RunOnceAsync(ct)) { }
        Assert.Empty(target.Values[("g1","A")]);
        Assert.Equal(3, Assert.Single(target.Values[("g1","B")]).Units);
        await Write("COMMIT");
        target.LoseReplaceAck = true;
        await Assert.ThrowsAsync<IOException>(() => worker.RunOnceAsync(ct));
        target.Values.Clear();
        using var restarted = Worker();
        await restarted.InitializeAsync(ct);
        async Task Drain()
        {
            while (await restarted.RunOnceAsync(ct)) { }
        }
        await Drain();
        Assert.Equal(9, Assert.Single(target.Values[("g1","B")]).Units);
        await Sql($"BEGIN; DELETE FROM {leaf}; ROLLBACK");
        Assert.False(await restarted.RunOnceAsync(ct));
        await Sql($"UPDATE {leaf} SET owner_id='late'");
        await Drain();
        Assert.Empty(target.Values[("g1","B")]);
        await Sql($"INSERT INTO {owner} VALUES ('late','C')");
        await Drain();
        Assert.Equal(7, Assert.Single(target.Values[("g1","C")]).Units);
        await Sql($"TRUNCATE {leaf}");
        await Drain();
        Assert.Empty(target.Values[("g1","C")]);
        await Sql($"ALTER TABLE {extra} DISABLE TRIGGER USER");
        using var broken = Worker();
        var drift = await Assert.ThrowsAsync<InvalidOperationException>(() => broken.InitializeAsync(ct));
        Assert.Contains("Capture triggers", drift.Message);
        await Sql($"DROP SCHEMA {schema} CASCADE");
    }

    [NativeFact]
    public async Task CapturesOldAndNewParentsAndDiscardsRolledBackWrites()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var parent = "p_" + Guid.NewGuid().ToString("N");
        var leaf = "l_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {parent}(location text, units int); "
            + $"INSERT INTO {parent} VALUES ('A',1),('B',2),('U',3); CREATE TABLE {leaf}(parent_location text)");
        await setup.ExecuteNonQueryAsync();
        var q = RelationQuery.Expression();
        var location = q.Parameter<string>("location");
        var stocks = q.Source<Stock>().Where(s => s.Location == location.Value);
        var details = q.Source<Detail>();
        var query = stocks.Join(details, (s,d) => s.Location == d.ParentLocation)
            .Select((s,d) => new Row(s.Units)).BuildArrayQuery(new("test/join"), new("Rows"), location);
        var reader = new Reader(db, parent, query);
        var target = new Target();
        var binding = Materialization.DefinePerInput(new("pages"), query).PrepareIndex(reader, reader.Keys, target);
        Assert.Equal(new("ParentLocation","Location","Location"), binding.JoinKey<Detail, Stock>());
        Assert.Throws<NotSupportedException>(() => binding.JoinKey<Stock, Detail>());
        using var worker = new PostgresPerInputIndex<Row[]>(db, binding).Fixed<Stock>()
            .WatchThrough<Detail, Stock>(new("public", leaf), new("public", parent));
        await worker.InitializeAsync();
        target.Values.Clear();
        await using var change = db.CreateCommand($"INSERT INTO {leaf} VALUES ('A'); UPDATE {leaf} SET parent_location='B'");
        await change.ExecuteNonQueryAsync();
        var routed = await PostgresPublicationInspection.ExplainAsync(db, target.Id.Value, leaf, "B");
        Assert.Equal("Fixed", routed.Explanation!.Route);
        Assert.True(routed.Explanation.PagePending);
        await using var rollback = db.CreateCommand($"BEGIN; UPDATE {leaf} SET parent_location='U'; ROLLBACK");
        await rollback.ExecuteNonQueryAsync();
        while (await worker.RunOnceAsync()) { }
        Assert.Equal(["A","B"], target.Values.Keys.Select(k => k.Item2).Order());
        target.Values.Clear();
        await using var truncate = db.CreateCommand($"TRUNCATE {leaf}");
        await truncate.ExecuteNonQueryAsync();
        while (await worker.RunOnceAsync()) { }
        Assert.Equal("B", Assert.Single(target.Values.Keys).Item2);
    }

    [NativeFact]
    public async Task ReplicatedWritesEnrollOnlyThisPublicationsTriggersAcrossReattach()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "s_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {table}(location text PRIMARY KEY,units int NOT NULL); "
            + $"INSERT INTO {table} VALUES('A',1); CREATE FUNCTION {table}_ordinary() RETURNS trigger LANGUAGE plpgsql "
            + "AS $$ BEGIN RAISE EXCEPTION 'ordinary trigger reached in replica session'; END $$; "
            + $"CREATE TRIGGER ordinary AFTER UPDATE ON {table} FOR EACH ROW EXECUTE FUNCTION {table}_ordinary()");
        await setup.ExecuteNonQueryAsync();
        var reader = new Reader(db, table);
        var target = new Target();
        var localOnly = new Target();
        PostgresPerInputIndex<Row[]> Build(Target t) =>
            new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new("pages"), reader.Definition)
                .PrepareIndex(reader, reader.Keys, t)).Watch<Stock>(new("public", table));
        using var existing = Build(target);
        using var second = Build(localOnly);
        await existing.InitializeAsync();
        await second.InitializeAsync();
        using var enrolled = Build(target).IncludeReplicatedWrites();
        await enrolled.InitializeAsync();
        Assert.Throws<InvalidOperationException>(() => enrolled.IncludeReplicatedWrites());
        using var restarted = Build(target);
        await restarted.InitializeAsync();
        await using var apply = db.CreateCommand($"BEGIN; SET LOCAL session_replication_role=replica; UPDATE {table} SET units=2; COMMIT");
        await apply.ExecuteNonQueryAsync();
        Assert.True(await restarted.RunOnceAsync());
        Assert.Equal(2, Assert.Single(target.Values[("g1","A")]).Units);
        Assert.False(await second.RunOnceAsync());
        await using var truncate = db.CreateCommand($"BEGIN; SET LOCAL session_replication_role=replica; TRUNCATE {table}; COMMIT");
        await truncate.ExecuteNonQueryAsync();
        Assert.True(await restarted.RunOnceAsync());
        Assert.Empty(target.Values[("g1","A")]);
        Assert.False(await second.RunOnceAsync());
    }

    [NativeFact]
    public async Task OppositeMovesEnqueueTheirKeysInTheSameOrder()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var parent = "p_" + Guid.NewGuid().ToString("N");
        var leaf = "l_" + Guid.NewGuid().ToString("N");
        await using var setup = db.CreateCommand($"CREATE TABLE {parent}(location text, units int); "
            + $"INSERT INTO {parent} VALUES ('A',1),('C',2); CREATE TABLE {leaf}(id int PRIMARY KEY,parent_location text); "
            + $"INSERT INTO {leaf} VALUES(1,'A'),(2,'C')");
        await setup.ExecuteNonQueryAsync();
        var q = RelationQuery.Expression();
        var location = q.Parameter<string>("location");
        var stocks = q.Source<Stock>().Where(s => s.Location == location.Value);
        var query = stocks.Join(q.Source<Detail>(), (s,d) => s.Location == d.ParentLocation)
            .Select((s,d) => new Row(s.Units)).BuildArrayQuery(new("test/opposite"), new("Rows"), location);
        var reader = new Reader(db, parent, query);
        var target = new Target();
        using var worker = new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new("pages"), query)
            .PrepareIndex(reader, reader.Keys, target)).Fixed<Stock>()
            .WatchThrough<Detail, Stock>(new("public", leaf), new("public", parent));
        await worker.InitializeAsync();
        target.Values.Clear();

        // Pause writer one immediately before it queues C. Writer two will then either
        // hold C while waiting for A (old order), or wait on A before touching C.
        await using var one = await db.OpenConnectionAsync();
        await using var two = await db.OpenConnectionAsync();
        await using var gate = await db.OpenConnectionAsync();
        var dirtySchema = await new NpgsqlCommand($"SELECT n.nspname FROM pg_trigger t "
            + $"JOIN pg_proc p ON p.oid=t.tgfoid JOIN pg_namespace n ON n.oid=p.pronamespace "
            + $"WHERE t.tgrelid='{leaf}'::regclass AND (t.tgtype::int & 1)=1", gate).ExecuteScalarAsync();
        var key = one.ProcessID;
        await using var install = new NpgsqlCommand($"""
            CREATE FUNCTION {dirtySchema}.pause_writer() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF pg_backend_pid()={one.ProcessID} AND NEW.key='C' THEN
                    PERFORM pg_advisory_xact_lock({key});
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER pause BEFORE INSERT ON {dirtySchema}.dirty
                FOR EACH ROW EXECUTE FUNCTION {dirtySchema}.pause_writer();
            SELECT pg_advisory_lock({key});
            """, gate);
        await install.ExecuteNonQueryAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task WaitUntilBlocked(int pid)
        {
            await using var check = db.CreateCommand($"SELECT cardinality(pg_blocking_pids({pid}))>0");
            while (await check.ExecuteScalarAsync(deadline.Token) is false)
                await Task.Delay(10, deadline.Token);
        }
        await using var forward = new NpgsqlCommand($"UPDATE {leaf} SET parent_location='C' WHERE id=1", one);
        await using var reverse = new NpgsqlCommand($"UPDATE {leaf} SET parent_location='A' WHERE id=2", two);
        var first = forward.ExecuteNonQueryAsync(deadline.Token);
        await WaitUntilBlocked(one.ProcessID);
        var second = reverse.ExecuteNonQueryAsync(deadline.Token);
        try { await WaitUntilBlocked(two.ProcessID); }
        finally { await new NpgsqlCommand($"SELECT pg_advisory_unlock({key})", gate).ExecuteNonQueryAsync(); }
        var changed = await Task.WhenAll(first, second);
        Assert.Equal([1, 1], changed);
        while (await worker.RunOnceAsync(deadline.Token)) { }
        Assert.Equal(["A","C"], target.Values.Keys.Select(k => k.Item2).Order());
    }

    [NativeFact]
    public async Task RetainsPausedCheckpointAndReplaysAcknowledgedEffectsAcrossWorkerRestart()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "s_" + Guid.NewGuid().ToString("N");
        await Sql($"CREATE TABLE {table}(location text PRIMARY KEY,units int NOT NULL); INSERT INTO {table} VALUES('A',1),('B',2)");
        var source = new Reader(db, table);
        var first = new Target();
        var other = new Target();
        PostgresPerInputIndex<Row[]> Build(Target target, string id = "pages") =>
            new PostgresPerInputIndex<Row[]>(db, Materialization.DefinePerInput(new(id), source.Definition)
                .PrepareIndex(source, source.Keys, target)).Watch<Stock>(new SqlQualifiedTable("public", table));

        using var worker = Build(first);
        await worker.InitializeAsync();
        Assert.Equal("g1", first.Active);
        using var isolated = Build(other);
        await isolated.InitializeAsync();
        Assert.True(await worker.BeginAsync(20));
        Assert.False(await worker.BeginAsync(20));
        first.LoseReplaceAck = true;
        await Assert.ThrowsAsync<IOException>(() => worker.RunOnceAsync());
        Assert.Equal(0, (await worker.StatusAsync()).Completed);
        Assert.True(await worker.RunOnceAsync());
        Assert.True(await worker.SetRateAsync(0));
        var paused = await worker.StatusAsync();
        Assert.Equal(1, paused.Completed);
        await Sql($"UPDATE {table} SET location='C', units=3 WHERE location='A'");
        using var restarted = Build(first);
        await restarted.InitializeAsync();
        Assert.Equal(paused, await restarted.StatusAsync());
        while (await restarted.RunOnceAsync()) { }
        Assert.Empty(first.Values[("g1", "A")]);
        Assert.Equal(3, Assert.Single(first.Values[("g2", "C")]).Units);
        Assert.Equal(paused, await restarted.StatusAsync());
        Assert.Null((await isolated.StatusAsync()).Building);
        using var drift = Build(first, "different");
        await Assert.ThrowsAsync<InvalidOperationException>(() => drift.InitializeAsync());

        Assert.True(await restarted.SetRateAsync(1000));
        first.LosePromotionAck = true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (true)
            {
                await restarted.RunOnceAsync(deadline.Token);
                await Task.Delay(1, deadline.Token);
            }
        });
        Assert.Equal("g2", first.Active);
        Assert.False(await restarted.SetRateAsync(0));
        Assert.Equal(1, (await restarted.StatusAsync()).Active);
        using var recovered = Build(first);
        await recovered.InitializeAsync();
        Assert.True(await recovered.RunOnceAsync());
        Assert.Equal(2, (await recovered.StatusAsync()).Active);
        Assert.False(await recovered.SetRateAsync(1));
        Assert.Equal("g1", other.Active);
        await Sql($"TRUNCATE {table}");
        while (await recovered.RunOnceAsync()) { }
        Assert.Empty(first.Values[("g2", "B")]);
        Assert.Empty(first.Values[("g2", "C")]);

        async Task Sql(string sql)
        {
            await using var cmd = db.CreateCommand(sql);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
