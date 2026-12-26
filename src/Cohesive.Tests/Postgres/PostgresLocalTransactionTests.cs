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

    [Fact]
    public void PostgresRowAddressChecksBothComponentsAtConstruction()
    {
        var id = new EntityId("account");
        Assert.Throws<ArgumentNullException>(() => new PostgresRowAddress(null!, id));
        Assert.Throws<ArgumentException>(() => new PostgresRowAddress("  ", id));
        Assert.Throws<ArgumentException>(() => new PostgresRowAddress("tenant", default));
        var address = new PostgresRowAddress(Partition: "north", Id: id);
        Assert.Throws<ArgumentException>(() => address with { Partition = " " });
        Assert.Throws<ArgumentException>(() => address with { Id = default });
        var (partition, entity) = address;
        Assert.Equal("north", partition);
        Assert.Equal(id, entity);
    }

    sealed class QueriesForAccount : QueryModel
    {
        public QueriesForAccount(DomainEntity<Account> account, string parameter = "id")
        {
            ById = Queries.WithInput<string>(parameter).Array("test/by-id", (q, id) =>
                q.Source(account).Where(a => a.Id == id.Value && a.Tenant == "scope")
                    .Select(a => new Account(a.Id, a.Tenant, a.Units)));
        }
        public RelationQuery<string, Account[]> ById { get; }
    }

    [Fact]
    public async Task Typed_binding_preserves_compiled_slots_and_validates_before_execution()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=tests");
        var account = new DomainModelBuilder().Entity<Account>("test/account");
        var query = new QueriesForAccount(account).ById;
        var mapping = PostgresEntityRepositoryMapping.For(account).Table("public", "accounts")
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "units").Build();
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(account, mapping));
        var artifact = bindings.Prepare(query.CompilationRequest);
        var runtime = new PostgresNpgsqlRuntimeBinding(new("local"), source, "test");
        var captured = new System.Collections.Concurrent.ConcurrentBag<PostgresNpgsqlCommand>();
        var rows = new PostgresQueryRowsReader(artifact, runtime, 2, 4096, async (command, _) =>
        {
            await Task.Yield();
            captured.Add(command);
            return new([]);
        });
        var reader = new PostgresQueryReader<string, Account[]>(bindings.Bind(source, "test"), query, rows);
        var ids = Enumerable.Range(0, 24).Select(i => $"π-'$1-{i}").ToArray();
        await Task.WhenAll(ids.Select(id => reader.ReadAsync(id)));
        var slot = Assert.Single(artifact.Parameters).Position - 1;
        var commands = captured.ToDictionary(command => (string)command.Parameters[slot].Value);
        foreach (var id in ids)
        {
            var expected = artifact.Bind(query.BindParameters(id));
            var actual = commands[id];
            Assert.DoesNotContain(id, actual.Text);
            Assert.Equal(expected.Parameters.Select(p => p.Value ?? DBNull.Value), actual.Parameters.Select(p => p.Value));
        }

        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync("bad\0key"));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.ReadAsync("\uD800"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync("cancelled", new(true)));
        // An unrelated parameter with the same CLR type must still be rejected.
        var other = new QueriesForAccount(account, "other").ById;
        var mismatched = new PostgresQueryReader<string, Account[]>(bindings.Bind(source, "test"), other, rows);
        await Assert.ThrowsAsync<ArgumentException>(() => mismatched.ReadAsync("wrong-key"));
        Assert.Equal(ids.Length, captured.Count);
    }

    [Fact]
    public void ReceiptOptInDoesNotAdmitOutboxWrites()
    {
        using var source = NpgsqlDataSource.Create("Host=localhost;Database=tests");
        var account = new DomainModelBuilder().Entity<Account>("test/account");
        var move = account.Transition<Delta, bool>(new("test/adjust"), new("1"), t => t
            .Set(s => s.Units, (s, d) => s.Units + d.Units).Return(true));
        var registration = PostgresPersistenceBindings.Define(new("local"), b => b
            .Entity(account, PostgresEntityRepositoryMapping.For(account).Table("public", "accounts")
                .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "units").Build())
            .Outbox(new("public", "events"))).Bind(source, "test");
        Assert.Contains("outbox", Assert.Throws<NotSupportedException>(() =>
            registration.PrepareStateOnlyTransition(account, move)).Message);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task StateOnlyTransferReusesReceiptRegistrationAndRollsBackRejectedCredit()
    {
        await using var database = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "transfer_" + Guid.NewGuid().ToString("N");
        var receipts = table + "_receipts";
        var account = new DomainModelBuilder().Entity<Account>("test/account");
        var move = account.Transition<Delta, bool>(new("test/adjust"), new("1"), t => t
            .Requires((s, d) => s.Units + d.Units >= 0, (_, _) => false)
            .Set(s => s.Units, (s, d) => s.Units + d.Units).Return(true));
        var bindings = PostgresPersistenceBindings.Define(new("local"), b => b
            .Entity(account, PostgresEntityRepositoryMapping.For(account).Table("public", table)
                .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "units").Build())
            .TransitionReceipts(new("public", receipts, "scope"), PostgresSchemaInitialization.CreateIfMissing));
        var storage = bindings.Bind(database, "test");
        Assert.Contains("PrepareStateOnlyTransition", Assert.Throws<NotSupportedException>(() =>
            storage.PrepareTransition(account, move)).Message);
        var adjust = storage.PrepareStateOnlyTransition(account, move);
        var read = storage.Query(new QueriesForAccount(account).ById, 2, 4096);
        var context = OperationContext.Create();
        Task<bool> Transfer(int credit) => storage.InTransactionAsync(async tx =>
        {
            var first = await adjust.ApplyAsync(tx, context, partition: "scope", id: "a",
                input: new(-2), invocation: new("debit"));
            if (first is not { Outcome: true }) return false;
            var second = await adjust.ApplyAsync(tx, context, partition: "scope", id: "b",
                input: new(credit), invocation: new("credit"));
            if (second is not { Outcome: true }) throw new ApplicationException("Credit rejected");
            return true;
        });
        try
        {
            await using (var setup = database.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, units integer, observation_version bigint NOT NULL,
                    PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES('a','scope',2,0),('b','scope',0,0);
                """)) await setup.ExecuteNonQueryAsync();
            var store = await bindings.PrepareReceiptsAsync(database);
            Assert.NotNull(store);
            Assert.NotNull(storage.Repository(account, transitionReceipts: store));
            await Assert.ThrowsAsync<ApplicationException>(() => Transfer(-1));
            Assert.Equal(2, Assert.Single(await read.ReadAsync("a")).Units);
            var attempts = await Task.WhenAll(Transfer(2), Transfer(2));
            Assert.Single(attempts, ok => ok);
            Assert.False(await Transfer(2));
            Assert.Equal(0, Assert.Single(await read.ReadAsync("a")).Units);
            Assert.Equal(2, Assert.Single(await read.ReadAsync("b")).Units);
            await using var count = database.CreateCommand($"SELECT count(*) FROM {receipts}");
            Assert.Equal(0L, await count.ExecuteScalarAsync());
            Assert.Contains("receipts", Assert.Throws<NotSupportedException>(() =>
                storage.PrepareTransition(account, move)).Message);
        }
        finally
        {
            await using var drop = database.CreateCommand($"DROP TABLE IF EXISTS {table}, {receipts}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ReusedPointReadsIsolateConcurrentPartitionsAndRecoverFromAmbiguity()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"))
            { MaxAutoPrepare = 8, AutoPrepareMinUsages = 2, MinPoolSize = 0, MaxPoolSize = 4 };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        var table = "reuse_" + Guid.NewGuid().ToString("N");
        var account = new DomainModelBuilder().Entity<Account>("test/reuse");
        var mapping = PostgresEntityRepositoryMapping.For(account).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "units").Build();
        var repository = PostgresPersistenceBindings.Define(new("local"), b => b.Entity(account, mapping))
            .Bind(db, "test").Repository(account);
        try
        {
            await using (var setup = db.CreateCommand($"""
                CREATE TABLE {table}(id text, tenant text, units integer, observation_version bigint NOT NULL,
                    PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES('a','one',1,0),('a','two',2,0),('b','two',3,0);
                """)) await setup.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => repository.TryGetEntity(OperationContext.Create(), "a"));
            Assert.Equal(new Account("b", "two", 3), await repository.TryGetEntity(OperationContext.Create(), "b"));
            await Task.WhenAll(Enumerable.Range(0, 48).Select(async i =>
            {
                var tenant = i % 2 == 0 ? "one" : "two";
                var id = i % 3 == 0 ? "b" : "a";
                var expected = id == "a" ? new Account(id, tenant, 1 + i % 2)
                    : tenant == "two" ? new Account(id, tenant, 3) : null;
                var read = repository.TryGetEntity(OperationContext.Create(), id, new(partitionKey: tenant));
                Assert.Equal(expected, await read);
                Assert.Equal(expected, await read);
            }));
        }
        finally
        {
            await using var drop = db.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await drop.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task LocalTransitionAddressesExactlyOnePartitionAndId()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var table = "address_" + Guid.NewGuid().ToString("N");
        var storage = PostgresPersistenceBindings.Define(new("shop"), b =>
            b.Entity(AtomicOrder.Stocks, PostgresEntityRepositoryMapping.For(AtomicOrder.Stocks).Table("public", table)
                .Identity(s => s.Id, "id").Partition(s => s.Tenant, "tenant").Column(s => s.Units, "units").Build()))
            .Bind(db, authority: "shop");
        var reserve = storage.PrepareTransition(AtomicOrder.Stocks, AtomicOrder.Reserve);
        var context = OperationContext.Create();
        const string partition = "north";
        const string id = "sku";
        try
        {
            await using var setup = db.CreateCommand($"""
                CREATE TABLE {table}(tenant text, id text, units integer, observation_version bigint NOT NULL, PRIMARY KEY(tenant,id));
                INSERT INTO {table} VALUES ('north','sku',5,0),('south','sku',8,0);
                """);
            await setup.ExecuteNonQueryAsync();
            await using var rows = db.CreateCommand(
                $"SELECT string_agg(tenant || '/' || id || '=' || units || '/' || observation_version, ',' ORDER BY tenant) FROM {table}");

            // Legacy positional callers supply partition first. Both strings are valid in either position.
            var hit = await storage.InTransactionAsync(tx =>
                reserve.ApplyAsync(tx, context, partition, id, default, new("positional")));
            Assert.True(hit!.Outcome);
            Assert.Null(await storage.InTransactionAsync(tx =>
                reserve.ApplyAsync(tx, context, id, partition, default, new("swapped-missing"))));
            Assert.Equal("north/sku=4/1,south/sku=8/0", await rows.ExecuteScalarAsync());

            // If the reversed pair exists, guessing the intended address would silently change a different caller's target.
            await using var insert = db.CreateCommand($"INSERT INTO {table} VALUES ('sku','north',7,0)");
            await insert.ExecuteNonQueryAsync();
            var reversed = await storage.InTransactionAsync(tx =>
                reserve.ApplyAsync(tx, context, id, partition, default, new("swapped-present")));
            Assert.Equal(new AtomicOrder.Stock("north", "sku", 6), reversed!.State);
            Assert.Equal("north/sku=4/1,sku/north=6/1,south/sku=8/0", await rows.ExecuteScalarAsync());

            var address = new PostgresRowAddress(partition, new EntityId(id));
            await Assert.ThrowsAsync<ArgumentNullException>(() => storage.InTransactionAsync(tx =>
                reserve.ApplyAsync(tx, context, default(PostgresRowAddress), default, new("uninitialized"))));
            var typed = await storage.InTransactionAsync(tx =>
                reserve.ApplyAsync(tx, context, address, default, new("typed")));
            Assert.Equal(new AtomicOrder.Stock("sku", "north", 3), typed!.State);
            var missing = new PostgresRowAddress("absent", address.Id);
            Assert.Null(await storage.InTransactionAsync(tx =>
                reserve.ApplyAsync(tx, context, missing, default, new("typed-missing"))));
            Assert.Equal("north/sku=3/2,sku/north=6/1,south/sku=8/0", await rows.ExecuteScalarAsync());
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS {table}");
            await cleanup.ExecuteNonQueryAsync();
        }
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
                var debitTask = adjust.ApplyAsync(tx, ctx, "scope", "a", new(-2), new("debit"));
                var debit = await debitTask;
                var credit = await adjust.ApplyAsync(tx, ctx, "scope", "b", new(2), new("credit"));
                Assert.Equal(3, Assert.Single(await read.ReadAsync(tx, "a")).Units);
                Assert.Equal(2, Assert.Single(await read.ReadAsync(tx, "b")).Units);
                Assert.True(debit!.Outcome && credit!.Outcome);
                Assert.Same(debit, await debitTask);
                Assert.Equal(new Account("a", "scope", 3), debit.State);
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
