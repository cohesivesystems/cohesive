using Cohesive.Adapters.AspNet.Services;
using Cohesive.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Relations.Authoring;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

internal enum Cancellation { Applied, Replay, Conflict }

internal sealed partial class OrderCommands : QueryModel
{
    internal sealed record Line(string Id, string Tenant, string Sku, int Remaining, int Cancelled);

    internal readonly DomainEntity<Line> Lines = new DomainModelBuilder().Entity<Line>("shop/line");
    readonly Transition<Line, Unit, Cancellation> Cancel;
    readonly Transition<Stock, Line, bool> Credit;

    internal readonly ProcessQuery<string, Stock[]> Balance;

    internal readonly ProcessQuery<string, Stock> SingleStock;
    internal readonly ProcessQuery<string, QueryMatch<Stock>> StockMatch;
    internal readonly ProcessQuery<string, QueryMatch<Line>> LineMatch;

    internal OrderCommands(long maximumBytes = 4096)
    {
        var balance = Queries.WithInput<string>("sku").Array("shop/balance-query", (q, sku) =>
            q.Source(Stocks).Where(s => s.Tenant == "local" && s.Id == sku.Value)
                .Select(s => new Stock(s.Id, s.Tenant, s.Units)));
        Balance = new(balance, new("1"), 1, 4096, Cohesive.Relations.Execution.RelationQueryConsistency.SingleSnapshot);
        LineMatch = ProcessQuery.Match(Queries.WithInput<string>("sku").Array("shop/lines-by-sku", (q, sku) =>
            q.Source(Lines).Where(l => l.Tenant == "local" && l.Sku == sku.Value)
                .Select(l => new Line(l.Id, l.Tenant, l.Sku, l.Remaining, l.Cancelled))), new("1"), maximumBytes);
        var matches = Queries.WithInput<string>("key").Array("shop/matches", (q, key) =>
            q.Source(Stocks).Where(s => s.Tenant == "local" && (s.Id == key.Value || s.Tenant == key.Value))
                .Select(s => new Stock(s.Id, s.Tenant, s.Units)));
        StockMatch = ProcessQuery.Match(matches, new("1"), maximumBytes);
        SingleStock = ProcessQuery.ExactlyOne(matches, new("1"), maximumBytes);
        Cancel = Lines.Transition<Cancellation>(new("shop/cancel"), new("1"), t => t
            .Requires(o => o.Cancelled == 0, _ => Cancellation.Replay)
            .Requires(o => o.Remaining > 0, _ => Cancellation.Conflict)
            .Set(new("record"), o => o.Cancelled, (o, _) => o.Remaining)
            .Set(o => o.Remaining, 0).Return(Cancellation.Applied));
        Credit = Stocks.Transition<Line, bool>(new("shop/credit"), new("1"), t => t
            .Requires((s, line) => s.Units >= 0 && line.Remaining > 0, (_, _) => false)
            .Set(new("credit"), s => s.Units, (s, line) => s.Units + line.Remaining).Return(true));
    }

    void Declare()
    {
        Process.Atomic<string, Admission>("CancelRemainder", async (process, id) =>
        {
            var line = await process.PointRead(Lines, id);
            if (line.Entity == null)
                return Admission.Missing;
            var outcome = await process.TryTransition(Cancel, id);
            if (outcome == Cancellation.Replay)
                return Admission.Accepted;
            if (outcome != Cancellation.Applied)
                return Admission.Conflict;
            await process.Transition(Stocks.Mutation<Line>("shop/credit",
                static (s, line) => s.Units >= 0 && line.Remaining > 0,
                static t => t.Set(new("credit"), s => s.Units, (s, line) => s.Units + line.Remaining)),
                line.Entity.Sku, process.RequireValue(line.Entity));
            return Admission.Accepted;
        }, id: "shop/cancel-remainder");

        Process.Atomic<string, Admission>("NamedCancellation", async (process, id) =>
        {
            var line = await process.PointRead(Lines, id);
            if (line.Entity == null)
                return Admission.Missing;
            var outcome = await process.TryTransition(Cancel, id);
            if (outcome == Cancellation.Replay)
                return Admission.Accepted;
            if (outcome != Cancellation.Applied)
                return Admission.Conflict;
            await process.Transition(Credit, line.Entity.Sku, process.RequireValue(line.Entity));
            return Admission.Accepted;
        }, id: "shop/cancel-remainder");

        Process.Atomic<string, Stock[]>("ReserveAndRead", async (process, sku) =>
        {
            var reserved = await process.Transition(Reserve, sku);
            var balance = await process.Query(Balance, sku);
            return balance;
        });

        Process.Atomic<string, QueryMatch<Line>>("ReserveAndMatch", async (process, sku) =>
        {
            var reserved = await process.Transition(Reserve, "sku");
            var result = await process.Query(LineMatch, sku);
            return result;
        });

        #region Match
        Process.Atomic<string, Admission>("ClassifyStock", async (process, key) =>
        {
            var match = await process.Query(StockMatch, key);
            if (match.IsAmbiguous)
                return Admission.Conflict;
            if (match.Row == null)
                return Admission.Missing;
            var units = match.Row.Units;
            if (units < 0)
                return Admission.Conflict;
            return Admission.Accepted;
        });
        #endregion Match

        Process.Atomic<string, Stock>("ReserveAndReadOne", async (process, key) =>
        {
            var reserved = await process.Transition(Reserve, "sku");
            var stock = await process.Query(SingleStock, key);
            return stock;
        });

        Process.Atomic<string, bool>("ConfirmOrder", async (process, input) =>
        {
            var reserved = await process.Transition(Reserve, "sku");
            var confirmed = await process.TryTransition(Confirm, input);
            return confirmed;
        }, id: "shop/try-confirm");
    }
}

public sealed class AtomicLambdaTests
{
    [Fact]
    public void LambdaSharesTheClassContract()
    {
        var commands = new OrderCommands();
        var model = commands.ConfirmOrder;
        Assert.Same(model, commands.ConfirmOrder);
        Assert.Same(model.Definition, model.Definition);
        Assert.Equal(new TryConfirm().Definition.Reference, model.Definition.Reference);
        Assert.Equal(2, model.Dependencies.Length);
        Assert.Equal(ProcessIsolation.ReadCommitted, commands.CancelRemainder.Definition.Definition.AtomicIsolation);
        Assert.Equal(3, commands.CancelRemainder.Dependencies.Length);
    }

    [Fact]
    public void InlineCreditPreservesProcessAndTransitionReferences()
    {
        var commands = new OrderCommands();
        var inline = commands.CancelRemainder;
        var named = commands.NamedCancellation;
        Assert.Equal(named.Definition.Reference, inline.Definition.Reference);
        Assert.Equal(named.Dependencies.Select(d => d.Reference), inline.Dependencies.Select(d => d.Reference));
    }

    sealed class AttemptClock : TimeProvider
    {
        public long Now { get; set; }
        public override long GetTimestamp() => Now;
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ConflictRetriesRestartTheWholeTransactionOnlyForKnownAborts()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "retry_" + Guid.NewGuid().ToString("N");
        var commands = new OrderCommands();
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", table)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build()))
            .Bind(db, authority: "shop");
        var grants = 0;
        var command = storage.PrepareAtomic(commands.ReserveAndRead, new("shop", "local"),
            (_, _) =>
            {
                grants++;
                return ValueTask.FromResult(true);
            }, TimeSpan.FromSeconds(5),
            authorizeQuery: (_, _, _) => ValueTask.FromResult(true));
        Assert.Throws<ArgumentOutOfRangeException>(() => command.WithConflictRetries(0));
        var retry = command.WithConflictRetries(maxAttempts: 2);
        try
        {
            // The sequence survives rollback. Force errors during commit after a real write and read.
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('sku','local',7,0);
                CREATE SEQUENCE {table}_attempt;
                CREATE FUNCTION {table}_abort() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE n bigint := nextval('{table}_attempt');
                BEGIN
                    IF n IN (1,2,4,5) THEN RAISE EXCEPTION 'serialization' USING ERRCODE='40001'; END IF;
                    IF n=6 THEN RAISE EXCEPTION 'ordinary failure'; END IF;
                    IF n=7 THEN RAISE EXCEPTION 'deadlock' USING ERRCODE='40P01'; END IF;
                    RETURN NEW;
                END; $$;
                CREATE CONSTRAINT TRIGGER abort AFTER UPDATE ON {table} DEFERRABLE INITIALLY DEFERRED
                    FOR EACH ROW EXECUTE FUNCTION {table}_abort();
                """);
            await setup.ExecuteNonQueryAsync();
            var context = OperationContext.Create();
            await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => command.ExecuteAsync(context, "sku").AsTask());
            var initialGrants = grants;
            Assert.True(initialGrants > 0);
            var success = await retry.ExecuteAsync(context, "sku");
            Assert.Equal(6, Assert.Single(success.RequireResult()).Units);
            Assert.Equal(3 * initialGrants, grants);
            var exhausted = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => retry.ExecuteAsync(context, "sku").AsTask());
            Assert.Equal("40001", Assert.IsType<PostgresException>(exhausted.InnerException).SqlState);
            var ordinary = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => retry.ExecuteAsync(context, "sku").AsTask());
            Assert.Equal("P0001", Assert.IsType<PostgresException>(ordinary.InnerException).SqlState);
            var recovered = await retry.ExecuteAsync(context, "sku");
            Assert.Equal(5, Assert.Single(recovered.RequireResult()).Units);
            await using var state = db.CreateCommand($"SELECT units FROM {table}");
            Assert.Equal(5, await state.ExecuteScalarAsync());

            // A failed attempt cannot reset the deadline or replay a connection fault.
            var clock = new AttemptClock();
            var calls = 0;
            var failure = storage.PrepareAtomic(commands.ReserveAndRead, new("shop", "local"),
                (_, _) =>
                {
                    calls++;
                    if (calls == 1)
                    {
                        clock.Now += clock.TimestampFrequency * 6;
                        throw new PostgresException("conflict", "ERROR", "ERROR", "40001");
                    }
                    throw new NpgsqlException("connection lost");
                }, TimeSpan.FromSeconds(5), authorizeQuery: (_, _, _) => ValueTask.FromResult(true))
                .WithConflictRetries(3);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                failure.ExecuteAsync(OperationContext.Create(timeProvider: clock), "sku").AsTask());
            Assert.Equal(1, calls);
            var ambiguous = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                failure.ExecuteAsync(context, "sku").AsTask());
            Assert.IsType<NpgsqlException>(ambiguous.InnerException);
            Assert.Equal(2, calls);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                failure.ExecuteAsync(context.WithCancellationToken(cancellation.Token), "sku").AsTask());
            Assert.Equal(2, calls);
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {table}; DROP FUNCTION IF EXISTS {table}_abort(); DROP SEQUENCE IF EXISTS {table}_attempt;");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task StreamAppendAndInventoryCreditShareAtomicScope()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var lines = "lines_" + Guid.NewGuid().ToString("N");
        var commands = new OrderCommands();
        var placements = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.TransitionReceipts(new("public", stock + "_receipts", "local"));
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(EntityRuntime.For(commands.Lines).EventSourced(), PostgresEntityRepositoryMapping.For(commands.Lines).Table("public", lines)
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Sku, "sku")
                .Column(o => o.Remaining, "remaining").Column(o => o.Cancelled, "cancelled").Build());
        });
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {lines}(id text, tenant text, sku text, remaining integer, cancelled integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('sku','local',7,0), ('blocked','local',-1,0);
                INSERT INTO {lines} VALUES ('one','local','sku',2,0,0), ('two','local','blocked',2,0,0), ('done','local','sku',0,0,0);
                """);
            await setup.ExecuteNonQueryAsync();
            var storage = await placements.BindAsync(db, "shop");
            var command = storage.PrepareAtomic(commands.CancelRemainder, new InteractionAuthorityScope("shop", "local"),
                (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5), receipts: AtomicReceiptPolicy.StateOnly);
            async Task Expect(string id, Admission expected)
            {
                var result = await command.ExecuteAsync(OperationContext.Create(), id);
                Assert.False(result.IsTransitionRejected);
                Assert.Equal(expected, result.RequireResult());
            }
            await Task.WhenAll(Expect("one", Admission.Accepted), Expect("one", Admission.Accepted));
            var refusal = await command.ExecuteAsync(OperationContext.Create(), "two");
            Assert.True(refusal.IsTransitionRejected);
            Assert.Throws<InvalidOperationException>(() => refusal.RequireResult());
            await using var counts = db.CreateCommand($"""
                SELECT string_agg(subject || '/' || position, ',' ORDER BY subject, position)
                FROM {lines}__events
                """);
            Assert.Equal("done/1,one/1,one/2,two/1", await counts.ExecuteScalarAsync());
            await using var balance = db.CreateCommand($"SELECT units FROM {stock} WHERE id='sku'");
            Assert.Equal(9, await balance.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {lines}, {stock}, {lines}__events; DROP FUNCTION IF EXISTS {lines}__events()");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CancellationCreditsOnceAndRollsBackOnRefusal()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var lines = "lines_" + Guid.NewGuid().ToString("N");
        var commands = new OrderCommands();
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.TransitionReceipts(new("public", stock + "_receipts", "local"));
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(commands.Lines, PostgresEntityRepositoryMapping.For(commands.Lines).Table("public", lines)
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Sku, "sku")
                .Column(o => o.Remaining, "remaining").Column(o => o.Cancelled, "cancelled").Build());
        }).Bind(db, authority: "shop");
        var scope = new InteractionAuthorityScope("shop", "local");
        var read = commands.ReserveAndRead;
        Assert.Throws<NotSupportedException>(() => storage.BindAtomic(read.Definition, scope, read.Dependencies,
            (_, _) => ValueTask.FromResult(true), authorizeQuery: (_, _, _) => ValueTask.FromResult(true)));
        Assert.Throws<ArgumentException>(() => storage.BindAtomic(read.Definition, scope, read.Dependencies,
            (_, _) => ValueTask.FromResult(true), receipts: AtomicReceiptPolicy.StateOnly));
        var timeout = TimeSpan.FromSeconds(5);
        PreparedAtomicProcess<string, Stock[]> BindRead(bool grant) => storage.PrepareAtomic(read, scope,
            (_, _) => ValueTask.FromResult(true), timeout, authorizeQuery: (_, reference, input) =>
                ValueTask.FromResult(grant && reference == commands.Balance.Reference && input.Value?.GetRequiredString() == "sku"),
            receipts: AtomicReceiptPolicy.StateOnly);
        var model = commands.CancelRemainder;
        Assert.Throws<ArgumentOutOfRangeException>(() => storage.PrepareAtomic(model, scope,
            (_, _) => ValueTask.FromResult(true), TimeSpan.Zero));
        var command = storage.PrepareAtomic(model, scope, (_, _) => ValueTask.FromResult(true), timeout,
            receipts: AtomicReceiptPolicy.StateOnly);
        await using var app = WebApplication.CreateBuilder().Build();
        void Map(params Admission[] outcomes) =>
            app.MapAtomicPost("/orders/{id}", command, "cancel", "1", "orders.cancel",
                (_, _) => ValueTask.FromResult(true), Admission.Missing, Admission.Conflict, "Conflict",
                "balance", (_, _) => Task.FromResult(Results.Ok()), [200], outcomes);
        Assert.Throws<ArgumentException>(() => Map());
        Assert.Throws<ArgumentException>(() => Map(Admission.Accepted, Admission.Missing));
        Assert.Throws<ArgumentException>(() => Map(Admission.Accepted, (Admission)999));
        Map(Admission.Accepted);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(x => x.Endpoints).Single();
        var docs = endpoint.Metadata.GetRequiredMetadata<AtomicPostDocuments>();
        Assert.True(ServiceDefinitionDocuments.ValidateAndProject(docs.Service, out var service).IsValid);
        Assert.Equal(command.Document.Reference, docs.Process.Reference);
        Assert.Equal(command.Document.Reference, Assert.Single(service!.GetDefinitionDependencies()));
        Assert.Equal(timeout, Assert.IsType<ServiceAtomicPostOperation>(Assert.Single(service.Operations)).Execution.Timeout);
        var cancelled = OperationContext.Create(cancellationToken: new CancellationToken(canceled: true));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => command.ExecuteAsync(cancelled, "one").AsTask());
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {lines}(id text, tenant text, sku text, remaining integer, cancelled integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('sku','local',7,0), ('blocked','local',-1,0);
                INSERT INTO {lines} VALUES ('one','local','sku',2,0,0), ('two','local','blocked',2,0,0), ('done','local','sku',0,0,0);
                """);
            await setup.ExecuteNonQueryAsync();
            async Task Expect(string id, Admission expected)
            {
                var result = await command.ExecuteAsync(OperationContext.Create(), id);
                Assert.False(result.IsTransitionRejected);
                Assert.Equal(expected, result.RequireResult());
            }
            PreparedAtomicProcess<string, Stock> PrepareSingle(OrderCommands owner) =>
                storage.PrepareAtomic(owner.ReserveAndReadOne, scope, (_, _) => ValueTask.FromResult(true), timeout,
                    authorizeQuery: (_, reference, _) => ValueTask.FromResult(reference == owner.SingleStock.Reference),
                    receipts: AtomicReceiptPolicy.StateOnly);
            PreparedAtomicProcess<string, Admission> Classifier(OrderCommands owner, bool allow = true) =>
                storage.PrepareAtomic(owner.ClassifyStock, scope, (_, _) => ValueTask.FromResult(true), timeout,
                    authorizeQuery: (_, reference, _) => ValueTask.FromResult(allow && reference == owner.StockMatch.Reference),
                    receipts: AtomicReceiptPolicy.StateOnly);
            var classify = Classifier(commands);
            Assert.NotEqual(commands.SingleStock.Reference, commands.StockMatch.Reference);
            Assert.Equal(2, commands.StockMatch.MaximumRows);
            foreach (var (key, expected) in new[] { ("missing", Admission.Missing), ("sku", Admission.Accepted),
                ("blocked", Admission.Conflict), ("local", Admission.Conflict) })
                Assert.Equal(expected, (await classify.ExecuteAsync(OperationContext.Create(), key)).RequireResult());
            await using (var extra = db.CreateCommand($"INSERT INTO {stock} SELECT 'extra'||i,'local',1,0 FROM generate_series(1,100) i"))
                await extra.ExecuteNonQueryAsync();
            Assert.Equal(Admission.Conflict, (await classify.ExecuteAsync(OperationContext.Create(), "local")).RequireResult());
            var forbidden = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                Classifier(commands, false).ExecuteAsync(OperationContext.Create(), "sku").AsTask());
            Assert.IsType<UnauthorizedAccessException>(forbidden.InnerException);
            var tooLarge = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                Classifier(new OrderCommands(1)).ExecuteAsync(OperationContext.Create(), "local").AsTask());
            Assert.IsType<PostgresNpgsqlResultByteLimitExceededException>(tooLarge.InnerException);
            PreparedAtomicProcess<string, QueryMatch<OrderCommands.Line>> ReserveThenMatch(OrderCommands owner) =>
                storage.PrepareAtomic(owner.ReserveAndMatch, scope, (_, _) => ValueTask.FromResult(true), timeout,
                    authorizeQuery: (_, reference, _) => ValueTask.FromResult(reference == owner.LineMatch.Reference),
                    receipts: AtomicReceiptPolicy.StateOnly);
            var aborted = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                ReserveThenMatch(new OrderCommands(1)).ExecuteAsync(OperationContext.Create(), "sku").AsTask());
            Assert.IsType<PostgresNpgsqlResultByteLimitExceededException>(aborted.InnerException);
            // The failed probe must roll back the preceding reservation.
            await using (var check = db.CreateCommand($"SELECT units FROM {stock} WHERE id='sku'"))
                Assert.Equal(7, await check.ExecuteScalarAsync());
            var single = PrepareSingle(commands);
            foreach (var key in new[] { "missing", "local" })
            {
                var mismatch = await single.ExecuteAsync(OperationContext.Create(), key);
                Assert.True(mismatch.IsCardinalityMismatch);
                Assert.False(mismatch.IsTransitionRejected);
                Assert.Throws<InvalidOperationException>(() => mismatch.RequireResult());
            }
            var limited = new OrderCommands(maximumBytes: 1);
            Assert.NotEqual(limited.SingleStock.Reference, commands.SingleStock.Reference);
            var overflow = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                PrepareSingle(limited).ExecuteAsync(OperationContext.Create(), "sku").AsTask());
            Assert.IsType<PostgresNpgsqlResultByteLimitExceededException>(overflow.InnerException);
            var accepted = await single.ExecuteAsync(OperationContext.Create(), "sku");
            Assert.Equal(6, accepted.RequireResult().Units);
            var denied = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                BindRead(false).ExecuteAsync(OperationContext.Create(), "sku").AsTask());
            Assert.IsType<UnauthorizedAccessException>(denied.InnerException);
            var observed = await BindRead(true).ExecuteAsync(OperationContext.Create(), "sku");
            Assert.Equal(5, Assert.Single(observed.RequireResult()).Units);
            await Expect("missing", Admission.Missing);
            await Expect("done", Admission.Conflict);
            await Task.WhenAll(Expect("one", Admission.Accepted), Expect("one", Admission.Accepted));
            await Expect("one", Admission.Accepted);
            var refusal = await command.ExecuteAsync(OperationContext.Create(), "two");
            Assert.True(refusal.IsTransitionRejected);
            Assert.Throws<InvalidOperationException>(() => refusal.RequireResult());
            var failed = refusal.Execution;
            Assert.Equal(ProcessActivationDisposition.Failed, failed.Decision.Disposition);
            Assert.Contains(failed.Evidence.CompletedOperations.Values,
                op => op.Failure?.Code == "processes.atomic.transitionRejected");
            await using var state = db.CreateCommand($"""
                SELECT string_agg(l.id || '/' || remaining || '/' || cancelled || '/' || units, ',' ORDER BY l.id)
                FROM {lines} l JOIN {stock} s ON l.sku = s.id
                """);
            Assert.Equal("done/0/0/7,one/0/2/7,two/2/0/-1", await state.ExecuteScalarAsync());
            var duplicate = await ReserveThenMatch(commands).ExecuteAsync(OperationContext.Create(), "sku");
            Assert.True(duplicate.RequireResult().IsAmbiguous);
            Assert.Null(duplicate.RequireResult().Row);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {lines}, {stock}");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
