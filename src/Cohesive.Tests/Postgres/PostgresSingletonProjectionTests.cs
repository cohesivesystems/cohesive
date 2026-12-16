using Cohesive.Adapters.Postgres;
using Npgsql;
using System.Diagnostics.Tracing;
using System.Text.Json;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresSingletonProjectionTests
{
    public sealed record Parent(string Id, string Partition, string Note);
    public sealed record Child(string Id, string Partition, string ParentId, int Quantity);
    public sealed record Line(string Id, int Quantity);
    public sealed record Detail(string Id, string? Note, IReadOnlyList<Line> Lines);
    public sealed record SourceRow(string Id, string? Tenant, string ParentId, int Quantity);

    sealed class Decisions : EventListener
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Reasons = new();

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Cohesive-Postgres-Projection")
                EnableEvents(source, EventLevel.Informational);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.EventName == "Declined") Reasons.Enqueue((string)e.Payload![0]!);
        }
    }

    static NpgsqlCommand TestCommand() => new("SELECT 1", new NpgsqlConnection());

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Leased_command_rebinds_each_input_and_drops_values_before_handoff()
    {
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"))
            { MaxAutoPrepare = 4, AutoPrepareMinUsages = 2 };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        const string sql = "SELECT $1::text, 12 / $2::integer";
        var command = new NpgsqlCommand(sql, await db.OpenConnectionAsync());
        var rows = new List<(string?, int)>();
        using var stop = new CancellationTokenSource();
        await using var session = new PostgresWebJsonSession<string?>(new([command]), async (slot, input, token) =>
        {
            Assert.Same(command, slot);
            var source = new PostgresNpgsqlCommand(sql, [
                new((object?)input ?? DBNull.Value, PostgresRelationQueryScalarType.Text, false),
                new(input?.Length ?? 1, PostgresRelationQueryScalarType.Int32, false)],
                [PostgresRelationQueryScalarType.Text, PostgresRelationQueryScalarType.Int32], long.MaxValue, 1);
            await PostgresNpgsqlExecution.ProjectAsync(db, null, source, row =>
            {
                if (input == "cancel")
                {
                    stop.Cancel();
                    token.ThrowIfCancellationRequested();
                }
                rows.Add(((string?)row[0], (int)row[1]!));
            }, token, session: slot);
            return null;
        });

        await session.ReadAsync("ab");
        var key = command.Parameters[0];
        var divisor = command.Parameters[1];
        Assert.Null(key.Value);
        Assert.Null(divisor.Value);
        // Qualify recovery on an already prepared statement. A failure on
        // the auto-prepare boundary itself is a provider limitation (README).
        await session.ReadAsync(null);
        Assert.True(command.IsPrepared);
        var error = await Assert.ThrowsAsync<PostgresException>(() => session.ReadAsync(""));
        Assert.Equal(PostgresErrorCodes.DivisionByZero, error.SqlState);
        Assert.Null(key.Value);
        Assert.Null(divisor.Value);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ReadAsync("cancel", stop.Token));
        Assert.Null(key.Value);
        Assert.Null(divisor.Value);
        await session.ReadAsync("last");
        Assert.Equal([("ab", 6), (null, 12), ("last", 3)], rows);
        Assert.Equal(2, command.Parameters.Count);
        Assert.Same(key, command.Parameters[0]);
        Assert.Same(divisor, command.Parameters[1]);
        Assert.Null(key.Value);
        Assert.Null(divisor.Value);
    }

    [Fact]
    public async Task Read_session_rejects_overlap_and_returns_ownership_after_a_read()
    {
        var gate = new TaskCompletionSource<PostgresWebJson?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new PostgresWebJsonSession<string>(new([TestCommand()]), (_, _, _) => gate.Task);
        var pending = session.ReadAsync("first");
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadAsync("second"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        gate.SetResult(null);
        Assert.Null(await pending);
        Assert.Null(await session.ReadAsync("third"));
        await session.DisposeAsync();
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadAsync("closed"));
    }

    [Fact]
    public async Task Parallel_session_owns_each_slot_until_its_caller_finishes()
    {
        var entered = new List<NpgsqlCommand>();
        var gate = new TaskCompletionSource<PostgresWebJson?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new PostgresWebJsonSession<string>(new([TestCommand(), TestCommand()]),
            (command, _, token) =>
            {
                entered.Add(command);
                return gate.Task.WaitAsync(token);
            });
        using var stop = new CancellationTokenSource();
        var first = session.ReadAsync("first", stop.Token);
        var other = session.ReadAsync("other");
        Assert.NotSame(entered[0], entered[1]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadAsync("excess"));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var next = session.ReadAsync("next");
        Assert.Same(entered[0], entered[2]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        gate.SetResult(null);
        await Task.WhenAll(other, next);
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadAsync("closed"));
    }

    [Fact]
    public async Task Queued_reads_bound_admission_and_recover_after_cancellation_and_failure()
    {
        var release = new TaskCompletionSource<PostgresWebJson?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new List<string>();
        var session = new PostgresWebJsonSession<string>(new([TestCommand()]), (_, input, _) =>
        {
            entered.Add(input);
            return input == "first" ? release.Task : Task.FromResult<PostgresWebJson?>(null);
        }, maxQueuedReads: 1);
        var first = session.ReadAsync("first");
        using var stop = new CancellationTokenSource();
        var waiting = session.ReadAsync("cancelled", stop.Token);
        Assert.False(waiting.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ReadAsync("excess"));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var successor = session.ReadAsync("next");
        Assert.False(successor.IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.DisposeAsync().AsTask());
        release.SetException(new InvalidDataException());
        await Assert.ThrowsAsync<InvalidDataException>(() => first);
        Assert.Null(await successor.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["first", "next"], entered);
        await session.DisposeAsync();
        await session.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ReadAsync("closed"));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Suspended_projection_reads_isolate_callers_after_failure_and_cancellation()
    {
        var settings = new NpgsqlConnectionStringBuilder(
            Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")) { MaxPoolSize = 4 };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        var caller = new AsyncLocal<int>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var command = new PostgresNpgsqlCommand("SELECT i FROM generate_series(1, 2) AS i", [],
            [PostgresRelationQueryScalarType.Int32], long.MaxValue, 2);

        // More independent operations than connections force suspension on a
        // shared pool. Each loop exercises reuse after a partially read result.
        await Task.WhenAll(Enumerable.Range(1, 32).Select(async id =>
        {
            caller.Value = id;
            using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await PostgresNpgsqlExecution.ProjectAsync(db, null, command, _ => cancelled.Cancel(), cancelled.Token));
            await Assert.ThrowsAsync<PostgresNpgsqlResultRowLimitExceededException>(async () =>
                await PostgresNpgsqlExecution.ProjectAsync(db, null, command with { MaximumRows = 1 }, _ => { }, deadline.Token));

            var values = new List<int>();
            await PostgresNpgsqlExecution.ProjectAsync(db, null, command, row =>
            {
                Assert.Equal(id, caller.Value);
                values.Add((int)row[0]!);
            }, deadline.Token);
            Assert.Equal([1, 2], values);
        }));
        Assert.Equal(0, caller.Value);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Buffered_nested_reads_rebind_after_overlap_cancellation_and_budget_failures()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"))
            { MaxPoolSize = 1, MaxAutoPrepare = 4, AutoPrepareMinUsages = 2, Timeout = 5 };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        var schema = "buffered_" + Guid.NewGuid().ToString("N");
        var child = new DomainModelBuilder().Entity<Child>("buffered/child");
        var storage = PostgresPersistenceBindings.Define(new("db"), b =>
            b.Entity(child, PostgresEntityRepositoryMapping.For(child).Table(schema, "children")
                .Identity(c => c.Id, "id").Partition(c => c.Partition, "tenant")
                .Column(c => c.ParentId, "parent_id").Column(c => c.Quantity, "quantity").Build()));
        var query = new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<Detail>("buffered", (q, id, output) =>
        {
            var rows = q.Source(child).Where(c => c.ParentId == id.Value && c.Partition == "local");
            return output.From(rows).Key(rows, c => c.ParentId, d => d.Id)
                .Field(d => d.Note, rows, c => c.Partition)
                .Collection(d => d.Lines, rows, c => c.Id, line => line.Id,
                    fields => fields.Field(line => line.Quantity, rows, c => c.Quantity));
        });
        var reader = storage.Bind(db, "test").Query(query, 1, 32).RequireCompiledProjection();
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.children (id text, tenant text, parent_id text, quantity integer);
            INSERT INTO {schema}.children VALUES ('a','local','one',1), ('b','local','two',2),
                ('c','other','one',3), ('d','local','many',4), ('e','local','many',5),
                (repeat('x', 50),'local','large',6);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            var first = await reader.ReadAsync("one");
            Assert.Null(await reader.ReadAsync("missing"));
            Assert.Equal("two", (await reader.ReadOnceAsync("two"))!.Id);
            await using (var blocked = await db.OpenConnectionAsync())
            {
                blocked.UnprepareAll();
                using var stop = new CancellationTokenSource();
                var cancelled = reader.ReadAsync("missing", stop.Token);
                var one = reader.ReadAsync("one");
                var two = reader.ReadAsync("two");
                Assert.False(two.IsCompleted);
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
                await blocked.CloseAsync();
                Assert.Equal(1, Assert.Single((await one)!.Lines).Quantity);
                Assert.Equal(2, Assert.Single((await two)!.Lines).Quantity);
            }
            await Assert.ThrowsAsync<PostgresNpgsqlResultRowLimitExceededException>(() => reader.ReadAsync("many"));
            Assert.Null(await reader.ReadAsync("missing"));
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => reader.ReadAsync("large"));
            db.Clear();
            Assert.Equal("two", (await reader.ReadAsync("two"))!.Id);
            Assert.Equal("a", Assert.Single(first!.Lines).Id);
        }
        finally
        {
            setup.CommandText = $"DROP SCHEMA {schema} CASCADE";
            await setup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Strict_readers_reject_canonical_fallback_without_changing_the_original_reader()
    {
        await using var source = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "strict_" + Guid.NewGuid().ToString("N");
        // SQL NULL encodes an explicit null. Every source column is present.
        var definition = ObjectEntityDefinition.For<SourceRow>(new("strict/row"));
        var child = new DomainEntity<SourceRow>(new EntityDefinition(definition.Name,
            [.. definition.Fields.Select(field => new FieldDefinition(field.Name, field.Type,
                presence: FieldPresence.Required, nullability: field.Nullability))]));
        var bindings = PostgresPersistenceBindings.Define(new("strict"), b =>
            b.Entity(child, PostgresEntityRepositoryMapping.For(child).Table(schema, "children")
                .Identity(c => c.Id, "id").Partition(c => c.ParentId, "parent_id")
                .Column(c => c.Tenant, "tenant").Column(c => c.Quantity, "quantity").Build()));
        var query = new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<Detail>("details", (q, id, output) =>
        {
            var rows = q.Source(child).Where(c => c.ParentId == id.Value);
            return output.From(rows).Key(rows, c => c.ParentId, d => d.Id)
                .Field(d => d.Note, rows, c => c.Tenant)
                .Collection(d => d.Lines, rows, c => c.Id, line => line.Id,
                    fields => fields.Field(line => line.Quantity, rows, c => c.Quantity));
        });
        var store = bindings.Bind(source, "test");
        var descriptions = new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<EnrichedDetail>("notes", (q, id, output) =>
        {
            var rows = q.Source(child).Where(c => c.ParentId == id.Value);
            return output.From(rows).Key(rows, c => c.ParentId, d => d.Id)
                .Collection(d => d.Lines, rows, c => c.Id, line => line.Id,
                    fields => fields.Field(line => line.Description, rows, c => c.Tenant));
        });
        var ordinary = store.QueryWithStreamingProjection(query, 10, long.MaxValue);
        var strict = ordinary.RequireCompiledProjection();
        var buffered = store.Query(query, 10, 256).RequireCompiledProjection();
        var json = strict.PrepareWebJson();
        await using var setup = source.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.children (id text, tenant text, parent_id text COLLATE "C", quantity integer NOT NULL, PRIMARY KEY (parent_id, id));
            INSERT INTO {schema}.children VALUES ('item', 'local', 'ok', 3), (' ', 'local', 'blank', 4), ('valid', NULL, 'nullable', 5),
                ('first', 'text', 'mixed', 6), ('second', NULL, 'mixed', 7);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            Assert.Same(strict, strict.RequireCompiledProjection());
            Assert.Null(await strict.ReadAsync("missing"));
            Assert.Equal(3, Assert.Single((await buffered.ReadAsync("ok"))!.Lines).Quantity);
            Assert.Equal(1, (await json("ok", default))!.Value.ChildCount);
            // A sole connector must remain leased until disposal. Test cancellation
            // and strict rejection without poisoning the next independent statement.
            var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
                { MaxPoolSize = 1 };
            await using var pool = NpgsqlDataSource.Create(options.ConnectionString);
            var isolated = bindings.Bind(pool, "session").QueryWithStreamingProjection(query, 10, long.MaxValue).RequireCompiledProjection();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                isolated.OpenKeyedWebJsonSessionAsync(cancellationToken: new(true)));
            await using (var typed = await isolated.OpenReadSessionAsync())
            {
                Assert.Null(await typed.ReadAsync("missing"));
                await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => typed.ReadAsync("blank"));
                Assert.Equal(3, Assert.Single((await typed.ReadAsync("ok"))!.Lines).Quantity);
            }
            await using (var session = await isolated.OpenKeyedWebJsonSessionAsync(false, true))
            {
                Assert.Null(await session.ReadAsync("missing"));
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ReadAsync("ok", new(true)));
                await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => session.ReadAsync("blank"));
                var first = (await session.ReadAsync("ok"))!.Value;
                await using var change = source.CreateCommand($"UPDATE {schema}.children SET quantity=7 WHERE parent_id='ok'");
                await change.ExecuteNonQueryAsync();
                var second = (await session.ReadAsync("ok"))!.Value;
                Assert.Contains("\"quantity\":3", System.Text.Encoding.UTF8.GetString(first.Bytes.Span));
                Assert.Contains("\"quantity\":7", System.Text.Encoding.UTF8.GetString(second.Bytes.Span));
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using (var released = await pool.OpenConnectionAsync(timeout.Token))
                Assert.Equal(System.Data.ConnectionState.Open, released.State);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => isolated.OpenParallelKeyedWebJsonSessionAsync(0));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => isolated.OpenParallelKeyedWebJsonSessionAsync(2));
            await using (var recovered = await pool.OpenConnectionAsync(timeout.Token))
                Assert.Equal(System.Data.ConnectionState.Open, recovered.State);
            await using (var parallel = await strict.OpenParallelKeyedWebJsonSessionAsync(2, false, true, timeout.Token))
            {
                var pair = await Task.WhenAll(parallel.ReadAsync("missing"), parallel.ReadAsync("ok"));
                Assert.Null(pair[0]);
                Assert.Contains("\"quantity\":7", System.Text.Encoding.UTF8.GetString(pair[1]!.Value.Bytes.Span));
                await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => parallel.ReadAsync("blank"));
                Assert.NotNull(await parallel.ReadAsync("ok"));
            }
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => isolated.OpenQueuedKeyedWebJsonSessionAsync(1, -1));
            await using (var queued = await isolated.OpenQueuedKeyedWebJsonSessionAsync(1, 31, false, true, timeout.Token))
            {
                var reads = Enumerable.Range(0, 32).Select(i => queued.ReadAsync(i % 2 == 0 ? "ok" : "missing", timeout.Token));
                var values = await Task.WhenAll(reads);
                for (var i = 0; i < values.Length; i++)
                    Assert.Equal(i % 2 == 0, values[i].HasValue);
            }
            var expected = new Detail("nullable", null, [new Line("valid", 5)]);
            foreach (var reader in new[] { ordinary, buffered, strict })
            {
                var accepted = await reader.ReadAsync("nullable");
                Assert.Null(accepted!.Note);
                Assert.Equal(expected.Lines, accepted.Lines);
            }
            Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(expected, JsonSerializerOptions.Web),
                (await json("nullable", default))!.Value.Bytes.ToArray());
            var mixed = store.QueryWithStreamingProjection(descriptions, 10, long.MaxValue).RequireCompiledProjection();
            var lines = new EnrichedDetail("mixed", [new EnrichedLine("first", "text"), new EnrichedLine("second", null)]);
            Assert.Equal(lines.Lines, (await mixed.ReadAsync("mixed"))!.Lines);
            Assert.Equal(lines.Lines, (await store.Query(descriptions, 10, 256).RequireCompiledProjection().ReadAsync("mixed"))!.Lines);
            foreach (var read in new[] { mixed.PrepareWebJson(), mixed.PrepareWebJson(factorParent: true) })
                Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(lines, JsonSerializerOptions.Web),
                    (await read("mixed", default))!.Value.Bytes.ToArray());

            var invalid = await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => buffered.ReadAsync("blank"));
            Assert.Equal(PostgresProjectionRejection.InvalidChildIdentity, invalid.Reason);
            await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => strict.ReadAsync("blank"));
            await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => json("blank", default));
            await using var connection = await source.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            Assert.Null((await strict.ReadAsync(transaction, "nullable"))!.Note);
            await Assert.ThrowsAsync<PostgresProjectionRejectedException>(() => strict.ReadAsync(transaction, "blank"));
            await transaction.RollbackAsync();
            // A whitespace identity is outside compiled admission. Canonical assembly owns its semantics.
            var canonical = await Assert.ThrowsAsync<InvalidOperationException>(() => ordinary.ReadAsync("blank"));
            Assert.Contains("nonempty ordinal strings", canonical.Message);
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Transaction_uses_singleton_sql_and_rejects_misplaced_headers()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        bool[] mask = [true, false];
        const string rows = "VALUES ('parent'::text, 2), ('parent'::text, 1)";
        var command = new PostgresNpgsqlCommand(rows, [],
            [PostgresRelationQueryScalarType.Text, PostgresRelationQueryScalarType.Int32], long.MaxValue, 2);
        var plan = new PostgresSingletonProjection(PostgresSingletonProjection.HeaderSql(rows, mask, 2), mask, 0, true, []);
        var decoded = new List<(string, int)>();
        await PostgresNpgsqlExecution.ProjectAsync(db, transaction, command,
            row => decoded.Add(((string)row[0]!, (int)row[1]!)), default, singleton: plan);
        Assert.Equal([("parent", 1), ("parent", 2)], decoded.OrderBy(row => row.Item2));
        foreach (var invalid in new[] { "SELECT NULL::text, 1", rows })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PostgresNpgsqlExecution.ProjectAsync(db, transaction, command, _ => { }, default,
                    singleton: plan with { Sql = invalid }).AsTask());
            Assert.Contains("singleton parent header", error.Message);
        }
        await transaction.RollbackAsync();
    }

    public sealed record Basket(string Id, IReadOnlyList<Line> Lines);

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Direct_lookup_charges_repeated_keys_and_markers_and_keeps_the_overflow_row()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"))
            { MaxPoolSize = 1, MaxAutoPrepare = 8, AutoPrepareMinUsages = 2 };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        var schema = "bounded_" + Guid.NewGuid().ToString("N");
        var domain = new DomainModelBuilder();
        var parents = domain.Entity<Parent>("bounded/parent");
        var children = domain.Entity<Child>("bounded/child");
        var owner = children.References(c => c.ParentId, parents);
        var bindings = PostgresPersistenceBindings.Define(new("bounded"), b =>
        {
            b.Entity(parents, PostgresEntityRepositoryMapping.For(parents).Table(schema, "parents")
                .Identity(p => p.Id, "id").Partition(p => p.Partition, "tenant").Column(p => p.Note, "note").Build());
            b.Entity(children, PostgresEntityRepositoryMapping.For(children).Table(schema, "children")
                .Identity(c => c.Id, "id").Partition(c => c.Partition, "tenant")
                .Column(c => c.ParentId, "parent_id").Column(c => c.Quantity, "quantity").Build());
        });
        var items = owner.Project(c => new Line(c.Id, c.Quantity));
        var lookup = parents.Where((Parent p, string id) => p.Id == id && p.Partition == "local")
            .SingleOrDefault("basket", p => new Basket(p.Id, items.For(p)));
        var store = bindings.Bind(db, "test");
        await using var setup = db.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.parents (id text, tenant text, note text);
            CREATE TABLE {schema}.children (id text, tenant text, parent_id text, quantity int);
            INSERT INTO {schema}.parents VALUES ('é','local','one'), ('é','other','two'), ('x','local','empty');
            INSERT INTO {schema}.children VALUES ('b','local','é',2), ('a','local','é',1);
            """);
        await setup.ExecuteNonQueryAsync();
        try
        {
            // Two UTF-8 bytes of parent id per row, one child id, an integer and a true marker.
            const int bytes = 2 * (2 + 1 + sizeof(int) + sizeof(bool));
            var exact = store.Query(lookup, 2, bytes).RequireCompiledProjection();
            Assert.Equal($"{exact.Artifact.Statement.Text} LIMIT 3",
                PostgresQueryRowsReader.PrepareCommandText(exact.Artifact, 2));
            Assert.Equal([new Line("a", 1), new Line("b", 2)], (await exact.ReadAsync("é"))!.Lines);
            Assert.Null(await exact.ReadAsync("absent"));
            Assert.Equal("x", (await exact.ReadAsync("x"))!.Id);
            // Verify actual pooled SQL. A session retains the full projection.
            await using var check = db.CreateCommand("SELECT statement FROM pg_prepared_statements WHERE strpos(statement, $1) > 0");
            check.Parameters.AddWithValue(schema);
            var executed = Assert.IsType<string>(await check.ExecuteScalarAsync());
            Assert.DoesNotContain("AS \"slot_0\"", executed);
            Assert.Contains("AS \"slot_1\"", executed);
            Assert.EndsWith(" LIMIT 3", executed);
            await using (var session = await exact.OpenReadSessionAsync())
                Assert.Equal("é", (await session.ReadAsync("é"))!.Id);
            Assert.Empty((await store.Query(lookup, 1, 1).ReadAsync("x"))!.Lines);
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(
                () => store.Query(lookup, 2, bytes - 1).ReadAsync("é"));
            await Assert.ThrowsAsync<PostgresNpgsqlResultRowLimitExceededException>(
                () => store.Query(lookup, 1, bytes).ReadAsync("é"));
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task Standalone_key_lookup_uses_both_index_columns_and_keeps_ordinal_equality()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var schema = "lookup_" + Guid.NewGuid().ToString("N");
        var parent = new DomainModelBuilder().Entity<Parent>("lookup/parent");
        var bindings = PostgresPersistenceBindings.Define(new("lookup"), b =>
            b.Entity(parent, PostgresEntityRepositoryMapping.For(parent).Table(schema, "parents")
                .Identity(p => p.Id, "id").Partition(p => p.Partition, "tenant").Column(p => p.Note, "note").Build()));
        var store = bindings.Bind(db, "lookup");
        var lookup = parent.Where((Parent p, string id) => id == p.Id && p.Partition == "local")
            .Array("lookup", rows => rows.Select(p => new Parent(p.Id, p.Partition, p.Note)));
        var reader = store.Query(lookup, 8, 1024);
        await using var connection = await db.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var setup = new NpgsqlCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE {schema}.parents (tenant text, id text, note text NOT NULL, PRIMARY KEY (tenant, id));
            INSERT INTO {schema}.parents SELECT 'local', 'p'||i, 'note' FROM generate_series(1, 2000) i;
            ANALYZE {schema}.parents;
            """, connection, transaction);
        await setup.ExecuteNonQueryAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN " + reader.Artifact.Statement.Text, connection, transaction);
        foreach (var slot in reader.Artifact.Statement.Parameters)
            explain.Parameters.AddWithValue(slot.ConstantValue ?? "p1");
        await using (var plan = await explain.ExecuteReaderAsync())
        {
            var lines = new List<string>();
            while (await plan.ReadAsync()) lines.Add(plan.GetString(0));
            var condition = Assert.Single(lines, line => line.Contains("Index Cond:"));
            Assert.Contains("tenant", condition);
            Assert.Contains("id", condition);
        }

        // The native index can return candidates that fail the required ordinal comparison.
        setup.CommandText = $"""
            CREATE COLLATION {schema}.ci (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
            ALTER TABLE {schema}.parents ALTER COLUMN id TYPE text COLLATE {schema}.ci,
                ALTER COLUMN tenant TYPE text COLLATE {schema}.ci;
            INSERT INTO {schema}.parents VALUES ('LOCAL', 'extra', 'other');
            """;
        await setup.ExecuteNonQueryAsync();
        Assert.Equal("p1", Assert.Single(await reader.ReadAsync(transaction, "p1")).Id);
        Assert.Empty(await reader.ReadAsync(transaction, "P1"));
        Assert.Empty(await reader.ReadAsync(transaction, "extra"));
        var except = parent.Where((Parent p, string id) => p.Id != id && p.Id == "p1")
            .Array("except", rows => rows.Select(p => new Parent(p.Id, p.Partition, p.Note)));
        Assert.Single(await store.Query(except, 8, 1024).ReadAsync(transaction, "P1"));
    }

    [Theory]
    [InlineData("key", true)]
    [InlineData("schema", true)]
    [InlineData("indexed", true)]
    [InlineData("ordinalIndex", true)]
    [InlineData("included", true)]
    [InlineData("reverse", false)]
    [InlineData("missingPartition", false)]
    [InlineData("wrongColumn", false)]
    [InlineData("disjunction", false)]
    [InlineData("childNote", false)]
    public void Requires_a_complete_key_and_direct_root_assignments(string variant, bool admitted)
    {
        var domain = new DomainModelBuilder();
        // Exercise distinct qualified shapes with the same local name and key path.
        var parents = domain.Entity<Parent>("parents/entry");
        var children = domain.Entity<Child>("children/entry");
        var reference = children.References(c => c.ParentId, parents);
        var bindings = PostgresPersistenceBindings.Define(new("db"), b =>
        {
            if (variant is "schema" or "reverse") b.Schema();
            if (variant == "indexed") b.Schema(configure: s => s.Index(children, c => c.ParentId, "by_parent"));
            if (variant == "ordinalIndex") b.Schema(configure: s => s.Collation(children, c => c.ParentId, "C")
                .Index(children, c => c.ParentId, "by_parent"));
            if (variant == "included") b.Schema(configure: s => s.Index(children, c => c.Id, "by_id", c => c.ParentId));
            b.Entity(parents, PostgresEntityRepositoryMapping.For(parents).Table("public", "parents")
                .Identity(p => p.Id, "parent_id").Partition(p => p.Partition, "tenant").Column(p => p.Note, "note").Build());
            b.Entity(children, PostgresEntityRepositoryMapping.For(children).Table("public", "children")
                .Identity(c => c.Id, "child_id").Partition(c => c.Partition, "tenant")
                .Column(c => c.ParentId, "parent_id").Column(c => c.Quantity, "quantity").Build());
        });
        var query = new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<Detail>("details", (q, id, output) =>
        {
            var source = q.Source(parents);
            var root = variant switch
            {
                "reverse" => source.Where(p => id.Value == p.Id && "other" != p.Partition),
                "missingPartition" => source.Where(p => p.Id == id.Value),
                "wrongColumn" => source.Where(p => p.Note == id.Value && p.Partition == "local"),
                "disjunction" => source.Where(p => p.Id == id.Value || p.Partition == "local"),
                _ => source.Where(p => p.Id == id.Value && p.Partition == "local")
            };
            var lines = root.TraverseInverse(reference);
            var result = output.From(lines).Key(root, p => p.Id, d => d.Id);
            result = variant == "childNote"
                ? result.Field(d => d.Note, lines, c => c.Partition)
                : result.Field(d => d.Note, root, p => p.Note);
            return result.Collection(d => d.Lines, lines, c => c.Id, l => l.Id,
                items => items.Field(l => l.Quantity, lines, c => c.Quantity));
        });

        var artifact = bindings.Prepare(query.CompilationRequest);
        if (variant == "key")
        {
            var sql = artifact.Statement.Text;
            Assert.Equal(2, artifact.Statement.Parameters.Length);
            Assert.Equal("local", artifact.Statement.Parameters[1].ConstantValue);
            Assert.Contains("$2 COLLATE", sql);
            Assert.Contains("= $2)", sql);
            Assert.DoesNotContain("local", sql);
            Assert.DoesNotContain("$3", sql);
            Assert.DoesNotContain("FROM (", sql);
            Assert.Contains("CASE WHEN", sql);
            Assert.Contains("IS NOT NULL THEN TRUE END", sql);
            foreach (var field in artifact.ResultFields)
                Assert.Contains($"AS \"{field.Alias}\"", sql);
            Assert.DoesNotContain("shape_entity_parents_entry", sql);
            Assert.Contains("AS \"__presence__shape_entity_children_entry\"", sql);
            Assert.Equal($"{sql} LIMIT 9", PostgresQueryRowsReader.PrepareCommandText(artifact, 8));
            var restored = PostgresRelationQueryArtifactJsonSerializer.DeserializeTrusted(
                PostgresRelationQueryArtifactJsonSerializer.Serialize(artifact));
            Assert.Null(restored.LookupQuery);
            Assert.EndsWith($"FROM ({sql}) AS bounded_result LIMIT 9",
                PostgresQueryRowsReader.PrepareCommandText(restored, 8));
            Assert.Equal(sql, bindings.Prepare(query.CompilationRequest).Statement.Text);
        }
        if (variant is "key" or "schema" or "reverse" or "indexed" or "ordinalIndex" or "included")
        {
            // Only the schema-backed lookup can rely on the column for both the
            // runtime id and the literal tenant. A join needs a common collation.
            var sql = artifact.Statement.Text;
            Assert.Equal(variant == "key", sql.Contains("$1 COLLATE"));
            Assert.Equal(variant == "key", sql.Contains("$2 COLLATE"));
            var collation = variant == "indexed" ? "default" : "C";
            Assert.Contains($"COLLATE \"{collation}\"", sql);
            Assert.Equal(artifact.Fingerprint, PostgresRelationQueryArtifactJsonSerializer.DeserializeTrusted(
                PostgresRelationQueryArtifactJsonSerializer.Serialize(artifact)).Fingerprint);
        }
        using var database = NpgsqlDataSource.Create("Host=localhost;Database=test");
        var runtime = new PostgresNpgsqlRuntimeBinding(new("db"), database, "test");
        var reader = new PostgresQueryRowsReader(artifact, runtime, 8, long.MaxValue);
        var projection = reader.PrepareProjection(query, stream: true)!;
        var body = query.CompilationRequest.DefinitionDocument.Definition.Body;
        if (variant == "childNote")
        {
            Assert.False(projection.HasUnconditionalParent);
            return;
        }
        var slots = projection.ParentSlots();
        var identity = projection.ParentIdentity;
        var plan = reader.PrepareSingleton(bindings, body, slots, identity, true);
        var decode = reader.PrepareSingleton(bindings, body, slots, identity, false);
        Assert.Equal(admitted, plan is not null);
        Assert.Equal(admitted, decode is not null);
        var inferred = reader.PrepareSingleton(bindings, body, slots, identity, false, inferPresence: true);
        Assert.Equal(admitted, inferred is not null);
        if (!admitted) return;
        Assert.Null(decode!.Sql);
        Assert.Contains("LIMIT 9", plan!.Sql);
        Assert.DoesNotContain("GROUP BY", plan.Sql);
        Assert.Equal(slots, Enumerable.Range(0, plan.ParentSlots.Length).Where(i => plan.ParentSlots[i]));
        Assert.Null(reader.PrepareSingleton(bindings, body, slots, slots.Single(i => i != identity), true));
        var bounded = new PostgresQueryRowsReader(artifact, runtime, 8, 1024);
        using var events = new Decisions();
        var store = bindings.Bind(database, "test");
        _ = store.QueryWithStreamingProjection(query, 8, 1024).PrepareKeyedWebJson();
        Assert.Contains("KeyedLookupUnavailable", events.Reasons);
        Assert.Null(bounded.PrepareSingleton(bindings, body, slots, identity, true));
        Assert.Null(bounded.PrepareSingleton(bindings, body, slots, identity, false, inferPresence: true));
        if (variant == "key")
        {
            Assert.Empty(inferred!.PresenceSources);
            Assert.Null(inferred.Sql);
            return;
        }

        var witness = Assert.Single(inferred!.PresenceSources);
        Assert.DoesNotContain(witness, slots);
        var marker = Assert.Single(artifact.PresenceBindings);
        Assert.Equal(marker.Binding, Assert.Single(artifact.ResultFields[witness].PresenceDependencies));
        Assert.Contains("LIMIT 9", inferred.Sql);
        var terminal = inferred.Sql!.Split(" FROM (", 2)[0];
        Assert.DoesNotContain(marker.Alias, terminal);
        Assert.Contains($"FROM ({artifact.Statement.Text}) AS bounded_result LIMIT 9", inferred.Sql);
        var flat = reader.PrepareSingleton(bindings, body, slots, identity, false, inferPresence: true, flattenJoins: true)!;
        Assert.True(flat.Flattened);
        Assert.Equal(inferred.PresenceSources, flat.PresenceSources);
        Assert.EndsWith(" LIMIT 9", flat.Sql);
        Assert.DoesNotContain("FROM (", flat.Sql);
        Assert.Contains("LEFT JOIN", flat.Sql);
        Assert.Contains("COLLATE", flat.Sql);
        Assert.Contains("$1", flat.Sql);
        Assert.Contains("$2", flat.Sql);
        Assert.DoesNotContain("$3", flat.Sql);
        var combined = reader.PrepareSingleton(bindings, body, slots, identity, true, inferPresence: true)!;
        Assert.True(combined.HasHeader);
        Assert.EndsWith("ORDER BY r.n", combined.Sql);
        Assert.Equal(inferred.PresenceSources, combined.PresenceSources);
        var values = new object?[artifact.ResultFields.Length + 1];
        values[witness] = "present";
        inferred.RestorePresence(values);
        Assert.Equal(true, values[^1]);
        values[witness] = null;
        inferred.RestorePresence(values);
        Assert.Null(values[^1]);
    }

    public sealed record Item(string Id, string Partition, string? Description);
    public sealed record EnrichedLine(string Id, string? Description);
    public sealed record EnrichedDetail(string Id, IReadOnlyList<EnrichedLine> Lines);

    [Fact]
    public void Nullable_payload_cannot_replace_the_marker_for_a_second_join()
    {
        var domain = new DomainModelBuilder();
        var parents = domain.Entity<Parent>("lookup/parent");
        var children = domain.Entity<Child>("lookup/child");
        // The CLR convention treats string? as optional. Declare an always
        // present, nullable column explicitly for this compiler test.
        var definition = ObjectEntityDefinition.For<Item>(new("lookup/item"));
        var items = new DomainEntity<Item>(new EntityDefinition(definition.Name,
            [.. definition.Fields.Select(field => new FieldDefinition(field.Name, field.Type,
                presence: FieldPresence.Required, nullability: field.Nullability))]));
        var owner = children.References(c => c.ParentId, parents);
        var lookup = children.References(c => c.Id, items);
        var bindings = PostgresPersistenceBindings.Define(new("db"), b =>
        {
            b.Schema();
            b.Entity(parents, PostgresEntityRepositoryMapping.For(parents).Table("public", "parents")
                .Identity(p => p.Id, "id").Partition(p => p.Partition, "tenant").Column(p => p.Note, "note").Build());
            b.Entity(children, PostgresEntityRepositoryMapping.For(children).Table("public", "children")
                .Identity(c => c.Id, "id").Partition(c => c.Partition, "tenant")
                .Column(c => c.ParentId, "parent_id").Column(c => c.Quantity, "quantity").Build());
            b.Entity(items, PostgresEntityRepositoryMapping.For(items).Table("public", "items")
                .Identity(i => i.Id, "id").Partition(i => i.Partition, "tenant").Column(i => i.Description, "description").Build());
        });
        var query = new QueryModelBuilder().WithInput<string>("id").SingleOrDefault<EnrichedDetail>("enriched", (q, id, output) =>
        {
            var root = q.Source(parents).Where(p => p.Id == id.Value && p.Partition == "local");
            var lines = root.TraverseInverse(owner);
            var product = lines.Traverse(lookup);
            return output.From(product).Key(root, p => p.Id, d => d.Id)
                .Collection(d => d.Lines, lines, c => c.Id, l => l.Id,
                    fields => fields.Field(l => l.Description, product, item => item.Description));
        });
        var artifact = bindings.Prepare(query.CompilationRequest);
        var body = query.CompilationRequest.DefinitionDocument.Definition.Body;
        Assert.Equal(2, artifact.PresenceBindings.Length);
        var rootSlot = Assert.Single(artifact.ResultFields.Select((f, i) => (f, i)),
            pair => pair.f.PresenceDependencies.IsEmpty).i;
        var plan = PostgresSingletonProjection.Prepare(bindings, body, artifact, 8, [rootSlot], rootSlot, false, true);
        Assert.NotNull(plan);
        Assert.Empty(plan.PresenceSources);
        Assert.Null(plan.Sql);
    }

    [Fact]
    public void Independent_outer_joins_restore_their_own_markers_in_native_order()
    {
        var plan = new PostgresSingletonProjection(null, [true, false, false, false, false], 0, false, [2, 1]);
        object?[] values = ["parent", "child", null, null, null];
        plan.RestorePresence(values);
        Assert.Null(values[3]);
        Assert.Equal(true, values[4]);
        values[1] = null;
        values[2] = 0;
        plan.RestorePresence(values);
        Assert.Equal(true, values[3]);
        Assert.Null(values[4]);
    }
}
