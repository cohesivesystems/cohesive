using Cohesive.Adapters.Postgres;
using Cohesive.Model;
using Cohesive.Relations.Authoring;
using Cohesive.Storage;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresLocalTransactionTests
{
    public sealed record Account(string Id, string Tenant, int Units);
    public sealed record Delta(int Units);

    sealed class QueriesForAccount : QueryModel
    {
        public QueriesForAccount(DomainEntity<Account> account)
        {
            ById = Queries.WithInput<string>("id").Array("test/by-id", (q, id) =>
                q.Source(account).Where(a => a.Id == id.Value && a.Tenant == "scope")
                    .Select(a => new Account(a.Id, a.Tenant, a.Units)));
        }
        public RelationQuery<string, Account[]> ById { get; }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task TwoMappedChangesCommitOrRollBackTogether()
    {
        await using var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "local_tx_" + Guid.NewGuid().ToString("N");
        var account = new DomainModelBuilder().Entity<Account>("test/account");
        var move = account.Transition<Delta, bool>(new("test/adjust"), new("1"), t => t
            .Requires((s, d) => s.Units + d.Units >= 0, (_, _) => false)
            .Set(new("adjust-units"), s => s.Units, (s, d) => s.Units + d.Units).Return(true));
        var mapping = PostgresEntityRepositoryMapping.For(account).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "units").Build();
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(account, mapping));
        var storage = bindings.Bind(database, authority: "test");
        var adjust = storage.PrepareTransition(account, move);
        var read = storage.Query(new QueriesForAccount(account).ById, 2, 4096);
        var foreign = bindings.Bind(database, authority: "other").PrepareTransition(account, move);
        var relocate = storage.PrepareTransition(account, account.Transition<bool>(new("test/relocate"), new("1"),
            t => t.Set(a => a.Tenant, "other").Return(true)));
        var ctx = OperationContext.Create();
        try
        {
            await using (var setup = database.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, units integer, observation_version bigint NOT NULL,
                    PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES('a','scope',5,0),('b','scope',0,0),('a','other',30,0);
                """)) await setup.ExecuteNonQueryAsync();
            await using (var connection = await database.OpenConnectionAsync())
            await using (var tx = await connection.BeginTransactionAsync())
            {
                await using var update = new NpgsqlCommand($"UPDATE {table} SET units=7 WHERE id='a' AND tenant='scope'", connection, tx);
                await update.ExecuteNonQueryAsync();
                Assert.Equal(7, Assert.Single(await read.ReadAsync(tx, "a")).Units);
                Assert.Empty(await read.ReadAsync(tx, "missing"));
                Assert.Equal(5, Assert.Single(await read.ReadAsync("a")).Units);
                await tx.RollbackAsync();
            }
            Assert.Equal(5, Assert.Single(await read.ReadAsync("a")).Units);
            PostgresLocalTransaction? captured = null;
            async Task<bool> Transfer(PostgresLocalTransaction tx, bool abort)
            {
                captured = tx;
                Assert.Null(await adjust.ApplyAsync(tx, ctx, "scope", "missing", new(3), new("missing")));
                var debit = await adjust.ApplyAsync(tx, ctx, "scope", "a", new(-2), new("debit"));
                var credit = await adjust.ApplyAsync(tx, ctx, "scope", "b", new(2), new("credit"));
                Assert.Equal(3, Assert.Single(await read.ReadAsync(tx, "a")).Units);
                Assert.Equal(2, Assert.Single(await read.ReadAsync(tx, "b")).Units);
                Assert.True(debit!.Outcome && credit!.Outcome);
                Assert.False((await adjust.ApplyAsync(tx, ctx, "scope", "a", new(-99), new("rejected")))!.Outcome);
                if (abort) throw new ApplicationException("after both changes");
                return true;
            }
            async Task<string> Rows()
            {
                await using var read = database.CreateCommand($"SELECT string_agg(units::text || '/' || observation_version, ',' ORDER BY tenant,id) FROM {table}");
                return (string)(await read.ExecuteScalarAsync())!;
            }
            await Assert.ThrowsAsync<ApplicationException>(() => storage.InTransactionAsync(tx => Transfer(tx, true)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.InTransactionAsync(tx =>
                relocate.ApplyAsync(tx, ctx, "scope", "a", default, new("relocate"))));
            Assert.Equal("30/0,5/0,0/0", await Rows());
            Assert.True(await storage.InTransactionAsync(tx => Transfer(tx, false)));
            Assert.Equal("30/0,3/1,2/1", await Rows());
            await Assert.ThrowsAsync<InvalidOperationException>(() => adjust.ApplyAsync(captured!, ctx, "scope", "a", new(1), new("late")));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.InTransactionAsync(tx => foreign.ApplyAsync(tx, ctx, "scope", "a", new(1), new("wrong"))));
        }
        finally
        {
            await using var drop = database.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }
}
