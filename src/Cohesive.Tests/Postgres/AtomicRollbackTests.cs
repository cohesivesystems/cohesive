using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Postgres.Services;
using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Storage;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

internal sealed partial class ReservationCommands
{
    void Declare()
    {
        #region Rollback
        Process.Atomic<string, bool>("ReserveAndConfirm", async (process, orderId) =>
        {
            var reserved = await process.Transition(Reserve, "sku");
            var confirmed = await process.Transition(Confirm, orderId);
            return confirmed;
        }, id: "shop/reserve-and-confirm");
        #endregion Rollback
    }
}

public sealed class AtomicRollbackTests
{
    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task RefusalRollsBackReservationUnlessHandledNormally()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var stock = "stock_" + Guid.NewGuid().ToString("N");
        var orders = "orders_" + Guid.NewGuid().ToString("N");
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
        {
            b.TransitionReceipts(new("public", stock + "_receipts", "local"));
            b.Entity(Stocks, PostgresEntityRepositoryMapping.For(Stocks).Table("public", stock)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build());
            b.Entity(Orders, PostgresEntityRepositoryMapping.For(Orders).Table("public", orders)
                .Identity(o => o.Id, "id").Partition(o => o.Tenant, "tenant").Column(o => o.Reserved, "reserved").Build());
        }).Bind(db, authority: "shop");
        var scope = new InteractionAuthorityScope("shop", "local");
        var strict = storage.PrepareAtomic(new ReservationCommands().ReserveAndConfirm, scope,
            (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5), receipts: AtomicReceiptPolicy.StateOnly);
        var handled = storage.PrepareAtomic(new OrderCommands().ConfirmOrder, scope,
            (_, _) => ValueTask.FromResult(true), TimeSpan.FromSeconds(5), receipts: AtomicReceiptPolicy.StateOnly);
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {stock}(id text, tenant text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                CREATE TABLE {orders}(id text, tenant text, reserved boolean, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {stock} VALUES ('sku','local',2,0);
                INSERT INTO {orders} VALUES ('already','local',true,0);
                """);
            await setup.ExecuteNonQueryAsync();
            var audit = await storage.InstallAuditAsync(EntityAudit.For(Stocks).Field(s => s.Units, "Stock"));
            await using var balance = db.CreateCommand($"SELECT units FROM {stock}");
            var refusal = await strict.ExecuteAsync(OperationContext.Create(), "already");
            Assert.True(refusal.IsTransitionRejected);
            Assert.Equal(2, await balance.ExecuteScalarAsync());
            Assert.Empty((await audit.ReadAsync("local", "sku"))!.Changes);
            var result = await handled.ExecuteAsync(OperationContext.Create(), "already");
            Assert.False(result.RequireResult());
            Assert.Equal(1, await balance.ExecuteScalarAsync());
            Assert.Equal("Stock 2 → 1", Assert.Single((await audit.ReadAsync("local", "sku"))!.Changes).Summary);
        }
        finally
        {
            await using var cleanup = db.CreateCommand(
                $"DROP TABLE IF EXISTS {stock}, {orders}, {stock}__audit; DROP FUNCTION IF EXISTS {stock}__audit();");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
