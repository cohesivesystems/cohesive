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

internal sealed partial class OrderCommands
{
    internal sealed record Line(string Id, string Tenant, string Sku, int Remaining, int Cancelled);

    internal readonly DomainEntity<Line> Lines = new DomainModelBuilder().Entity<Line>("shop/line");
    readonly Transition<Line, Unit, string> Cancel;
    readonly Transition<Stock, Line, bool> Credit;

    internal OrderCommands()
    {
        Cancel = Lines.Transition<string>(new("shop/cancel"), new("1"), t => t
            .Requires(o => o.Cancelled == 0, _ => "replay")
            .Requires(o => o.Remaining > 0, _ => "conflict")
            .Set(new("record"), o => o.Cancelled, (o, _) => o.Remaining)
            .Set(o => o.Remaining, 0).Return("applied"));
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
            if (outcome == "replay")
                return Admission.Accepted;
            if (outcome != "applied")
                return Admission.Conflict;
            await process.Transition(Credit, process.RequireValue(line.Entity.Sku), process.RequireValue(line.Entity));
            return Admission.Accepted;
        }, id: "shop/cancel-remainder");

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

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CancellationCreditsOnceAndRollsBackOnRefusal()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var lines = "lines_" + Guid.NewGuid().ToString("N");
        var commands = new OrderCommands();
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(commands.Lines, PostgresEntityRepositoryMapping.For(commands.Lines).Table("public", lines)
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Sku, "sku")
                .Column(o => o.Remaining, "remaining").Column(o => o.Cancelled, "cancelled").Build());
        }).Bind(db, authority: "shop");
        var model = commands.CancelRemainder;
        var scope = new InteractionAuthorityScope("shop", "local");
        var binding = storage.BindAtomic(model.Definition, scope, model.Dependencies, (_, _) => ValueTask.FromResult(true));
        async Task<EphemeralProcessResult> Run(string id) =>
            await EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                new(new(Guid.NewGuid().ToString("N")), new("attempt")),
                PortableValue.Concrete(model.Definition.Definition.Input, ObservationValue.FromString(id)),
                new(scope, new("correlation"),
                    new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), model.Provenance),
                TimeSpan.FromSeconds(5));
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
                var result = await Run(id);
                Assert.True(result.Decision.Disposition == ProcessActivationDisposition.Completed,
                    string.Join(" | ", result.Decision.Diagnostics.Select(d => d.Code + " " + d.Message)));
                Assert.Equal(expected.ToString(), result.Decision.State.Terminal!.Detail!.Value!.Value!.Value.GetString());
            }
            await Expect("missing", Admission.Missing);
            await Expect("done", Admission.Conflict);
            await Task.WhenAll(Expect("one", Admission.Accepted), Expect("one", Admission.Accepted));
            await Expect("one", Admission.Accepted);
            var failed = await Run("two");
            Assert.Equal(ProcessActivationDisposition.Failed, failed.Decision.Disposition);
            Assert.Contains(failed.Evidence.CompletedOperations.Values,
                op => op.Failure?.Code == "processes.atomic.transitionRejected");
            await using var state = db.CreateCommand($"""
                SELECT string_agg(l.id || '/' || remaining || '/' || cancelled || '/' || units, ',' ORDER BY l.id)
                FROM {lines} l JOIN {stock} s ON l.sku = s.id
                """);
            Assert.Equal("done/0/0/9,one/0/2/9,two/2/0/-1", await state.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {lines}, {stock}");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
