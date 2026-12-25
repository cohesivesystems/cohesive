using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Storage;
using Cohesive.Adapters.AspNet.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.Execution;
using Cohesive.Processes.IR;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using Cohesive.Transitions.Authoring;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

[GenerateProcessDefinition(nameof(Run))]
public static partial class AtomicOrder
{
    public sealed record Stock(string Id, string Tenant, int Units);
    public sealed record Order(string Id, string Tenant, bool Reserved);
    public static readonly ExecutionProvenance Source = new(new("tests"), new("atomic/orders"), DocumentOrigin.Generated);
    static readonly DomainModelBuilder Domain = new();
    public static readonly DomainEntity<Stock> Stocks = Domain.Entity<Stock>("shop/stock");
    public static readonly DomainEntity<Order> Orders = Domain.Entity<Order>("shop/order");
    public static readonly Transition<Stock, Unit, bool> Reserve = Stocks.Transition<bool>(new("shop/reserve"), new("1"),
        t => t.Requires(s => s.Units > 0, _ => false).Set(new("reserve-one"), s => s.Units, (s, _) => s.Units - 1).Return(true));
    public static readonly Transition<Order, Unit, bool> Confirm = Orders.Transition<bool>(new("shop/confirm"), new("1"),
        t => t.Requires(o => !o.Reserved, _ => false).Set(o => o.Reserved, true).Return(true));
    public static readonly HostedQuery<string, int> Balance = HostedQuery<string, int>.Create(new("shop/balance"),
        new("1"), new("balance", "1"), "v1", Source, evaluationSemantics: HostedQueryEvaluationSemantics.Observation);

    static async ProcessTask<int> Run(ProcessContext process, string orderId)
    {
        var reserved = await process.Transition(Reserve, "sku");
        var confirmed = await process.Transition(Confirm, orderId);
        var units = await process.Query(Balance, "sku");
        return units;
    }
}

internal enum Admission { Accepted, Missing, Conflict }

[Process("shop/admit", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class AdmitOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var found = await process.PointRead(Orders, input);
        if (found.Entity == null)
            return Admission.Missing;
        var order = process.RequireValue(found.Entity);
        if (order.Reserved)
            return Admission.Conflict;
        var confirmed = await process.Transition(Confirm, input);
        return Admission.Accepted;
    }
}

[Process("shop/reserve-twice", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class ReserveTwice : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var source = await process.PointRead(Stocks, input);
        if (source.Entity == null)
            return Admission.Missing;
        var existing = await process.PointRead(Orders, input);
        if (existing.Entity != null)
            return Admission.Conflict;
        var first = await process.Transition(Reserve, "sku");
        var second = await process.Transition(Reserve, "sku");
        return Admission.Accepted;
    }
}

[Process("shop/inspect", "1")]
internal sealed partial class InspectOrder : ProcessModel<string, Admission>
{
    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var found = await process.PointRead(Orders, input);
        if (found.Entity == null)
            return Admission.Missing;
        return Admission.Accepted;
    }
}

[Process("shop/create", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class CreateOrder : ProcessModel<string, Admission>
{
    internal static readonly Transition<Order, Stock, bool> Create = Orders.Transition<Stock, bool>(
        new("shop/open-order"), new("1"), t => t
            .CreatesFrom(new("initial"), source => new Order(source.Id, source.Tenant, false))
            .Requires((_, source) => source.Units >= 0, (_, _) => false)
            .Return(true));

    protected override async ProcessTask<Admission> Execute(ProcessContext process, string input)
    {
        var source = await process.PointRead(Stocks, input);
        if (source.Entity == null)
            return Admission.Missing;
        var created = await process.Transition(Create, process.RequireValue(source.Entity).Id,
            process.RequireValue(source.Entity), onRejection: TransitionRejection.Abort);
        var confirmed = await process.Transition(Confirm, input);
        var reserved = await process.Transition(Reserve, input);
        return Admission.Accepted;
    }
}

[Process("shop/open", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OpenOrder : ProcessModel<Stock, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, Stock input)
    {
        var created = await process.TryTransition(CreateOrder.Create, "direct", input);
        return created;
    }
}

[Process("shop/open-pair", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OpenPair : ProcessModel<Stock, bool>
{
    static readonly Transition<Stock, Stock, bool> AddStock = Stocks.Transition<Stock, bool>(
        new("shop/open-stock"), new("1"), t => t
            .CreatesFrom(new("initial"), input => new Stock(input.Id, input.Tenant, input.Units))
            .Return(true));

    protected override async ProcessTask<bool> Execute(ProcessContext process, Stock input)
    {
        await process.Transition(AddStock, input.Id, input);
        await process.Transition(CreateOrder.Create, input.Id, input);
        return true;
    }
}

internal sealed record DebitInput(Stock A, Stock B, Stock C, Stock D, Stock E);

[Process("shop/group-debit", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class DebitGroup : ProcessModel<DebitInput, bool>
{
    internal static readonly Transition<Stock, Stock, bool> Debit = Stocks.Transition<Stock, bool>(
        new("shop/batch-debit"), new("1"), t => t
            .Requires((s, x) => s.Units >= x.Units, (_, _) => false)
            .Set(new("debit"), s => s.Units, (s, x) => s.Units - x.Units)
            .Return(true));

    protected override async ProcessTask<bool> Execute(ProcessContext process, DebitInput input)
    {
        await process.Transition(Debit, input.A.Id, input.A);
        await process.Transition(Debit, input.B.Id, input.B);
        await process.Transition(Debit, input.C.Id, input.C);
        await process.Transition(Debit, input.D.Id, input.D);
        await process.Transition(Debit, input.E.Id, input.E);
        return true;
    }
}

internal sealed record StockBasket(Stock[] Lines);

[Process("shop/basket-debit", "1", AtomicIsolation = ProcessIsolation.ReadCommitted, MaxForEachItems = 5)]
internal sealed partial class DebitBasket : ProcessModel<StockBasket, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, StockBasket input)
    {
        foreach (var line in input.Lines)
            await process.Transition(DebitGroup.Debit, line.Id, line);
        return true;
    }
}

[Process("shop/basket-order", "1", AtomicIsolation = ProcessIsolation.ReadCommitted, MaxForEachItems = 16)]
internal sealed partial class ReserveBasket : ProcessModel<StockBasket, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, StockBasket input)
    {
        foreach (var line in input.Lines)
            await process.Transition(DebitGroup.Debit, line.Id, line);
        foreach (var line in input.Lines)
        {
            await process.Transition(CreateOrder.Create, line.Id, line);
        }
        return true;
    }
}

internal sealed record InputLines(string Sku, Stock First, Stock Second);

[Process("shop/debit-two", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class DebitTwo : ProcessModel<Stock, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, Stock input)
    {
        var first = await process.Transition(Reserve, "a");
        var second = await process.Transition(Reserve, input.Id);
        return true;
    }
}

internal sealed record LongOrder(
    Stock Line0,
    Stock Line1,
    Stock Line2,
    Stock Line3,
    Stock Line4,
    Stock Line5,
    Stock Line6,
    Stock Line7,
    Stock Line8,
    Stock Line9,
    Stock Line10,
    Stock Line11,
    Stock Line12,
    Stock Line13,
    Stock Line14,
    Stock Line15,
    Stock Line16,
    Stock Line17,
    Stock Line18,
    Stock Line19,
    Stock Line20,
    Stock Line21,
    Stock Line22,
    Stock Line23,
    Stock Line24,
    Stock Line25,
    Stock Line26,
    Stock Line27,
    Stock Line28,
    Stock Line29,
    Stock Line30,
    Stock Line31,
    Stock Line32,
    Stock Line33);

// Cross both the decimal node-ID boundary and both the dependent and ordered write limits.
[Process("shop/open-many", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OpenMany : ProcessModel<LongOrder, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, LongOrder input)
    {
        var first = await process.Transition(Reserve, "a");
        var second = await process.Transition(Reserve, "b");
        await process.Transition(CreateOrder.Create, input.Line0.Id, input.Line0);
        await process.Transition(CreateOrder.Create, input.Line1.Id, input.Line1);
        await process.Transition(CreateOrder.Create, input.Line2.Id, input.Line2);
        await process.Transition(CreateOrder.Create, input.Line3.Id, input.Line3);
        await process.Transition(CreateOrder.Create, input.Line4.Id, input.Line4);
        await process.Transition(CreateOrder.Create, input.Line5.Id, input.Line5);
        await process.Transition(CreateOrder.Create, input.Line6.Id, input.Line6);
        await process.Transition(CreateOrder.Create, input.Line7.Id, input.Line7);
        await process.Transition(CreateOrder.Create, input.Line8.Id, input.Line8);
        await process.Transition(CreateOrder.Create, input.Line9.Id, input.Line9);
        await process.Transition(CreateOrder.Create, input.Line10.Id, input.Line10);
        await process.Transition(CreateOrder.Create, input.Line11.Id, input.Line11);
        await process.Transition(CreateOrder.Create, input.Line12.Id, input.Line12);
        await process.Transition(CreateOrder.Create, input.Line13.Id, input.Line13);
        await process.Transition(CreateOrder.Create, input.Line14.Id, input.Line14);
        await process.Transition(CreateOrder.Create, input.Line15.Id, input.Line15);
        await process.Transition(CreateOrder.Create, input.Line16.Id, input.Line16);
        await process.Transition(CreateOrder.Create, input.Line17.Id, input.Line17);
        await process.Transition(CreateOrder.Create, input.Line18.Id, input.Line18);
        await process.Transition(CreateOrder.Create, input.Line19.Id, input.Line19);
        await process.Transition(CreateOrder.Create, input.Line20.Id, input.Line20);
        await process.Transition(CreateOrder.Create, input.Line21.Id, input.Line21);
        await process.Transition(CreateOrder.Create, input.Line22.Id, input.Line22);
        await process.Transition(CreateOrder.Create, input.Line23.Id, input.Line23);
        await process.Transition(CreateOrder.Create, input.Line24.Id, input.Line24);
        await process.Transition(CreateOrder.Create, input.Line25.Id, input.Line25);
        await process.Transition(CreateOrder.Create, input.Line26.Id, input.Line26);
        await process.Transition(CreateOrder.Create, input.Line27.Id, input.Line27);
        await process.Transition(CreateOrder.Create, input.Line28.Id, input.Line28);
        await process.Transition(CreateOrder.Create, input.Line29.Id, input.Line29);
        await process.Transition(CreateOrder.Create, input.Line30.Id, input.Line30);
        await process.Transition(CreateOrder.Create, input.Line31.Id, input.Line31);
        await process.Transition(CreateOrder.Create, input.Line32.Id, input.Line32);
        await process.Transition(CreateOrder.Create, input.Line33.Id, input.Line33);
        return true;
    }
}

[Process("shop/open-lines", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OpenLines : ProcessModel<InputLines, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, InputLines input)
    {
        var reserved = await process.Transition(Reserve, input.Sku);
        var first = await process.Transition(CreateOrder.Create, input.First.Id, input.First);
        var second = await process.Transition(CreateOrder.Create, input.Second.Id, input.Second);
        return true;
    }
}

[Process("shop/open-after-two", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class OpenAfterTwo : ProcessModel<InputLines, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, InputLines input)
    {
        var previous = await process.Transition(Reserve, input.Sku);
        var reserved = await process.Transition(Reserve, input.Sku);
        var first = await process.Transition(CreateOrder.Create, input.First.Id, input.First);
        var second = await process.Transition(CreateOrder.Create, input.Second.Id, input.Second);
        return true;
    }
}

[Process("shop/locked-pair", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class LockedPair : ProcessModel<Stock, bool>
{
    public sealed record Notice(string Id, string Tenant, int Quantity);
    public static readonly DomainEntity<Notice> Notices = new DomainModelBuilder().Entity<Notice>("shop/notice");
    static readonly Transition<Notice, Stock, bool> Notify = Notices.Transition<Stock, bool>(
        new("shop/notify"), new("1"), t => t
            .CreatesFrom(new("notice"), input => new Notice(input.Id, input.Tenant, input.Units))
            .Return(true));

    protected override async ProcessTask<bool> Execute(ProcessContext process, Stock input)
    {
        var row = await process.PointRead(Stocks, input.Id);
        if (row.Entity == null) return false;
        var reserved = await process.TryTransition(Reserve, input.Id);
        if (!reserved) return false;
        if (input.Units == 0) return true;
        if (input.Units == 2)
        {
            var after = await process.PointRead(Stocks, input.Id);
            if (after.Entity == null) return false;
            return after.Entity.Units == 0;
        }
        await process.Transition(CreateOrder.Create, input.Id, input);
        await process.Transition(Notify, input.Id, input);
        return true;
    }
}

[Process("shop/try-confirm", "1", AtomicIsolation = ProcessIsolation.ReadCommitted)]
internal sealed partial class TryConfirm : ProcessModel<string, bool>
{
    protected override async ProcessTask<bool> Execute(ProcessContext process, string input)
    {
        var reserved = await process.Transition(Reserve, "sku");
        var confirmed = await process.Transition(Confirm, input, onRejection: TransitionRejection.ReturnOutcome);
        return confirmed;
    }
}

public sealed class PostgresAtomicProcessTests
{
    [Fact]
    public void BoundedBasketBindsOneCanonicalPlanForEveryLength()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var model = new DebitBasket();
        var plan = Storage(db, "stock", "orders").BindAtomic(model.Definition, Scope, model.Dependencies,
            Allow, PostgresAtomicWriteMode.BatchedIndependentUpdates).Plan;
        var dispatch = Assert.IsType<MatchProcessNode>(plan.GetNode(plan.Definition.Entry));
        Assert.IsType<FailProcessNode>(plan.GetNode(dispatch.Fallback!.Next.Target));
        Assert.Equal(6, dispatch.Cases.Length);
        HashSet<ExecutionNodeId> occurrences = [];
        for (int count = 0; count <= 5; count++)
        {
            var node = plan.GetNode(dispatch.Cases[count].Next.Target);
            for (int index = 0; index < count; index++)
            {
                var call = Assert.IsType<InvokeTransitionProcessNode>(node);
                Assert.True(occurrences.Add(call.Id));
                var argument = Assert.IsType<CallExpr>(call.Input);
                Assert.Equal(ExprFunctionNames.ElementAt, argument.Function);
                Assert.Equal(index, Assert.IsType<ConstantExpr>(argument.Arguments[1]).Value.GetInt32());
                node = plan.GetNode(call.Continuation.Edge.Target);
            }
            Assert.IsType<ReturnProcessNode>(node);
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task OneBasketPlanPreservesOrderRejectionAndRollbackAcrossLengths()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "basket_" + Guid.NewGuid().ToString("N");
        var model = new DebitBasket();
        var orders = "orders_" + table;
        var storage = Storage(db, table, orders);
        var executor = EphemeralProcessExecutor.BindAtomic(storage.BindAtomic(model.Definition, Scope,
            model.Dependencies, Allow, PostgresAtomicWriteMode.BatchedIndependentUpdates));
        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task Check(Stock[] lines, bool success, int operations, string balances)
        {
            await Execute($"""
                TRUNCATE {table};
                INSERT INTO {table} SELECT id, 'local', 2, 0 FROM unnest(ARRAY['a','b','c','d','e']) AS ids(id)
                """);
            var result = await executor.ExecuteAtomicAsync(OperationContext.Create(), Attempt,
                PortableValue.Concrete(model.Definition.Definition.Input, ObservationValue.FromObject(new StockBasket(lines))),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(10));
            Assert.Equal(success ? ProcessActivationDisposition.Completed : ProcessActivationDisposition.Failed,
                result.Decision.Disposition);
            Assert.Null(result.Evidence.InterruptedOperation);
            Assert.Equal(operations, result.Evidence.CompletedOperations.Count);
            var trace = result.Decision.ReadTrace();
            var traced = new HashSet<ExecutionNodeId>();
            for (int i = 0; i < trace.Count; i++)
            {
                Assert.Equal(i, trace[i].Sequence);
                if (trace[i].Kind == ProcessTraceEventKind.OperationCompleted)
                    Assert.True(traced.Add(trace[i].Node));
            }
            Assert.Equal(operations, traced.Count);
            if (!success && operations != 0)
                Assert.Equal("processes.atomic.transitionRejected",
                    Assert.Single(result.Evidence.CompletedOperations.Values, op => !op.IsSuccessful).Failure?.Code);
            await using var query = db.CreateCommand($"SELECT string_agg(units::text, '' ORDER BY id) FROM {table}");
            Assert.Equal(balances, (string)(await query.ExecuteScalarAsync())!);
        }

        Stock Line(string id, int quantity = 1) => new(id, "local", quantity);
        try
        {
            await Execute($"CREATE TABLE {table}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))");
            await Execute($"CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))");
            await Check([], true, 0, "22222");
            await Check([Line("d")], true, 1, "22212");
            await Check([Line("b"), Line("c"), Line("d"), Line("a"), Line("e")], true, 5, "11111");
            await Check([Line("a"), Line("a")], true, 2, "02222");
            await Check([Line("a"), Line("b"), Line("c", 3), Line("d"), Line("e")], false, 3, "22222");
            await Check([Line("b"), Line("a", 3)], false, 2, "22222");
            await Check([Line("a"), Line("b"), Line("c"), Line("d"), Line("e"), Line("a")], false, 0, "22222");

            var reserve = new ReserveBasket();
            var writer = EphemeralProcessExecutor.BindAtomic(storage.BindAtomic(reserve.Definition, Scope,
                reserve.Dependencies, Allow, PostgresAtomicWriteMode.BatchedIndependentUpdates));
            ValueTask<EphemeralProcessResult> Reserve(params Stock[] items) =>
                writer.ExecuteAtomicAsync(OperationContext.Create(), Attempt,
                    PortableValue.Concrete(reserve.Definition.Definition.Input, ObservationValue.FromObject(new StockBasket(items))),
                    new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                        InteractionVisibilityDemand.ActivationLocal), reserve.Provenance), TimeSpan.FromSeconds(10));

            var placed = await Reserve(Line("c"), Line("a"), Line("b"), Line("e"));
            Assert.Equal(ProcessActivationDisposition.Completed, placed.Decision.Disposition);
            Assert.Equal(8, placed.Evidence.CompletedOperations.Count);
            var conflict = await Reserve(Line("d"), Line("c"));
            Assert.Equal(ProcessActivationDisposition.Failed, conflict.Decision.Disposition);
            Assert.Equal(4, conflict.Evidence.CompletedOperations.Count);
            Assert.Equal("processes.atomic.conflict",
                Assert.Single(conflict.Evidence.CompletedOperations.Values, op => !op.IsSuccessful).Failure?.Code);
            await using var verify = db.CreateCommand($"""
                SELECT (SELECT string_agg(units::text, '' ORDER BY id) FROM {table}) = '11121'
                   AND (SELECT string_agg(id, '' ORDER BY id) FROM {orders}) = 'abce'
                """);
            Assert.True((bool)(await verify.ExecuteScalarAsync())!);
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {table}, {orders}");
        }
    }

    internal static CompiledProcessPlan RejectionPlan()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var model = new TryConfirm();
        return Storage(db, "stock", "orders").BindAtomic(model.Definition, Scope, model.Dependencies, Allow).Plan;
    }

    [Fact]
    public void TryTransitionCannotReturnARejectionThatRequiresCommit()
    {
        // Local PostgreSQL setup already rejects emitting plans. Exercise the defensive projection
        // with the interpreter's actual decision for a rejected transition retaining an emission.
        var decision = ExecutionKernel.TransitionReferenceInterpreterTests.RejectionWithEmission();
        Assert.True(decision.GuaranteeDemands.CommitRequired);
        var attempted = PostgresPersistenceRegistration.ProjectAtomicTransition(decision, false, true, "attempt");
        Assert.Equal("processes.atomic.rejectionRequiresCommit", attempted.Failure?.Code);
        Assert.Contains("requires a commit", attempted.Failure!.Message);
        var strict = PostgresPersistenceRegistration.ProjectAtomicTransition(decision, false, false, "strict");
        Assert.Equal("processes.atomic.transitionRejected", strict.Failure?.Code);
    }

    [Fact]
    public void RejectionPolicyIsPerInvocationAndRequiresAtomicity()
    {
        var plan = RejectionPlan();
        var options = ExecutionDefinitionJsonSerializer.CreateOptions();
        var calls = plan.Definition.Nodes.OfType<InvokeTransitionProcessNode>().ToArray();
        var strict = System.Text.Json.JsonSerializer.SerializeToElement(calls.Single(n => n.Transition == Reserve.Reference), options);
        var attempt = System.Text.Json.JsonSerializer.SerializeToElement(calls.Single(n => n.Transition == Confirm.Reference), options);
        Assert.False(strict.TryGetProperty("returnRejection", out _));
        Assert.True(attempt.GetProperty("returnRejection").GetBoolean());
        var json = ExecutionDefinitionJsonSerializer.Serialize(plan.Document);
        Assert.True(ProcessDefinitionDocuments.TryDeserialize(json, out _, out var restored).IsValid);
        Assert.Equal(plan.Definition, restored);
        var nodes = restored!.Nodes.OfType<InvokeTransitionProcessNode>().ToArray();
        Assert.False(nodes.Single(n => n.Transition == Reserve.Reference).ReturnRejection);
        Assert.True(nodes.Single(n => n.Transition == Confirm.Reference).ReturnRejection);
        var ordinary = new Cohesive.Processes.IR.ProcessDefinition(restored.Input, restored.Result, restored.Entry,
            restored.Nodes, restored.RecoveryPolicy);
        var invalid = ProcessDefinitionValidator.Validate(ordinary);
        Assert.Contains(invalid.Diagnostics, d => d.Code == ProcessDefinitionDiagnosticCodes.InvalidRejectionPolicy);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LockedReadSurvivesAnUnrelatedMissButAuthorizesAgainAndExpiresBeforeWrites()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var model = new ReserveTwice();
        var seen = new List<EntitySnapshot>();
        var denyDebit = true;
        var binding = storage.BindAtomic(model.Definition, Scope, model.Dependencies, (_, row) =>
        {
            seen.Add(row);
            return ValueTask.FromResult(!denyDebit || seen.Count != 2);
        });
        var executor = EphemeralProcessExecutor.BindAtomic(binding);
        async Task<EphemeralProcessResult> Run(string id) =>
            await executor.ExecuteAtomicAsync(OperationContext.Create(), Attempt,
                PortableValue.Concrete(model.Definition.Definition.Input, ObservationValue.FromString(id)),
                new(Scope, new("correlation"),
                    new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), model.Provenance),
                TimeSpan.FromSeconds(5));

        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('sku','local',5,0), ('other','local',9,0);
                """);
            await setup.ExecuteNonQueryAsync();
            var failure = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("sku"));
            Assert.IsType<UnauthorizedAccessException>(failure.InnerException);
            Assert.Equal(2, seen.Count);
            Assert.Same(seen[0], seen[1]);

            var denied = seen[0];
            seen.Clear();
            denyDebit = false;
            Assert.Equal(ProcessActivationDisposition.Completed, (await Run("sku")).Decision.Disposition);
            Assert.NotSame(denied, seen[0]);
            Assert.Same(seen[0], seen[1]);
            Assert.Equal([5, 5, 4], seen.Select(row => row.Entity.Observation.Value.Deserialize<Stock>()!.Units));

            seen.Clear();
            Assert.Equal(ProcessActivationDisposition.Completed, (await Run("other")).Decision.Disposition);
            Assert.Equal([9, 3, 2], seen.Select(row => row.Entity.Observation.Value.Deserialize<Stock>()!.Units));
            await using var result = db.CreateCommand($"SELECT units FROM {stock} WHERE id = 'sku'");
            Assert.Equal(1, await result.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {orders}, {stock}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public void UnwrittenRollbackRequiresReadCommittedAndExclusiveControlOfTheTransaction()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var storage = Storage(db, "stock", "orders");
        var model = new AdmitOrder();
        const PostgresAtomicCompletionMode mode = PostgresAtomicCompletionMode.RollbackIfUnwritten;
        foreach (var isolation in new[] { ProcessIsolation.Snapshot, ProcessIsolation.Serializable })
            Assert.Throws<ArgumentException>(() => storage.BindAtomic(Define(Metadata.RequireAtomicity(isolation)),
                Scope, Participants(), Allow, mode));
        Assert.Throws<ArgumentOutOfRangeException>(() => storage.BindAtomic(model.Definition,
            Scope, model.Dependencies, Allow, (PostgresAtomicCompletionMode)99));
        Assert.Throws<ArgumentException>(() => storage.BindAtomicCore(model.Definition, Scope, model.Dependencies,
            Allow, null, null, (_, _) => ValueTask.CompletedTask, completionMode: mode));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task UnwrittenRollbackEndsLockedReadWithoutChangingTheCompletedDecision()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, "stock", orders);
        var model = new AdmitOrder();
        var original = storage.BindAtomic(model.Definition, Scope, model.Dependencies, Allow);
        var optimized = storage.BindAtomic(model.Definition, Scope, model.Dependencies, Allow,
            PostgresAtomicCompletionMode.RollbackIfUnwritten);

        async Task<EphemeralProcessResult> Run(IAtomicProcessBinding target, string expected)
        {
            var result = await EphemeralProcessExecutor.BindAtomic(target).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(model.Definition.Definition.Input, ObservationValue.FromString("one")),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(5));
            Assert.Equal(ProcessActivationDisposition.Completed, result.Decision.Disposition);
            Assert.Equal(Admission.Conflict, result.Decision.State.Terminal!.RequireOutput<Admission>());
            // An uncontended FOR UPDATE leaves the locker's XID on this fresh tuple.
            // Inspect the physical outcome independently of the process result.
            await using var status = db.CreateCommand($"SELECT pg_xact_status(xmax::text::xid8) FROM {orders}");
            Assert.Equal(expected, await status.ExecuteScalarAsync());
            return result;
        }

        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {orders} VALUES ('one','local',true,0);
                """);
            await setup.ExecuteNonQueryAsync();
            var baseline = await Run(original, "committed");
            var candidate = await Run(optimized, "aborted");
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                System.Text.Json.JsonSerializer.Serialize(candidate.Decision.Evidence));
            Assert.Equal(Assert.Single(baseline.Evidence.CompletedOperations).Value.Value,
                Assert.Single(candidate.Evidence.CompletedOperations).Value.Value);
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {orders}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task TryTransitionReturnsDeclaredOutcomeButMissingOrDeniedSubjectsRollback()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var model = new TryConfirm();
        var process = model.Definition;
        // The second invocation still owes its first debit when confirmation refuses.
        var binding = storage.BindAtomic(process, Scope, model.Dependencies, Allow,
            PostgresAtomicCompletionMode.RollbackIfUnwritten);
        async Task<EphemeralProcessResult> Run(string order, IAtomicProcessBinding target) =>
            await EphemeralProcessExecutor.BindAtomic(target).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(process.Definition.Input, ObservationValue.FromString(order)),
                new(Scope, new("correlation"),
                    new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), model.Provenance),
                TimeSpan.FromSeconds(5));
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('sku','local',5,0);
                INSERT INTO {orders} VALUES ('one','local',false,0);
                """);
            await setup.ExecuteNonQueryAsync();
            foreach (var expected in new[] { true, false })
            {
                var result = await Run("one", binding);
                Assert.True(result.Decision.Disposition == ProcessActivationDisposition.Completed,
                    $"expected {expected}, got {result.Decision.Disposition} " + string.Join(" | ", result.Decision.Diagnostics.Select(d => d.Code + " " + d.Message)));
                Assert.Equal(expected, result.Decision.State.Terminal!.Detail!.Value!.Value!.Value.GetBoolean());
            }
            Assert.Equal(ProcessActivationDisposition.Failed, (await Run("missing", binding)).Decision.Disposition);
            var count = 0;
            var denied = storage.BindAtomic(process, Scope, model.Dependencies, (_, _) => ValueTask.FromResult(++count == 1));
            var failure = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("one", denied));
            Assert.IsType<UnauthorizedAccessException>(failure.InnerException);
            await using var state = db.CreateCommand($"SELECT units || '/' || o.observation_version FROM {stock} s CROSS JOIN {orders} o");
            Assert.Equal("3/1", await state.ExecuteScalarAsync());
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {orders}, {stock}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    static readonly ProcessAuthoringMetadata Metadata = new(new("shop/process"), new("1"),
        ProcessRecoveryPolicy.ContinueAttempt, Source);
    static readonly InteractionAuthorityScope Scope = new("shop", "local");
    static readonly ProcessContinuationIdentity Attempt = new(new("instance"), new("attempt"));

    static ValueTask<bool> Allow(OperationContext _, EntitySnapshot snapshot) => ValueTask.FromResult(true);

    static ProcessDependency[] Participants(Func<Stock?, int>? project = null) =>
    [
        ProcessDependency.Transition(Reserve), ProcessDependency.Transition(Confirm),
        ProcessDependency.PointRead(new EntityPointRead<Stock, string, int>(Balance, Stocks,
            id => id, project ?? (s => s!.Units)))
    ];

    internal static PostgresPersistenceRegistration Storage(NpgsqlDataSource database, string stock, string orders) =>
        PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(Orders, PostgresEntityRepositoryMapping.For(Orders).Table("public", orders)
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build());
        }).Bind(database, authority: "shop");

    [Fact]
    public void AtomicitySurvivesLoweringAndCannotBeSilentlyDropped()
    {
        var ordinary = Define(Metadata);
        var atomic = Define(Metadata.RequireAtomicity(ProcessIsolation.Serializable));
        Assert.DoesNotContain("atomicIsolation", ExecutionDefinitionJsonSerializer.Serialize(ordinary.Document));
        Assert.NotEqual(ordinary.Reference, atomic.Reference);
        Assert.NotEqual(atomic.Reference, Define(Metadata.RequireAtomicity()).Reference);
        var validation = ProcessDefinitionDocuments.TryDeserialize(ExecutionDefinitionJsonSerializer.Serialize(atomic.Document),
            out _, out var restored);
        Assert.True(validation.IsValid, string.Join("; ", validation.Diagnostics));
        Assert.Equal(atomic.Definition, restored);
        Assert.Equal(ProcessIsolation.Serializable, restored!.AtomicIsolation);
        Assert.Throws<InvalidOperationException>(() => Metadata.RequireAtomicity().RequireAtomicity(ProcessIsolation.Snapshot));
        Assert.Throws<ArgumentOutOfRangeException>(() => Metadata.RequireAtomicity((ProcessIsolation)0));

        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var storage = Storage(db, "stock", "orders");
        Assert.Throws<ArgumentException>(() => storage.BindAtomic(ordinary, Scope, Participants(), Allow));
        Assert.Throws<PostgresAtomicProcessException>(() => storage.BindAtomic(atomic, Scope, Participants()[..2], Allow));
        var binding = storage.BindAtomic(atomic, Scope, Participants(), Allow);
        Assert.Equal(ProcessAtomicScopeDemand.WholeDefinition, binding.Plan.Options.AtomicScope);
        Assert.Contains(EphemeralProcessExecutor.Validate(binding.Plan).Diagnostics,
            d => d.Code == "processes.ephemeral.atomicScopeUnsupported");
        Assert.DoesNotContain(binding.Plan.EffectSummary.Effects, e => e.Kind == ProcessEffectKind.ExternalInteraction);
    }

    [Fact]
    public void AtomicRootRejectsDurableCuts()
    {
        var wait = ExecutionKernel.GeneratedCheckpointProcess.Define(Metadata.RequireAtomicity());
        var compiled = wait.Compile(new());
        Assert.Contains(compiled.Validation.Diagnostics,
            d => d.Code == ProcessCompilationDiagnosticCodes.AtomicScopeCrossesDurableBoundary);
    }

    [Fact]
    public void BodylessMutationIsAnInspectableDeterministicProcess()
    {
        var derived = ServiceMutation.ForSubject(Confirm, Metadata.RequireAtomicity(ProcessIsolation.Snapshot));
        Assert.True(derived.IsValid, string.Join("; ", derived.Validation.Diagnostics));
        Assert.Equal(ProcessIsolation.Snapshot, derived.Definition.AtomicIsolation);
        Assert.Equal(Confirm.Reference, Assert.Single(derived.Definition.GetDefinitionDependencies()));
        Assert.Equal(derived.Reference, ServiceMutation.ForSubject(Confirm,
            Metadata.RequireAtomicity(ProcessIsolation.Snapshot)).Reference);
        Assert.NotEqual(derived.Reference, ServiceMutation.ForSubject(Confirm, Metadata).Reference);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LockedUpdateAndCreatesRetainBranchOrderRollbackAndEvidence() =>
        await CheckLockedPrefix(PostgresAtomicWriteMode.LockedUpdateAndCreations);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PrimaryKeyWritesRetainBranchOrderRollbackAndEvidence() =>
        await CheckLockedPrefix(PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations);

    static async Task CheckLockedPrefix(PostgresAtomicWriteMode fused)
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var suffix = Guid.NewGuid().ToString("N");
        var stock = $"stock_{suffix}";
        var orders = $"orders_{suffix}";
        var notices = $"notices_{suffix}";
        var model = new LockedPair();
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(Orders, PostgresEntityRepositoryMapping.For(Orders).Table("public", orders)
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build());
            b.Entity(LockedPair.Notices, PostgresEntityRepositoryMapping.For(LockedPair.Notices).Table("public", notices)
                .Identity(n => n.Id, "id").Partition(n => n.Tenant, "tenant").Column(n => n.Quantity, "quantity").Build());
        }).Bind(db, authority: "shop");


        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<EphemeralProcessResult> Run(PostgresAtomicWriteMode mode, int units)
        {
            var binding = storage.BindAtomic(model.Definition, Scope, model.Dependencies, Allow,
                mode == PostgresAtomicWriteMode.Sequential ? PostgresAtomicCompletionMode.Commit :
                    PostgresAtomicCompletionMode.RollbackIfUnwritten, mode);
            return await EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(model.Definition.Definition.Input,
                    ObservationValue.FromObject(new Stock("pair", "local", units))),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(5));
        }

        try
        {
            await Execute($"""
                CREATE TABLE {stock}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {notices}(id text, tenant text, quantity int, observation_version bigint NOT NULL, CONSTRAINT pk_{suffix} PRIMARY KEY(tenant,id))
                """);
            foreach (var (units, available, conflict, count) in new[]
            {
                (1, 1, "", 4), (1, 0, "", 2), (0, 1, "", 2), (2, 1, "", 3),
                (1, 1, orders, 3), (1, 1, notices, 4)
            })
            {
                async Task<EphemeralProcessResult> Check(PostgresAtomicWriteMode mode)
                {
                    await Execute($"""
                        TRUNCATE {stock}, {orders}, {notices};
                        INSERT INTO {stock} VALUES ('pair','local',{available},0)
                        """);
                    if (conflict == orders) await Execute($"INSERT INTO {orders} VALUES ('pair','local',true,0)");
                    if (conflict == notices) await Execute($"INSERT INTO {notices} VALUES ('pair','local',9,0)");
                    var result = await Run(mode, units);
                    if (available == 0)
                    {
                        // A refused TryTransition produced no update after the locked read.
                        await using var status = db.CreateCommand($"SELECT pg_xact_status(xmax::text::xid8) FROM {stock}");
                        Assert.Equal(mode == PostgresAtomicWriteMode.Sequential ? "committed" : "aborted",
                            await status.ExecuteScalarAsync());
                    }
                    Assert.Equal(count, result.Evidence.CompletedOperations.Count);
                    if (conflict.Length > 0)
                    {
                        Assert.Equal(ProcessActivationDisposition.Failed, result.Decision.Disposition);
                        Assert.Equal("processes.atomic.conflict",
                            Assert.Single(result.Evidence.CompletedOperations.Values, x => !x.IsSuccessful).Failure!.Code);
                    }
                    else
                        Assert.Equal(available > 0, result.Decision.State.Terminal!.Detail!.Value!.Value!.Value.GetBoolean());
                    var debit = available > 0 && conflict.Length == 0 ? 1 : 0;
                    var created = units == 1 && debit == 1;
                    await using var query = db.CreateCommand($"""
                        SELECT (SELECT units={available - debit} AND observation_version={debit} FROM {stock})
                            AND (SELECT count(*) FROM {orders})={(created || conflict == orders ? 1 : 0)}
                            AND (SELECT count(*) FROM {notices})={(created || conflict == notices ? 1 : 0)}
                        """);
                    Assert.Equal(true, await query.ExecuteScalarAsync());
                    return result;
                }

                var baseline = await Check(PostgresAtomicWriteMode.Sequential);
                var candidate = await Check(fused);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                    System.Text.Json.JsonSerializer.Serialize(candidate.Decision.Evidence));
                foreach (var (node, value) in baseline.Evidence.CompletedOperations)
                    Assert.Equal(value.Value, candidate.Evidence.CompletedOperations[node].Value);
            }

            if (fused == PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations)
            {
                // Refuse ambiguous uniqueness even when the correct primary key also exists.
                await Execute($"CREATE UNIQUE INDEX extra_{suffix} ON {orders}(reserved)");
                var invalid = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run(fused, 1));
                Assert.IsType<PostgresSchemaValidationException>(invalid.InnerException);
                await Execute($"DROP INDEX extra_{suffix}");

                // A different SQL error must never become an identity conflict.
                await Execute($"TRUNCATE {notices}; ALTER TABLE {notices} ADD CONSTRAINT refuse CHECK (quantity < 0)");
                var fault = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run(fused, 1));
                Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(fault.InnerException).SqlState);
                Assert.Single(fault.Evidence.CompletedOperations);
                await Execute($"ALTER TABLE {notices} DROP CONSTRAINT refuse");
            }

            // An update policy can suppress a row even under FOR UPDATE. No create
            // may run, and the interrupted operation must be the original debit.
            await Execute($"""
                TRUNCATE {orders}, {notices};
                CREATE FUNCTION skip_{suffix}() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NULL; END';
                CREATE TRIGGER veto BEFORE UPDATE ON {stock} FOR EACH ROW EXECUTE FUNCTION skip_{suffix}()
                """);
            var error = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run(fused, 1));
            Assert.IsType<ObservationConcurrencyConflictException>(error.InnerException);
            Assert.Single(error.Evidence.CompletedOperations);
            var debitNode = model.Definition.Definition.Nodes.OfType<InvokeTransitionProcessNode>()
                .Single(n => n.Transition == Reserve.Reference);
            Assert.Equal(debitNode.Id, error.Evidence.InterruptedOperation);
            await using var empty = db.CreateCommand($"SELECT (SELECT count(*) FROM {orders}) + (SELECT count(*) FROM {notices})");
            Assert.Equal(0L, await empty.ExecuteScalarAsync());
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {stock}, {orders}, {notices}; DROP FUNCTION IF EXISTS skip_{suffix}()");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task IndependentUpdatesRetainEveryDecisionAndRollBackTheExactPrefix()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "group_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, table, "unused_" + table);
        var model = new DebitGroup();
        const PostgresAtomicWriteMode grouped = PostgresAtomicWriteMode.BatchedIndependentUpdates;
        var lockGroups = 0;
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is string sql && sql.Contains(table)
                    && sql.Split("FOR UPDATE").Length == 5)
                    Interlocked.Increment(ref lockGroups);
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        Stock Line(string id) => new(id, "local", 1);
        var input = new DebitInput(Line("a"), Line("b"), Line("c"), Line("d"), Line("e"));

        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<string> Rows()
        {
            await using var query = db.CreateCommand($"""
                SELECT string_agg(tenant || id || units || observation_version, ',' ORDER BY tenant,id)
                FROM {table}
                """);
            return (string)(await query.ExecuteScalarAsync())!;
        }

        ValueTask<EphemeralProcessResult> Run(PostgresAtomicWriteMode mode, DebitInput request,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>>? authorize = null)
        {
            var binding = storage.BindAtomic(model.Definition, Scope, model.Dependencies, authorize ?? Allow, mode);
            return EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(model.Definition.Definition.Input, ObservationValue.FromObject(request)),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(10));
        }

        async Task Reset() => await Execute($"""
            TRUNCATE {table};
            INSERT INTO {table} SELECT id, tenant, 2, 0 FROM unnest(ARRAY['a','b','c','d','e']) AS ids(id)
            CROSS JOIN unnest(ARRAY['local','other']) AS tenants(tenant);
            """);

        try
        {
            await Execute($"CREATE TABLE {table}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))");
            foreach (var request in new[] { input, input with { C = Line("b") }, input with { E = Line("a") },
                         input with { C = Line("missing") }, input with { D = input.D with { Units = 3 } },
                         input with { A = input.A with { Units = 3 } } })
            {
                await Reset();
                var initial = await Rows();
                var baseline = await Run(PostgresAtomicWriteMode.Sequential, request);
                var expected = await Rows();
                await Reset();
                var previous = lockGroups;
                var actual = await Run(grouped, request);
                if (request == input)
                    Assert.Equal(previous + 1, lockGroups);
                if (request.C.Id == request.B.Id || request.A.Units > 2)
                    Assert.Equal(previous, lockGroups);
                Assert.Equal(expected, await Rows());
                Assert.Equal(baseline.Decision.Disposition, actual.Decision.Disposition);
                if (actual.Decision.Disposition == ProcessActivationDisposition.Failed)
                    Assert.Equal(initial, expected);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                    System.Text.Json.JsonSerializer.Serialize(actual.Decision.Evidence));
                Assert.Null(actual.Evidence.InterruptedOperation);
                Assert.Equal(baseline.Evidence.CompletedOperations.Count, actual.Evidence.CompletedOperations.Count);
                foreach (var (node, result) in baseline.Evidence.CompletedOperations)
                {
                    Assert.Equal(result.Value, actual.Evidence.CompletedOperations[node].Value);
                    Assert.Equal(result.Failure?.Code, actual.Evidence.CompletedOperations[node].Failure?.Code);
                }
            }

            await Reset();
            var before = await Rows();
            int refusals = 0;
            var denied = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(async () => await Run(grouped, input,
                (_, row) => ValueTask.FromResult(row.Entity.EntityId.Value != "c" || ++refusals > 1)));
            Assert.IsType<UnauthorizedAccessException>(denied.InnerException);
            Assert.Equal(1, refusals);
            Assert.Equal(2, denied.Evidence.CompletedOperations.Count);
            Assert.NotNull(denied.Evidence.InterruptedOperation);
            Assert.Equal(before, await Rows());

            // A database failure in the second grouped UPDATE must not publish the tail.
            await Execute($"ALTER TABLE {table} ADD CHECK (id <> 'c' OR units >= 2)");
            var failure = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(async () => await Run(grouped, input));
            Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(denied.Evidence.InterruptedOperation, failure.Evidence.InterruptedOperation);
            Assert.Equal(2, failure.Evidence.CompletedOperations.Count);
            Assert.Equal(before, await Rows());
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {table}");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PipelinedUpdatesPreserveReadYourWritesRollbackAndOperationEvidence()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var suffix = Guid.NewGuid().ToString("N");
        var table = "stock_" + suffix;
        var storage = Storage(db, table, "orders_" + suffix);
        var model = new DebitTwo();
        const PostgresAtomicWriteMode pipeline = PostgresAtomicWriteMode.PipelinedLockedUpdates;
        var batches = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is string sql && sql.Contains(table)
                    && sql.StartsWith("UPDATE ", StringComparison.Ordinal) && sql.Contains("FOR UPDATE"))
                    batches.Enqueue(sql);
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<EphemeralProcessResult> Run(string second, PostgresAtomicWriteMode mode,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>>? authorize = null,
            Func<OperationContext, NpgsqlTransaction, EntitySnapshot, ValueTask>? check = null)
        {
            var binding = check is null
                ? storage.BindAtomic(model.Definition, Scope, model.Dependencies, authorize ?? Allow, mode)
                : storage.BindAtomicCore(model.Definition, Scope, model.Dependencies, authorize ?? Allow,
                    null, null, null, writeMode: mode, guarded: Reserve.Reference, check: check);
            return await EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(model.Definition.Definition.Input,
                    ObservationValue.FromObject(new Stock(second, "local", 1))),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(5));
        }

        try
        {
            await Execute($"CREATE TABLE {table}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))");
            foreach (var (second, available, debitA, debitB) in new[]
            {
                ("b", 2, 1, 1), ("a", 2, 2, 0), ("a", 1, 0, 0), ("missing", 2, 0, 0), ("b", 0, 0, 0)
            })
            {
                async Task<EphemeralProcessResult> Check(PostgresAtomicWriteMode mode)
                {
                    await Execute($"""
                        TRUNCATE {table};
                        INSERT INTO {table} VALUES ('a','local',{available},0),('b','local',2,0),('a','other',5,0)
                        """);
                    var result = await Run(second, mode);
                    Assert.Equal(debitA > 0 ? ProcessActivationDisposition.Completed : ProcessActivationDisposition.Failed,
                        result.Decision.Disposition);
                    await using var query = db.CreateCommand($"""
                        SELECT (SELECT units={available-debitA} AND observation_version={debitA} FROM {table} WHERE id='a' AND tenant='local')
                            AND (SELECT units={2-debitB} AND observation_version={debitB} FROM {table} WHERE id='b' AND tenant='local')
                            AND (SELECT units=5 AND observation_version=0 FROM {table} WHERE tenant='other')
                        """);
                    Assert.Equal(true, await query.ExecuteScalarAsync());
                    return result;
                }

                var baseline = await Check(PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations);
                var candidate = await Check(pipeline);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                    System.Text.Json.JsonSerializer.Serialize(candidate.Decision.Evidence));
                Assert.Equal(baseline.Evidence.CompletedOperations.Count, candidate.Evidence.CompletedOperations.Count);
                foreach (var (node, result) in baseline.Evidence.CompletedOperations)
                {
                    var actual = candidate.Evidence.CompletedOperations[node];
                    Assert.Equal(result.Value, actual.Value);
                    Assert.Equal(result.Failure?.Code, actual.Failure?.Code);
                }
            }
            Assert.Equal(4, batches.Count);
            await Execute($"UPDATE {table} SET units=2 WHERE tenant='local'");
            var denied = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                Run("b", pipeline, (_, row) => ValueTask.FromResult(row.Entity.EntityId.Value != "b")));
            Assert.IsType<UnauthorizedAccessException>(denied.InnerException);
            Assert.Single(denied.Evidence.CompletedOperations);
            Assert.NotNull(denied.Evidence.InterruptedOperation);

            // The second guard runs in the same transaction after the batch has
            // applied the first debit. Its refusal must undo that debit too.
            var guardedRows = new List<string>();
            var refused = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                Run("b", pipeline, check: async (_, tx, row) =>
                {
                    guardedRows.Add(row.Entity.EntityId.Value);
                    if (row.Entity.EntityId.Value == "b")
                    {
                        await using var read = new NpgsqlCommand(
                            $"SELECT units FROM {table} WHERE tenant='local' AND id='a'", tx.Connection, tx);
                        Assert.Equal(1, await read.ExecuteScalarAsync());
                        throw new UnauthorizedAccessException();
                    }
                }));
            Assert.IsType<UnauthorizedAccessException>(refused.InnerException);
            Assert.Equal(["a", "b"], guardedRows);
            Assert.Equal(denied.Evidence.InterruptedOperation, refused.Evidence.InterruptedOperation);
            Assert.Single(refused.Evidence.CompletedOperations);

            // Simulate a lost fence even though the row was locked. The second
            // result must never be authorized or reported as an interrupted debit.
            await Execute($"""
                CREATE FUNCTION skip_{suffix}() RETURNS trigger LANGUAGE plpgsql AS 'BEGIN RETURN NULL; END';
                CREATE TRIGGER veto BEFORE UPDATE ON {table} FOR EACH ROW EXECUTE FUNCTION skip_{suffix}()
                """);
            var authorized = new List<string>();
            var veto = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                Run("b", pipeline, (_, row) =>
                {
                    authorized.Add(row.Entity.EntityId.Value);
                    return ValueTask.FromResult(true);
                }));
            Assert.IsType<ObservationConcurrencyConflictException>(veto.InnerException);
            Assert.Empty(veto.Evidence.CompletedOperations);
            Assert.Equal(Assert.Single(denied.Evidence.CompletedOperations).Key, veto.Evidence.InterruptedOperation);
            Assert.Equal(["a"], authorized);
            await using var unchanged = db.CreateCommand($"SELECT bool_and(units=2 AND observation_version=0) FROM {table} WHERE tenant='local'");
            Assert.Equal(true, await unchanged.ExecuteScalarAsync());
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {table}; DROP FUNCTION IF EXISTS skip_{suffix}()");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ProjectedLinesShareOneFencedCommandAndRetainTheExactFailingNode() =>
        await CheckProjectedLines(false);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PipelinedEvaluationPreservesEvidenceAndRollsBackBothDebits() =>
        await CheckProjectedLines(true);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task RejectedSecondDebitDoesNotChangeLaterAuthorizationOrExecutionEvidence()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var model = new OpenAfterTwo();
        var seen = new List<string>();
        EphemeralProcessExecutor Bind(PostgresAtomicWriteMode mode) =>
            EphemeralProcessExecutor.BindAtomic(storage.BindAtomic(model.Definition, Scope, model.Dependencies, (_, row) =>
            {
                seen.Add(row.Entity.EntityId.Value);
                return ValueTask.FromResult(true);
            }, mode));
        var pipeline = Bind(PostgresAtomicWriteMode.PipelinedLockedUpdates);
        var sequential = Bind(PostgresAtomicWriteMode.Sequential);
        var input = PortableValue.Concrete(model.Definition.Definition.Input,
            ObservationValue.FromObject(new InputLines("sku", new("a", "local", 1), new("b", "local", 1))));

        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            await Execute($"""
                CREATE TABLE {stock}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))
                """);
            // Keep a single binding through repeated rejections, recovery and another rejection.
            foreach (var units in new[] { 1, 1, 2, 2, 1 })
            {
                async Task<EphemeralProcessResult> Check(EphemeralProcessExecutor executor)
                {
                    await Execute($"TRUNCATE {stock},{orders}; INSERT INTO {stock} VALUES ('sku','local',{units},0)");
                    seen.Clear();
                    var result = await executor.ExecuteAtomicAsync(OperationContext.Create(), Attempt, input,
                        new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                            InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(5));
                    var placed = units == 2;
                    Assert.Equal(placed ? new[] { "sku", "sku", "a", "b" } : new[] { "sku", "sku" }, seen);
                    Assert.Equal(placed ? 4 : 2, result.Evidence.CompletedOperations.Count);
                    Assert.Equal(placed ? ProcessActivationDisposition.Completed : ProcessActivationDisposition.Failed,
                        result.Decision.Disposition);
                    await using var query = db.CreateCommand($"""
                        SELECT (SELECT units={(placed ? 0 : 1)} AND observation_version={(placed ? 2 : 0)} FROM {stock})
                            AND (SELECT count(*) FROM {orders})={(placed ? 2 : 0)}
                        """);
                    Assert.Equal(true, await query.ExecuteScalarAsync());
                    return result;
                }

                var baseline = await Check(sequential);
                var candidate = await Check(pipeline);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                    System.Text.Json.JsonSerializer.Serialize(candidate.Decision.Evidence));
            }
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {stock},{orders}");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CreationBatchesFollowContinuationsAcrossNodeIdsAndRetainConflictEvidence()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var model = new OpenMany();
        static Stock Line(int i) => new($"o{i}", "local", 1);
        var input = new LongOrder(Line(0), Line(1), Line(2), Line(3), Line(4), Line(5),
            Line(6), Line(7), Line(8), Line(9), Line(10), Line(11), Line(12), Line(13),
            Line(14), Line(15), Line(16), Line(17), Line(18), Line(19), Line(20), Line(21),
            Line(22), Line(23), Line(24), Line(25), Line(26), Line(27), Line(28), Line(29),
            Line(30), Line(31), Line(32), Line(33));
        var sizes = new System.Collections.Concurrent.ConcurrentQueue<int>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is string sql &&
                    sql.StartsWith("WITH ", StringComparison.Ordinal) && sql.Contains(orders))
                    sizes.Enqueue(sql.Split("INSERT INTO").Length - 1);
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<EphemeralProcessResult> Run(PostgresAtomicWriteMode mode, int? conflict)
        {
            await Execute($"TRUNCATE {stock},{orders}; INSERT INTO {stock} VALUES ('a','local',1,0),('b','local',1,0)");
            if (conflict is int index)
                await Execute($"INSERT INTO {orders} VALUES ('o{index}','local',true,0)");
            var binding = storage.BindAtomic(model.Definition, Scope, model.Dependencies, Allow, mode);
            var result = await EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(model.Definition.Definition.Input, ObservationValue.FromObject(input)),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(5));
            bool success = conflict is null;
            Assert.Equal(success ? ProcessActivationDisposition.Completed : ProcessActivationDisposition.Failed,
                result.Decision.Disposition);
            Assert.Equal(conflict is int failed ? failed + 3 : 36, result.Evidence.CompletedOperations.Count);
            Assert.Null(result.Evidence.InterruptedOperation);
            await using var verify = db.CreateCommand($"""
                SELECT (SELECT count(*) FROM {stock} WHERE units={(success ? 0 : 1)}
                    AND observation_version={(success ? 1 : 0)})=2
                AND (SELECT count(*) FROM {orders})={(success ? 34 : 1)}
                AND (SELECT count(*) FROM {orders} WHERE reserved)={(success ? 0 : 1)}
                """);
            Assert.Equal(true, await verify.ExecuteScalarAsync());
            return result;
        }

        try
        {
            await Execute($"""
                CREATE TABLE {stock}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))
                """);
            foreach (var conflict in new int?[] { null, 8, 15, 16, 17, 31, 32, 33 })
            {
                var baseline = await Run(PostgresAtomicWriteMode.Sequential, conflict);
                foreach (var mode in new[] { PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations,
                             PostgresAtomicWriteMode.PipelinedPrimaryKeyWrites })
                {
                    sizes.Clear();
                    var actual = await Run(mode, conflict);
                    Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                        System.Text.Json.JsonSerializer.Serialize(actual.Decision.Evidence));
                    foreach (var (node, operation) in baseline.Evidence.CompletedOperations)
                    {
                        var observed = actual.Evidence.CompletedOperations[node];
                        Assert.Equal(operation.Value, observed.Value);
                        Assert.Equal(operation.Failure?.Code, observed.Failure?.Code);
                    }
                    if (conflict is null && mode == PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations)
                        Assert.Equal(new[] { 16, 16, 2 }, sizes);
                    if (conflict is null && mode == PostgresAtomicWriteMode.PipelinedPrimaryKeyWrites)
                        Assert.Equal(new[] { 32, 2 }, sizes);
                }
            }
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {stock},{orders}");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task OrderedPrimaryKeyCommandsPreserveRepeatedTableConflicts() =>
        await CheckProjectedLines(true, ordered: true);

    static async Task CheckProjectedLines(bool pipeline, bool ordered = false)
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var single = new OpenLines();
        var pair = new OpenAfterTwo();
        var (definition, dependencies, provenance) = pipeline
            ? (pair.Definition, pair.Dependencies, pair.Provenance)
            : (single.Definition, single.Dependencies, single.Provenance);
        var extra = pipeline ? 1 : 0;
        var fused = 0;
        string? lastCommand = null;
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is string sql && sql.StartsWith("WITH ", StringComparison.Ordinal)
                    && sql.Contains(stock) && sql.Contains(orders))
                {
                    Interlocked.Increment(ref fused);
                    lastCommand = sql;
                }
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<EphemeralProcessResult> Run(InputLines lines, PostgresAtomicWriteMode mode,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>>? authorize = null)
        {
            var binding = storage.BindAtomic(definition, Scope, dependencies, authorize ?? Allow, mode);
            return await EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(definition.Definition.Input, ObservationValue.FromObject(lines)),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), provenance), TimeSpan.FromSeconds(5));
        }

        var combined = ordered ? PostgresAtomicWriteMode.PipelinedPrimaryKeyWrites
            : pipeline ? PostgresAtomicWriteMode.PipelinedLockedUpdates
            : PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations;
        try
        {
            await Execute($"""
                CREATE TABLE {stock}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))
                """);
            foreach (var (existing, second, units, operations) in new[]
            {
                ("", "b", 1, 3), ("a", "b", 1, 2), ("b", "b", 1, 3),
                ("", "a", 1, 3), ("", "b", -1, 3), ("a", "b", -1, 2)
            })
            {
                var lines = new InputLines("sku", new("a", "local", 1), new(second, "local", units));
                async Task<EphemeralProcessResult> Check(PostgresAtomicWriteMode mode)
                {
                    await Execute($"TRUNCATE {stock},{orders}; INSERT INTO {stock} VALUES ('sku','local',2,0)");
                    if (existing != "") await Execute($"INSERT INTO {orders} VALUES ('{existing}','local',true,0)");
                    var result = await Run(lines, mode);
                    var success = existing == "" && second == "b" && units > 0;
                    Assert.Equal(success ? ProcessActivationDisposition.Completed : ProcessActivationDisposition.Failed,
                        result.Decision.Disposition);
                    Assert.Equal(operations + extra, result.Evidence.CompletedOperations.Count);
                    await using var query = db.CreateCommand($"""
                        SELECT (SELECT units={(success ? 1 - extra : 2)} AND observation_version={(success ? 1 + extra : 0)} FROM {stock})
                            AND (SELECT count(*) FROM {orders})={(success ? 2 : existing == "" ? 0 : 1)}
                            AND (SELECT count(*) FROM {orders} WHERE reserved)={(existing == "" ? 0 : 1)}
                        """);
                    Assert.Equal(true, await query.ExecuteScalarAsync());
                    return result;
                }

                var baseline = await Check(PostgresAtomicWriteMode.Sequential);
                var candidate = await Check(combined);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                    System.Text.Json.JsonSerializer.Serialize(candidate.Decision.Evidence));
                foreach (var (node, operation) in baseline.Evidence.CompletedOperations)
                {
                    var actual = candidate.Evidence.CompletedOperations[node];
                    Assert.Equal(operation.Value, actual.Value);
                    Assert.Equal(operation.Failure?.Code, actual.Failure?.Code);
                }
            }
            if (!ordered)
            {
                Assert.Equal(4, fused);
                Assert.NotNull(lastCommand);
                Assert.Equal(2, lastCommand.Split("ON CONFLICT").Length);
                Assert.DoesNotContain("count(*)", lastCommand);
                Assert.Contains("COALESCE", lastCommand);
            }
            await Execute($"TRUNCATE {orders}");
            if (pipeline)
            {
                // Even an invalid projected write cannot displace an earlier denial.
                var seen = new List<string>();
                var stopped = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                    Run(new("sku", new("a", "other", 1), new("b", "local", 1)), combined,
                        (_, row) =>
                        {
                            seen.Add(row.Entity.EntityId.Value);
                            return ValueTask.FromResult(seen.Count < 2);
                        }));
                Assert.IsType<UnauthorizedAccessException>(stopped.InnerException);
                Assert.Equal(new[] { "sku", "sku" }, seen);
                Assert.Single(stopped.Evidence.CompletedOperations);
            }
            var denied = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                Run(new("sku", new("a", "local", 1), new("b", "local", 1)), combined,
                    (_, row) => ValueTask.FromResult(row.Entity.EntityId.Value != "b")));
            Assert.IsType<UnauthorizedAccessException>(denied.InnerException);
            Assert.Equal(2 + extra, denied.Evidence.CompletedOperations.Count);
            Assert.NotNull(denied.Evidence.InterruptedOperation);
            await using var rolledBack = db.CreateCommand(
                $"SELECT (SELECT units=2 AND observation_version=0 FROM {stock}) AND NOT EXISTS (TABLE {orders})");
            Assert.Equal(true, await rolledBack.ExecuteScalarAsync());
            if (ordered)
            {
                // Simulate a lost write fence by suppressing just the second UPDATE.
                // A sequence is not transactional, so it witnesses even a rolled-back INSERT.
                await Execute($"""
                    TRUNCATE {orders}, {stock};
                    INSERT INTO {stock} VALUES ('sku','local',2,0);
                    CREATE SEQUENCE {orders}_attempt;
                    ALTER TABLE {orders} ADD COLUMN attempt bigint DEFAULT nextval('{orders}_attempt');
                    CREATE FUNCTION {stock}_suppress() RETURNS trigger LANGUAGE plpgsql AS $$
                    BEGIN
                        IF NEW.units = 0 THEN RETURN NULL; END IF;
                        RETURN NEW;
                    END $$;
                    CREATE TRIGGER suppress BEFORE UPDATE ON {stock} FOR EACH ROW EXECUTE FUNCTION {stock}_suppress();
                    """);
                var input = new InputLines("sku", new("a", "local", 1), new("b", "local", 1));
                var lost = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run(input, combined));
                Assert.IsType<ObservationConcurrencyConflictException>(lost.InnerException);
                await using var untouched = db.CreateCommand(
                    $"SELECT NOT is_called AND (SELECT units = 2 FROM {stock}) FROM {orders}_attempt");
                Assert.Equal(true, await untouched.ExecuteScalarAsync());
                await Execute($"""
                    DROP TRIGGER suppress ON {stock};
                    ALTER TABLE {stock} ADD CHECK (1 / units >= 0);
                    """);
                var failed = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run(input, combined));
                Assert.Equal(PostgresErrorCodes.DivisionByZero, Assert.IsType<PostgresException>(failed.InnerException).SqlState);
                Assert.Equal(true, await untouched.ExecuteScalarAsync());
            }
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {stock},{orders}");
            if (ordered) await Execute($"DROP SEQUENCE IF EXISTS {orders}_attempt; DROP FUNCTION IF EXISTS {stock}_suppress()");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task IndependentCreationsPreserveTheOrderedPrefixAndFullTrace() =>
        await CheckCreationPrefix(PostgresAtomicWriteMode.IndependentCreations);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task FinalInsertConfirmsPrimaryKeyChainWithoutParentUpdate() =>
        await CheckCreationPrefix(PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations);

    static async Task CheckCreationPrefix(PostgresAtomicWriteMode mode)
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var model = new OpenPair();
        var statements = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) =>
                System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is string sql && sql.Contains(stock) && sql.Contains(orders)
                    && sql.StartsWith("WITH ", StringComparison.Ordinal))
                    statements.Enqueue(sql);
            }
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }

        async Task<EphemeralProcessResult> Run(bool batch, int units = 1,
            Func<OperationContext, EntitySnapshot, ValueTask<bool>>? authorize = null)
        {
            var binding = storage.BindAtomic(model.Definition, Scope, model.Dependencies, authorize ?? Allow,
                completionMode: batch ? PostgresAtomicCompletionMode.RollbackIfUnwritten : PostgresAtomicCompletionMode.Commit,
                writeMode: batch ? mode : PostgresAtomicWriteMode.Sequential);
            return await EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(model.Definition.Definition.Input,
                    ObservationValue.FromObject(new Stock("pair", "local", units))),
                new(Scope, new("correlation"), new(InteractionDurabilityDemand.ActivationLocal,
                    InteractionVisibilityDemand.ActivationLocal), model.Provenance), TimeSpan.FromSeconds(5));
        }

        try
        {
            await Execute($"""
                CREATE TABLE {stock}(id text, tenant text, units int, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))
                """);
            // The second transition rejects negative units. A preceding identity conflict must still win.
            foreach (var (seed, units, expected) in new[]
            {
                ("", 1, 2),
                ($"INSERT INTO {stock} VALUES ('pair','local',9,0)", 1, 1),
                ($"INSERT INTO {orders} VALUES ('pair','local',true,0)", 1, 2),
                ("", -1, 2),
                ($"INSERT INTO {stock} VALUES ('pair','local',9,0)", -1, 1)
            })
            {
                async Task<EphemeralProcessResult> Check(bool batch)
                {
                    await Execute($"TRUNCATE {stock}, {orders}; {seed}");
                    var result = await Run(batch, units);
                    var success = seed.Length == 0 && units > 0;
                    Assert.Equal(success ? ProcessActivationDisposition.Completed : ProcessActivationDisposition.Failed,
                        result.Decision.Disposition);
                    Assert.Equal(expected, result.Evidence.CompletedOperations.Count);
                    if (!success)
                        Assert.Equal(seed.Length == 0 ? PostgresPersistenceRegistration.TransitionRejectedCode : "processes.atomic.conflict",
                            Assert.Single(result.Evidence.CompletedOperations.Values, x => !x.IsSuccessful).Failure!.Code);
                    await using var query = db.CreateCommand($"SELECT (SELECT count(*) FROM {stock}) + (SELECT count(*) FROM {orders})");
                    Assert.Equal(success ? 2L : seed.Length == 0 ? 0L : 1L, await query.ExecuteScalarAsync());
                    return result;
                }

                var baseline = await Check(false);
                var candidate = await Check(true);
                // Source references use ImmutableArray, whose default equality compares backing storage.
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(baseline.Decision.Evidence),
                    System.Text.Json.JsonSerializer.Serialize(candidate.Decision.Evidence));
                foreach (var (node, operation) in baseline.Evidence.CompletedOperations)
                {
                    var actual = candidate.Evidence.CompletedOperations[node];
                    Assert.Equal(operation.Value, actual.Value);
                    Assert.Equal(operation.Failure?.Code, actual.Failure?.Code);
                }
            }
            Assert.Equal(3, statements.Count);
            Assert.All(statements, sql =>
            {
                if (mode == PostgresAtomicWriteMode.LockedUpdateAndPrimaryKeyCreations)
                {
                    Assert.DoesNotContain("count(*)", sql);
                    Assert.EndsWith("FROM w0", sql);
                }
                else
                    Assert.Contains("ON CONFLICT", sql);
            });
            await Execute($"TRUNCATE {stock}, {orders}");
            var denied = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() =>
                Run(true, authorize: (context, row) => new(row.Entity.Observation.Value.TryGetProperty("Units", out _))));
            Assert.IsType<UnauthorizedAccessException>(denied.InnerException);
            Assert.Single(denied.Evidence.CompletedOperations);
            Assert.NotNull(denied.Evidence.InterruptedOperation);
            await using var empty = db.CreateCommand($"SELECT count(*) FROM {stock}");
            Assert.Equal(0L, await empty.ExecuteScalarAsync());
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {stock}, {orders}");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CreationFencesSubjectAndPartitionEvenWithoutALockedParent()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, "unused_stock", orders);
        var model = new OpenOrder();
        var binding = storage.BindAtomic(model.Definition, Scope, model.Dependencies, Allow);

        async Task<EphemeralProcessResult> Run(Stock input) =>
            await EphemeralProcessExecutor.BindAtomic(binding).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(model.Definition.Definition.Input, ObservationValue.FromObject(input)),
                new(new("shop", "local"), new("correlation"),
                    new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), model.Provenance),
                TimeSpan.FromSeconds(5));

        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id))
                """);
            await setup.ExecuteNonQueryAsync();
            var valid = new Stock("direct", "local", 1);
            var refused = await Run(valid with { Units = -1 });
            Assert.Equal(ProcessActivationDisposition.Completed, refused.Decision.Disposition);
            Assert.False(refused.Decision.State.Terminal!.Detail!.Value!.Value!.Value.GetBoolean());
            await using var empty = db.CreateCommand($"SELECT count(*) FROM {orders}");
            Assert.Equal(0L, await empty.ExecuteScalarAsync());
            foreach (var invalid in new[] { valid with { Id = "other" }, valid with { Tenant = "other" } })
            {
                var error = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run(invalid));
                Assert.IsType<InvalidOperationException>(error.InnerException);
            }

            var results = await Task.WhenAll(Run(valid), Run(valid));
            Assert.Single(results, a => a.Decision.Disposition == ProcessActivationDisposition.Completed);
            var loser = Assert.Single(results, a => a.Decision.Disposition == ProcessActivationDisposition.Failed);
            Assert.Equal("processes.atomic.conflict", Assert.Single(loser.Evidence.CompletedOperations).Value.Failure?.Code);
            await using var state = db.CreateCommand($"SELECT id, tenant, observation_version FROM {orders}");
            await using var rows = await state.ExecuteReaderAsync();
            Assert.True(await rows.ReadAsync());
            Assert.Equal("direct", rows.GetString(0));
            Assert.Equal("local", rows.GetString(1));
            Assert.Equal(0L, rows.GetInt64(2));
            Assert.False(await rows.ReadAsync());
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {orders}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CreatePreflightChecksOnlyWrittenTargetsAndPreservesScopedConflictKeys()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var name = "legacy_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, "absent_stock", name);
        var command = storage.PrepareAtomic(new CreateOrder(), Scope, Allow, TimeSpan.FromSeconds(5));

        async Task Execute(string sql)
        {
            await using var statement = db.CreateCommand(sql);
            await statement.ExecuteNonQueryAsync();
        }

        async Task Reject(string code)
        {
            var error = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => command.ValidateCreateMappingsAsync());
            Assert.Equal(code, error.Code);
            Assert.Contains(name, error.Table);
            if (code == PostgresSchemaDiagnosticCodes.KeyMismatch)
                Assert.Contains("ON CONFLICT (tenant, id)", error.Message);
        }

        try
        {
            await Reject(PostgresSchemaDiagnosticCodes.TableMissing);
            await Execute($"CREATE TABLE {name}(id text PRIMARY KEY, tenant text NOT NULL, reserved boolean, observation_version int)");
            await Reject(PostgresSchemaDiagnosticCodes.ColumnMismatch);
            await Execute($"ALTER TABLE {name} ALTER observation_version TYPE bigint");
            await Reject(PostgresSchemaDiagnosticCodes.KeyMismatch);
            await Execute($"""
                CREATE UNIQUE INDEX ON {name}(tenant,id) WHERE reserved;
                CREATE UNIQUE INDEX ON {name}(tenant,lower(id));
                CREATE UNIQUE INDEX ON {name}(tenant,id,reserved);
                """);
            await Reject(PostgresSchemaDiagnosticCodes.KeyMismatch);
            await Execute($"ALTER TABLE {name} ADD CONSTRAINT deferred_{name} UNIQUE (tenant,id) DEFERRABLE");
            await Reject(PostgresSchemaDiagnosticCodes.KeyMismatch);
            await Execute($"CREATE UNIQUE INDEX ON {name}(id,tenant) INCLUDE (reserved)");
            await Reject(PostgresSchemaDiagnosticCodes.KeyMismatch);
            await Execute($"ALTER TABLE {name} DROP CONSTRAINT deferred_{name}");
            await command.ValidateCreateMappingsAsync();
            await Execute($"ALTER TABLE {name} ADD source text NOT NULL");
            await Reject(PostgresSchemaDiagnosticCodes.ColumnMismatch);
            await Execute($"ALTER TABLE {name} ALTER source SET DEFAULT 'local'");
            await command.ValidateCreateMappingsAsync();
            await using var count = db.CreateCommand($"SELECT count(*) FROM {name}");
            Assert.Equal(0L, await count.ExecuteScalarAsync());
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {name}");
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CreationAuthorizesTheCandidateAndCommitsOnlyWithTheRemainingTransitions()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var model = new CreateOrder();
        var process = model.Definition;
        var binding = storage.BindAtomic(process, Scope, model.Dependencies, Allow);
        Assert.Throws<ArgumentException>(() => storage.PrepareTransition(Orders, CreateOrder.Create));

        async Task<EphemeralProcessResult> Run(string id, IAtomicProcessBinding target) =>
            await EphemeralProcessExecutor.BindAtomic(target).ExecuteAtomicAsync(OperationContext.Create(),
                Attempt, PortableValue.Concrete(process.Definition.Input, ObservationValue.FromString(id)),
                new(new("shop", "local"), new("correlation"),
                    new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), model.Provenance),
                TimeSpan.FromSeconds(5));

        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text CHECK (id <> 'blocked'), tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('blocked','local',2,0), ('invalid','local',-1,0), ('empty','local',0,0), ('ready','local',5,0);
                """);
            await setup.ExecuteNonQueryAsync();

            // An unrelated SQL failure must escape the process, not become a duplicate.
            var rejected = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("blocked", binding));
            Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>(rejected.InnerException).SqlState);

            await storage.PrepareAtomic(model, Scope, Allow, TimeSpan.FromSeconds(5))
                .WithConflictRetries(2).ValidateCreateMappingsAsync();
            var calls = 0;
            // Suspend both participant kinds. The read succeeds, then creation
            // fails after suspension. Later attempts must see only their own evidence.
            var denied = storage.BindAtomic(process, Scope, model.Dependencies, async (_, _) =>
            {
                await Task.Yield();
                return ++calls == 1;
            });
            var failure = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("ready", denied));
            Assert.IsType<UnauthorizedAccessException>(failure.InnerException);
            Assert.Equal(2, calls);
            Assert.Single(failure.Evidence.CompletedOperations);
            Assert.NotNull(failure.Evidence.InterruptedOperation);

            // Reject at creation, then reject after both the insert and its first update.
            foreach (var (id, steps) in new[] { ("invalid", 2), ("empty", 4) })
            {
                var failed = await Run(id, binding);
                Assert.Equal(ProcessActivationDisposition.Failed, failed.Decision.Disposition);
                Assert.Equal(steps, failed.Evidence.CompletedOperations.Count);
                Assert.Contains(failed.Evidence.CompletedOperations.Values, op => op.Failure?.Code == "processes.atomic.transitionRejected");
            }
            await using var count = db.CreateCommand($"SELECT count(*) FROM {orders}");
            Assert.Equal(0L, await count.ExecuteScalarAsync());

            var attempts = await Task.WhenAll(Run("ready", binding), Run("ready", binding));
            Assert.Single(attempts, a => a.Decision.Disposition == ProcessActivationDisposition.Completed);
            Assert.Single(attempts, a => a.Decision.Disposition == ProcessActivationDisposition.Failed);
            Assert.Equal(ProcessActivationDisposition.Failed, (await Run("ready", binding)).Decision.Disposition);
            await using var result = db.CreateCommand($"""
                SELECT o.id || '/' || o.reserved || '/' || o.observation_version || '/' || s.units
                FROM {orders} o JOIN {stock} s USING (tenant,id)
                """);
            Assert.Equal(1L, await count.ExecuteScalarAsync());
            Assert.Equal("ready/true/1/4", await result.ExecuteScalarAsync());
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {orders}, {stock}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task TwoEntitiesAndReadShareOneTransactionAndOnlyTerminalSuccessCommits()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = Storage(db, stock, orders);
        var process = Define(Metadata.RequireAtomicity(ProcessIsolation.Serializable));
        var binding = storage.BindAtomic(process, Scope, Participants(), Allow);

        async Task<EphemeralProcessResult> Run(string order, IAtomicProcessBinding target,
            string tenant = "local", CancellationToken token = default) =>
            await EphemeralProcessExecutor.BindAtomic(target).ExecuteAtomicAsync(OperationContext.Create().WithCancellationToken(token),
                Attempt, PortableValue.Concrete(process.Definition.Input, ObservationValue.FromString(order)),
                new(new("shop", tenant), new("correlation"),
                    new(InteractionDurabilityDemand.ActivationLocal, InteractionVisibilityDemand.ActivationLocal), Source),
                TimeSpan.FromSeconds(5));

        async Task<string> State()
        {
            await using var query = db.CreateCommand($"""
                SELECT s.units || '/' || s.observation_version || '/' || o.reserved || '/' || o.observation_version
                FROM {stock} s JOIN {orders} o USING (tenant) WHERE s.tenant = 'local' AND o.id = 'ready'
                """);
            return (string)(await query.ExecuteScalarAsync())!;
        }

        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL,
                    CHECK (observation_version = 0 OR current_setting('transaction_isolation') = 'serializable'), PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL,
                    CHECK (id <> 'subject' OR observation_version = 0 OR current_setting('transaction_isolation') = 'repeatable read'),
                    PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('sku','local',5,0);
                INSERT INTO {orders} VALUES ('pending','local',false,0), ('ready','local',false,0), ('done','local',true,1);
                """);
            await setup.ExecuteNonQueryAsync();
            var before = await State();
            Assert.Equal("5/0/false/0", before);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run("ready", binding, "foreign"));
            foreach (var order in new[] { "missing", "done" })
            {
                var failed = await Run(order, binding);
                Assert.Equal(ProcessActivationDisposition.Failed, failed.Decision.Disposition);
                Assert.Equal(2, failed.Evidence.CompletedOperations.Count);
                Assert.Equal(before, await State());
            }

            // A second connection still observes the old committed rows after both provisional writes.
            var snapshots = new List<string>();
            var inspected = storage.BindAtomic(process, Scope, Participants(), async (_, _) =>
            {
                snapshots.Add(await State());
                return snapshots.Count < 3;
            });
            var blockedRead = await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("ready", inspected));
            Assert.IsType<UnauthorizedAccessException>(blockedRead.InnerException);
            Assert.Equal([before, before, before], snapshots);
            Assert.Equal(before, await State());

            var broken = storage.BindAtomic(process, Scope, Participants(_ => throw new IOException("failed read")), Allow);
            await Assert.ThrowsAsync<EphemeralProcessExecutionException>(() => Run("ready", broken));
            Assert.Equal(before, await State());
            using var stop = new CancellationTokenSource();
            var interrupted = storage.BindAtomic(process, Scope, Participants(s => { stop.Cancel(); return s!.Units; }), Allow);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run("ready", interrupted, token: stop.Token));
            Assert.Equal(before, await State());

            var service = Service.Define(new("shop"), new("1"), Source).Require(new("orders.confirm"))
                .Operation("confirm").Run(process).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
            var policy = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));
            var runtime = storage.BindAtomicService(service, process, Scope, Participants(), policy);
            var input = ObservationValue.FromString("ready");
            var denied = await runtime.ExecuteProcessAsync(OperationContext.Create(), "confirm", Attempt, input);
            Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
            Assert.Equal(before, await State());
            var actor = new PrincipalRef("alice", PrincipalKind.User);
            var tenant = new ScopeRef("local", "tenant");
            var context = OperationContext.Create().WithIdentityContext(new IdentityContext(actor,
                EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
                Grants: [new(actor, tenant, ["orders.confirm"], "tests")]));
            var restricted = storage.BindAtomic(process, Scope, Participants(), (_, row) =>
                ValueTask.FromResult(!row.Entity.Observation.Fields.ContainsKey(nameof(Order.Reserved))));
            var limited = new ServiceRuntime(service, [new ServiceEphemeralProcessBinding("confirm", restricted)], policy);
            var forbidden = await limited.ExecuteProcessAsync(context, "confirm", Attempt, input);
            Assert.Equal(ApiResultKind.Forbidden, forbidden.Kind);
            Assert.Equal(before, await State());
            var success = await runtime.ExecuteProcessAsync(context, "confirm", Attempt, input);
            Assert.Equal(ApiResultKind.Success, success.Kind);
            Assert.Equal(4, success.Outcome!.Decision.State.Terminal.RequireOutput<int>());
            Assert.Equal("4/1/true/1", await State());

            await AssertPointReadGuards(storage, context, policy);
            await AssertAdmissionRoute(storage, context, policy);
            await AssertSubjectRoute(db, storage, orders, context, policy);
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {orders}, {stock}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    static Dictionary<Admission, ApiResultKind> Responses() => new()
    {
        [Admission.Accepted] = ApiResultKind.Accepted,
        [Admission.Missing] = ApiResultKind.NotFound,
        [Admission.Conflict] = ApiResultKind.Conflict
    };

    [Fact]
    public void GeneratedSubjectResponsesAreCompleteAndFrozenAtRegistration()
    {
        var process = new AdmitOrder();
        Assert.Equal(ProcessIsolation.ReadCommitted, process.Definition.Definition.AtomicIsolation);
        var declaration = Service.Define(new("orders"), new("1"), process.Provenance)
            .Operation("admit").Run(process.Definition).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
        var route = new HttpBinding("POST", "/orders/{id}/admit",
            [new("id", HttpParameterSource.Route, typeof(string))], body: null);
        var outcomes = Responses();
        SubjectProcessResponses<Admission> Project() =>
            ServiceApiProjection.ProjectSubjectResponses(declaration, "admit", process.Definition, route, outcomes);

        var projection = Project();
        outcomes[Admission.Conflict] = ApiResultKind.NoContent;
        Assert.Equal("services.subjectSuccessConflict", Assert.Throws<PreparationArgumentException>(Project).Code);
        outcomes.Remove(Admission.Conflict);
        Assert.Equal("services.outcomeCoverage", Assert.Throws<PreparationArgumentException>(Project).Code);
        outcomes[(Admission)99] = ApiResultKind.Conflict;
        Assert.Equal("services.outcomeCoverage", Assert.Throws<PreparationArgumentException>(Project).Code);
        Assert.Throws<InvalidOperationException>(() => projection.Status((Admission)99));
        foreach (var (value, kind) in Responses())
        {
            var result = Assert.Single(projection.Endpoint.Operation.Results, r => r.Kind == kind);
            Assert.Equal(result.Http!.StatusCode, projection.Status(value));
        }
    }

    static ServiceProcessEndpointBuilder<string, Admission> Operation(ProcessModel<string, Admission> model) =>
        Service.Define(new("orders"), new("1"), model.Provenance).Require(new("orders.confirm"))
            .Operation("admit").RunEphemerally(model, TimeSpan.FromSeconds(5));

    static ServiceSubjectApi<Admission> AdmissionApi(ProcessModel<string, Admission> model) =>
        Operation(model).PostSubject("/orders/{orderId}/admit", r => r
            .Accepted(Admission.Accepted)
            .NotFound(Admission.Missing)
            .Conflict(Admission.Conflict), subject: "orderId");

    [Fact]
    public void SubjectDeclarationRejectsIncompleteOrDuplicateMappingsAndMissingAtomicity()
    {
        var model = new AdmitOrder();
        var operation = Operation(model);
        var incomplete = Assert.Throws<PreparationArgumentException>(() =>
            operation.PostSubject("/{id}", r => r.Accepted(Admission.Accepted)));
        Assert.Equal("services.outcomeCoverage", incomplete.Code);
        var duplicate = Assert.Throws<ArgumentException>(() => operation.PostSubject("/{id}",
            r => r.Conflict(Admission.Missing).NotFound(Admission.Missing)));
        Assert.Contains("Missing", duplicate.Message);
        var api = AdmissionApi(model);
        var document = Service.Define(new("orders"), new("1"), model.Provenance).Require(new("orders.confirm"))
            .Operation("admit").Run(model.Definition).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
        Assert.Equal(document.Reference, api.Declaration.Reference);
        Assert.Equal("orderId", Assert.Single(api.Responses.Endpoint.Operation.Http!.Parameters).Name);
        var failure = Assert.Throws<ServiceBindingValidationException>(() =>
            api.BindAtomic(new ServicePersistenceBuilder().Build(), Scope, new IdentityServiceInvocationAuthorization("tenant", new("Tenant"))));
        Assert.Equal("services.binding.atomicityUnsupported", Assert.Single(failure.Validation.Diagnostics).Code);
    }

    [Theory]
    [InlineData("foreign", "foreign", "orders.confirm")]
    [InlineData("foreign", "local", "orders.confirm")]
    [InlineData("local", "foreign", "orders.confirm")]
    [InlineData("local", "local", "orders.read")]
    [InlineData("local", "local", null)]
    public async Task DeniesUnauthorizedSubjectBeforeOpeningTransaction(string tenantId, string partition, string? capability)
    {
        // No database is listening. A late check would attempt to connect and fail the test.
        using var db = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unreachable;Timeout=1");
        var storage = Storage(db, "stock", "orders").ForServices();
        var api = AdmissionApi(new AdmitOrder());
        var runtime = api.BindAtomic(storage, Scope, new IdentityServiceInvocationAuthorization("tenant", new("Tenant")));
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var tenant = new ScopeRef(tenantId, "tenant", PartitionKey: partition);
        var context = OperationContext.Create().WithIdentityContext(new IdentityContext(actor,
            EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: capability is null ? [] : [new(actor, tenant, [capability], "tests")]));

        var result = await runtime.ExecuteProcessAsync(context, api.OperationId, Attempt, ObservationValue.FromString("pending"));

        Assert.Equal(ApiResultKind.Forbidden, result.Kind);
        Assert.Null(result.Outcome);
    }

    [Fact]
    public void AtomicModelCannotBypassExistingReceiptStorage()
    {
        using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=unreachable");
        var receipts = new PostgresTransitionReceiptStorage(new("public", "receipts", "local"), db, []);
        var persistence = Storage(db, "stock", "orders").ForServices(receipts);
        var api = AdmissionApi(new AdmitOrder());
        var policy = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));
        Assert.Throws<NotSupportedException>(() => api.BindAtomic(persistence, Scope, policy));
    }

    [Fact]
    public async Task UnscopedModelRequiresItsOwnRuntimeAndDecodesNamedTerminalEnum()
    {
        var repository = new InMemoryEntityOutboxRepository(Orders.Definition, EntityPartitionKeyPolicy.Fixed("local", "Tenant"), []);
        var storage = new ServicePersistenceBuilder().Repository(repository).Build();
        var policy = new IdentityServiceInvocationAuthorization("tenant", new("Tenant"));
        var model = new InspectOrder();
        var api = AdmissionApi(model);
        Assert.Throws<ServiceBindingValidationException>(() => api.BindAtomic(storage, Scope, policy));
        var runtime = Service.Bind(api.Declaration, model.Definition, new ServiceDependencies().Process(model), repository)
            .Build("shop", policy).Runtime;
        var actor = new PrincipalRef("alice", PrincipalKind.User);
        var tenant = new ScopeRef("local", "tenant");
        var context = OperationContext.Create().WithIdentityContext(new IdentityContext(actor,
            EffectiveScope: new([tenant], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: [new(actor, tenant, ["orders.confirm"], "tests")]));
        var input = ObservationValue.FromString("unknown");
        var result = await runtime.ExecuteProcessAsync(context, api.OperationId, Attempt, input);
        Assert.Equal(ApiResultKind.Success, result.Kind);
        Assert.Equal(Admission.Missing, result.Outcome!.Decision.State.Terminal.RequireOutput<Admission>());
        await using var app = WebApplication.CreateSlimBuilder().Build();
        Assert.Throws<ArgumentException>(() => app.MapServiceSubjectProcess(AdmissionApi(new AdmitOrder()), runtime));
        app.MapServiceSubjectProcess(api, runtime, (_, requirement) => requirement.Id);
    }

    static async Task AssertPointReadGuards(PostgresPersistenceRegistration storage,
        OperationContext context, IServiceInvocationAuthorization policy)
    {
        foreach (var (process, missing) in PointReadGuardTests.Supported())
        {
            var api = AdmissionApi(process);
            var runtime = api.BindAtomic(storage.ForServices(), Scope, policy);
            foreach (var (id, expected) in new[] { ("missing", missing), ("pending", Admission.Accepted), ("done", Admission.Conflict) })
            {
                var result = await runtime.ExecuteProcessAsync(context, api.OperationId, Attempt, ObservationValue.FromString(id));
                Assert.Equal(ApiResultKind.Success, result.Kind);
                Assert.Equal(expected, result.Outcome!.Decision.State.Terminal.RequireOutput<Admission>());
            }
        }
    }

    static async Task AssertAdmissionRoute(PostgresPersistenceRegistration storage,
        OperationContext context, IServiceInvocationAuthorization policy)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(context);
        await using var app = builder.Build();
        var process = new AdmitOrder();
        var persistence = storage.ForServices();
        var malformed = Operation(process).PostSubject("/orders/{other}/admit", r => r
            .Accepted(Admission.Accepted).Conflict(Admission.Conflict).NotFound(Admission.Missing));
        Assert.Throws<ArgumentException>(() => app.MapServiceSubjectProcess(malformed, persistence, Scope, policy));
        var admission = AdmissionApi(process);
        var denied = await admission.BindAtomic(persistence, Scope, policy).ExecuteProcessAsync(
            OperationContext.Create(), admission.OperationId, Attempt, ObservationValue.FromString("pending"));
        Assert.Equal(ApiResultKind.Forbidden, denied.Kind);
        app.MapServiceSubjectProcess(admission, persistence, Scope, policy, (_, requirement) => requirement.Id);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().Single();
        foreach (var (id, status) in new[] { ("missing", 404), ("pending", 202), ("pending", 409) })
        {
            var http = new DefaultHttpContext { RequestServices = app.Services, TraceIdentifier = $"admit/{status}" };
            http.Request.Method = "POST";
            http.Request.RouteValues["orderId"] = id;
            http.Response.Body = new MemoryStream();
            await endpoint.RequestDelegate!(http);
            Assert.Equal(status, http.Response.StatusCode);
            Assert.Equal(0, http.Response.Body.Length);
        }
    }

    static async Task AssertSubjectRoute(NpgsqlDataSource db, PostgresPersistenceRegistration storage, string orders,
        OperationContext context, IServiceInvocationAuthorization policy)
    {
        var command = ServiceMutation.ForSubject(Confirm, Metadata.RequireAtomicity(ProcessIsolation.Snapshot));
        var declaration = Service.Define(new("orders"), new("1"), Source).Require(new("orders.confirm"))
            .Operation("confirm").Run(command).ExecuteEphemerally(TimeSpan.FromSeconds(5)).Build();
        var api = storage.BindAtomicService(declaration, command, Scope,
            [ProcessDependency.Transition(Confirm)], policy);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton(context);
        await using var app = builder.Build();
        Assert.Throws<ArgumentException>(() =>
            app.MapServiceSubjectProcess(api, "confirm", command, "/orders/{other}/confirm"));
        app.MapServiceSubjectProcess(api, "confirm", command, "/orders/{id}/confirm", (_, requirement) => requirement.Id);
        var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>().Single();
        await using var insert = db.CreateCommand($"INSERT INTO {orders} VALUES ('subject','local',false,0)");
        await insert.ExecuteNonQueryAsync();
        var http = new DefaultHttpContext { RequestServices = app.Services, TraceIdentifier = "confirm/1" };
        http.Request.Method = "POST";
        http.Request.RouteValues["id"] = "subject";
        http.Response.Body = new MemoryStream();
        await endpoint.RequestDelegate!(http);
        Assert.Equal(200, http.Response.StatusCode);
        await using var verify = db.CreateCommand($"SELECT reserved FROM {orders} WHERE id='subject'");
        Assert.True((bool)(await verify.ExecuteScalarAsync())!);
    }
}
