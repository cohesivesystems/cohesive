using System.Text.Json.Serialization;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresArrayProjectionTests
{
    sealed record Entry(int Number, string Tenant, [property: JsonPropertyName("id")] string Identifier);
    sealed record Ticket(int Number, Guid Code);

    sealed class Counted
    {
        public static int Calls;
        public string Id { get; init; }
        public Counted(string id)
        {
            Calls++;
            Id = id;
        }
    }

    [Fact]
    public async Task RejectionPreservesTheWholeBufferAndNeverInvokesAConstructorTwice()
    {
        var query = RelationQuery.Expression().Source<Counted>().BuildArrayQuery(new("rows"), new("Rows"));
        var bindings = PostgresPersistenceBindings.Define(new("test"), b =>
            b.ReadTable<Counted>("items", t => t.Identity(r => r.Id)));
        using var db = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=test");
        var artifact = bindings.Prepare(query);
        var runtime = new PostgresNpgsqlRuntimeBinding(artifact.StorageBinding.Database, db, "test");
        var rows = new PostgresQueryRowsReader(artifact, runtime, 3, 1024, (_, _) =>
            ValueTask.FromResult(new PostgresNpgsqlCommandResult([["x"], ["x"], [null]])));
        var reader = new PostgresQueryReader<Unit, Counted[]>(bindings.Bind(runtime), query, rows);
        var strict = reader.RequireCompiledProjection();
        Assert.False(strict.UsesStreamingProjection);
        Assert.Throws<NotSupportedException>(() => strict.PrepareWebJson());
        Counted.Calls = 0;
        var error = await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => strict.ReadAsync());
        Assert.Equal(PostgresProjectionRejection.InvalidRowField, error.Reason);
        await Assert.ThrowsAsync<PostgresProjectionRejectedException>(async () =>
            await strict.ReadOnceAsync(default));
        Assert.Equal(0, Counted.Calls);
        var result = await reader.ReadAsync();
        Assert.Equal(3, Counted.Calls);
        Assert.Equal(["x", "x", null], result.Select(r => r.Id));
        Assert.NotSame(result[0], result[1]);
    }

    [Fact]
    public void ArrayConstructionUsesOnlyAdmittedRowsAndReturnsOwnedValues()
    {
        var query = RelationQuery.Expression().Source<Counted>().BuildArrayQuery(new("rows"), new("Rows"));
        var bindings = PostgresPersistenceBindings.Define(new("test"), b =>
            b.ReadTable<Counted>("items", t => t.Identity(r => r.Id)));
        var projection = Assert.IsType<PostgresArrayProjection<Counted[]>>(
            PostgresArrayProjection<Counted[]>.Prepare(query, bindings.Prepare(query)));

        Counted.Calls = 0;
        Counted[] original;
        using (var page = projection.Begin())
        {
            page.Add(["first"]);
            page.Add(["second"]);
            Assert.True(projection.TryProject(page, default, out original));
            Assert.Equal(2, Counted.Calls);
        }
        using (var page = projection.Begin())
        {
            Assert.True(projection.TryProject(page, default, out var empty));
            Assert.Empty(empty);
            Assert.Equal(2, Counted.Calls);
            page.Add(["replacement"]);
            Assert.True(projection.TryProject(page, default, out var shorter));
            Assert.Equal("replacement", Assert.Single(shorter).Id);
            Assert.Equal(3, Counted.Calls);
        }
        Assert.Equal(["first", "second"], original.Select(item => item.Id));
    }

    [Fact]
    public void ScratchIsExclusiveClearedAndBoundedAndFallbackOwnsItsRows()
    {
        var query = RelationQuery.Expression().Source<Counted>().BuildArrayQuery(new("rows"), new("Rows"));
        var bindings = PostgresPersistenceBindings.Define(new("test"), b =>
            b.ReadTable<Counted>("items", t => t.Identity(r => r.Id)));
        var projection = Assert.IsType<PostgresArrayProjection<Counted[]>>(
            PostgresArrayProjection<Counted[]>.Prepare(query, bindings.Prepare(query)));
        var first = projection.Begin();
        using var overlapping = projection.Begin();
        Assert.NotSame(first, overlapping);
        object?[] source = ["first"];
        first.Add(source);
        source[0] = "second";
        first.Add(source);
        overlapping.Add(["independent"]);
        var snapshot = first.Snapshot();
        var scratch = first[0];
        Array.Fill(first.Modes, PostgresArrayReadMode.Int32);
        Assert.NotSame(first.Modes, overlapping.Modes);
        Array.Fill(first.ScalarBytes, (byte)42);
        Assert.NotSame(first.ScalarBytes, overlapping.ScalarBytes);
        first.Dispose();
        Assert.All(first.ScalarBytes, value => Assert.Equal(0, value));
        Assert.All(first.Modes, mode => Assert.Equal(PostgresArrayReadMode.Unknown, mode));
        Assert.Null(scratch[0].Snapshot());
        using (var next = projection.Begin())
        {
            Assert.Same(first, next);
            Assert.Equal(0, next.Count);
            next.Add(["replacement"]);
            Assert.Same(scratch, next[0]);
            Assert.Throws<OperationCanceledException>(() => projection.TryProject(next, new(true), out _));
        }
        Assert.Null(scratch[0].Snapshot());
        Assert.Equal("first", snapshot.Rows[0][0]);
        Assert.Equal("second", snapshot.Rows[1][0]);
        Assert.Equal("independent", overlapping[0][0].Reference);

        var large = projection.Begin();
        for (var i = 0; i < 2048; i++) large.Add(source);
        Assert.True(projection.TryProject(large, default, out var values));
        large.Dispose();
        Assert.Equal(2048, values.Length);
        Assert.All(values, item => Assert.Equal("second", item.Id));
        using var small = projection.Begin();
        Assert.NotSame(large, small);
    }

    sealed record Numbers(int First, long Second, int Third);

    [Fact]
    public void TypedIntegersAllocateOnlyTheOwnedArrayAndDtosAndPreserveFallbackWidths()
    {
        var query = RelationQuery.Expression().Source<Numbers>().BuildArrayQuery(new("numbers"), new("Numbers"));
        var bindings = PostgresPersistenceBindings.Define(new("test"), b =>
            b.ReadTable<Numbers>("numbers", t => t.Identity(r => r.First)));
        var artifact = bindings.Prepare(query);
        var projection = Assert.IsType<PostgresArrayProjection<Numbers[]>>(
            PostgresArrayProjection<Numbers[]>.Prepare(query, artifact));
        var names = artifact.ResultFields.Select(f => f.Field.Path.Segments[0].Segment!).ToList();
        var first = names.IndexOf(nameof(Numbers.First));
        var second = names.IndexOf(nameof(Numbers.Second));
        var third = names.IndexOf(nameof(Numbers.Third));
        using var page = projection.Begin();
        for (var i = 0; i < 16; i++)
        {
            var row = page.NextRow();
            row[first] = PostgresArrayCell.FromInt32(int.MinValue);
            row[second] = PostgresArrayCell.FromInt64(long.MaxValue);
            row[third] = PostgresArrayCell.FromInt32(i);
        }

        Numbers[] Project() => projection.TryProject(page, default, out var result)
            ? result : throw new InvalidOperationException();
        static Numbers[] Direct()
        {
            var result = new Numbers[16];
            for (var i = 0; i < result.Length; i++) result[i] = new(int.MinValue, long.MaxValue, i);
            return result;
        }
        static long Allocated(Func<Numbers[]> build)
        {
            for (var i = 0; i < 32; i++) GC.KeepAlive(build());
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 64; i++) GC.KeepAlive(build());
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(Direct(), Project());
        Assert.Equal(Allocated(Direct), Allocated(Project));
        page[15][first] = default;
        Assert.False(projection.TryProject(page, default, out _));
        var snapshot = page.Snapshot().Rows;
        Assert.Null(snapshot[15][first]);
        Assert.Equal(int.MinValue, Assert.IsType<int>(snapshot[0][first]));
        Assert.Equal(long.MaxValue, Assert.IsType<long>(snapshot[0][second]));
        Assert.Equal(0, Assert.IsType<int>(snapshot[0][third]));
        page[15][first] = PostgresArrayCell.FromInt64(0);
        Assert.False(projection.TryProject(page, default, out _));
    }

    [Fact]
    public void UnsupportedScalarsKeepCanonicalAssembly()
    {
        var query = RelationQuery.Expression().Source<Ticket>().BuildArrayQuery(new("tickets"), new("Tickets"));
        var bindings = PostgresPersistenceBindings.Define(new("test"), b =>
            b.ReadTable<Ticket>("tickets", t => t.Identity(r => r.Number)));
        using var db = NpgsqlDataSource.Create("Host=localhost;Database=unused;Username=test");
        var reader = bindings.Bind(db, "test").Query(query, 8, 1024);
        Assert.False(reader.HasCompiledProjection);
        Assert.Throws<NotSupportedException>(() => reader.RequireCompiledProjection());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CompiledPagesRespectNamesOrderOwnershipTransactionsAndBudgets()
    {
        var schema = "arrays_" + Guid.NewGuid().ToString("N");
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.entries (number integer PRIMARY KEY, tenant text NOT NULL, id text NOT NULL);
            INSERT INTO {schema}.entries VALUES (2,'local','b'),(3,'local','π'),(1,'local','a');
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var q = RelationQuery.Expression();
            var after = q.Parameter<int>("after");
            var query = q.Source<Entry>().Where(r => r.Number > after.Value)
                .OrderByDescending(r => r.Number).Take(2).BuildArrayQuery(new("entries"), new("Entries"), after);
            var bindings = PostgresPersistenceBindings.Define(new("test"), b =>
                b.ReadTable<Entry>("entries", t => t.Identity(r => r.Number,
                    new(ordering: PostgresRelationQueryOrderingCapability.Exact |
                        PostgresRelationQueryOrderingCapability.StableUnique)), schema));
            var store = bindings.Bind(db, "test");
            var reader = store.Query(query, 2, 21).RequireCompiledProjection();
            Entry[] expected = [new(3, "local", "π"), new(2, "local", "b")];
            var ordinary = reader.ReadAsync(0);
            var first = await ordinary;
            Assert.Equal(expected, first);
            Assert.Same(first[0].Tenant, first[1].Tenant);
            var nextPage = await reader.ReadOnceAsync(0);
            Assert.Equal(expected, nextPage);
            Assert.NotSame(first[0].Tenant, nextPage[0].Tenant);
            Assert.Same(nextPage[0].Tenant, nextPage[1].Tenant);
            Assert.Same(first, await ordinary);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await reader.ReadOnceAsync(0, new(true)));
            var buffered = store.Query(query, 2, long.MaxValue).RequireCompiledProjection();
            Assert.Equal(expected, await buffered.ReadAsync(0));
            first[0] = first[1];
            Assert.Equal(expected, await reader.ReadAsync(0));
            Assert.Empty(await reader.ReadAsync(3));
            Assert.Equal(expected[0], Assert.Single(await reader.ReadAsync(2)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.OpenReadSessionAsync(new(true)));
            using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
                await Assert.ThrowsAsync<InvalidOperationException>(() => reader.OpenReadSessionAsync());

            // Ordinary reads release the sole pool slot even after a failed decode.
            var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
            {
                MaxPoolSize = 1, MaxAutoPrepare = 8, AutoPrepareMinUsages = 2, Timeout = 3
            };
            await using (var pool = NpgsqlDataSource.Create(options.ConnectionString))
            {
                var pooled = bindings.Bind(pool, "test").Query(query, 2, 20).RequireCompiledProjection();
                Assert.Empty(await pooled.ReadAsync(3));
                Assert.Equal(expected[0], Assert.Single(await pooled.ReadAsync(2)));
                await using (var connection = await pool.OpenConnectionAsync())
                {
                    // Invalidate plans and queue multiple callers behind a different borrower.
                    connection.UnprepareAll();
                    var one = pooled.ReadAsync(2);
                    var empty = pooled.ReadAsync(3);
                    var single = pooled.ReadOnceAsync(2);
                    Assert.False(single.IsCompleted);
                    await connection.CloseAsync();
                    Assert.Equal(expected[0], Assert.Single(await one));
                    Assert.Empty(await empty);
                    Assert.Equal(expected[0], Assert.Single(await single));
                }
                await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => pooled.ReadAsync(0));
                Assert.Equal(expected[0], Assert.Single(await pooled.ReadAsync(2)));
                await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
                    await pooled.ReadOnceAsync(0));
                Assert.Equal(expected[0], Assert.Single(await pooled.ReadOnceAsync(2)));
                pool.Clear();
                Assert.Empty(await pooled.ReadAsync(3));
            }

            var session = await reader.OpenReadSessionAsync();
            await using (session)
            {
                await using (var other = await reader.OpenReadSessionAsync())
                {
                    var pages = await Task.WhenAll(session.ReadAsync(0), other.ReadAsync(3));
                    Assert.Equal(expected, pages[0]);
                    Assert.Empty(pages[1]);
                    pages = await Task.WhenAll(session.ReadAsync(3), other.ReadAsync(2));
                    Assert.Empty(pages[0]);
                    Assert.Equal(expected[0], Assert.Single(pages[1]));
                }
                var retained = session.ReadAsync(0);
                var page = await retained;
                Assert.Equal(expected, page);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ReadAsync(2, new(true)));
                using (var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
                    await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadAsync(2));
                Assert.Empty(await session.ReadAsync(3));
                Assert.Equal(expected[0], Assert.Single(await session.ReadAsync(2)));
                // Reusing internal async state must not invalidate an earlier public task or page.
                Assert.Same(first, await ordinary);
                Assert.Same(page, await retained);
                Assert.Equal(expected, page);
                // Independent statements see a commit made outside the lease.
                await using var change = db.CreateCommand($"UPDATE {schema}.entries SET id='x' WHERE number=3");
                await change.ExecuteNonQueryAsync();
                Assert.Equal("x", Assert.Single(await session.ReadAsync(2)).Identifier);
                change.CommandText = $"UPDATE {schema}.entries SET id='π' WHERE number=3";
                await change.ExecuteNonQueryAsync();
            }
            await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadAsync(0));
            await using (var limited = await store.Query(query, 2, 20).RequireCompiledProjection().OpenReadSessionAsync())
            {
                await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => limited.ReadAsync(0));
                Assert.Equal(expected[0], Assert.Single(await limited.ReadAsync(2)));
            }
            await using (var limited = await store.Query(query, 1, 21).OpenReadSessionAsync())
            {
                await Assert.ThrowsAsync<PostgresNpgsqlResultRowLimitExceededException>(() => limited.ReadAsync(0));
                Assert.Empty(await limited.ReadAsync(3));
            }

            await store.InTransactionAsync(System.Data.IsolationLevel.RepeatableRead, async tx =>
            {
                Assert.Equal(expected, await reader.ReadAsync(tx, 0));
                return true;
            });
            await Assert.ThrowsAsync<PostgresNpgsqlResultRowLimitExceededException>(() =>
                store.Query(query, 1, 21).RequireCompiledProjection().ReadAsync(0));
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() =>
                store.Query(query, 2, 20).RequireCompiledProjection().ReadAsync(0));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(0, new(true)));

            // A single-byte wire encoding must still charge two UTF-8 bytes for é.
            await using var rewrite = db.CreateCommand($"UPDATE {schema}.entries SET id=chr(233) WHERE number=3");
            await rewrite.ExecuteNonQueryAsync();
            var latinOptions = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
            {
                ClientEncoding = "LATIN1",
                Encoding = "iso-8859-1"
            };
            await using var latin = NpgsqlDataSource.Create(latinOptions.ConnectionString);
            var latinStore = bindings.Bind(latin, "test");
            Assert.Equal("é", Assert.Single(await latinStore.Query(query, 2, 11).RequireCompiledProjection().ReadAsync(2)).Identifier);
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() =>
                latinStore.Query(query, 2, 10).RequireCompiledProjection().ReadAsync(2));

            // Force multiple receives in the first row. Later fields and the next row
            // must still be decoded once and charged to the same page budget.
            await using var expand = db.CreateCommand($"UPDATE {schema}.entries SET id=repeat('π', 65536) WHERE number=3");
            await expand.ExecuteNonQueryAsync();
            const int bytes = 2 * 65536 + 1 + 2 * (sizeof(int) + 5);
            var wide = new Entry(3, "local", new string('π', 65536));
            var exact = store.Query(query, 2, bytes).RequireCompiledProjection();
            Assert.Equal(new[] { wide, expected[1] }, await exact.ReadAsync(0));
            var shortPage = store.Query(query, 2, bytes - 1).RequireCompiledProjection();
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => shortPage.ReadAsync(0));
            Assert.Equal(wide, Assert.Single(await shortPage.ReadAsync(2)));
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
