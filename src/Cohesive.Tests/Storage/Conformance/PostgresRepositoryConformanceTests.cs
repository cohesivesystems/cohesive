using Cohesive.Adapters.Marten;
using Marten;
using JasperFx.Events;
using Microsoft.Extensions.Logging;
using Xunit.Abstractions;
using System.Diagnostics;
using System.Collections.Concurrent;
using Cohesive.Adapters.Postgres;
using Cohesive.Adapters.Sql;
using Cohesive.ExecutionKernel.TestFixtures.Storage;
using Npgsql;
using Cohesive.Storage;
using Cohesive.Storage.Processes;
using Cohesive.Prelude;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.Execution;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;

namespace Cohesive.Tests.Storage.Conformance;

public sealed partial class PostgresRepositoryConformanceTests(ITestOutputHelper output)
{
    const string ConnectionVariable = "COHESIVE_POSTGRES_TEST_CONNECTION_STRING";

    public sealed record WriteItem(string Id, string Tenant, int Units);

    [PostgresFact]
    public async Task MappedParametersRoundTripNullThenValueThenNullOnOnePreparedCommand()
    {
        var id = Guid.NewGuid();
        var day = new DateOnly(2026, 1, 2);
        var local = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        var instant = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2));
        byte[] bytes = [0, 42, 255];
        (PostgresRelationQueryScalarType Type, ObservationValue Input, object Expected)[] fields =
        [
            (PostgresRelationQueryScalarType.Boolean, ObservationValue.FromBool(true), true),
            (PostgresRelationQueryScalarType.Int32, ObservationValue.FromInt64(-123), -123),
            (PostgresRelationQueryScalarType.Int64, ObservationValue.FromInt64(long.MaxValue), long.MaxValue),
            (PostgresRelationQueryScalarType.Numeric, ObservationValue.FromDecimal(1.25m), 1.25m),
            (PostgresRelationQueryScalarType.Text, ObservationValue.FromString("café"), "café"),
            (PostgresRelationQueryScalarType.Uuid, ObservationValue.FromString(id.ToString("D")), id),
            (PostgresRelationQueryScalarType.Date, ObservationValue.FromDateOnly(day), day),
            (PostgresRelationQueryScalarType.Timestamp, ObservationValue.FromString(local.ToString("O")), local),
            (PostgresRelationQueryScalarType.TimestampWithTimeZone, ObservationValue.FromDateTimeOffset(instant), instant.UtcDateTime),
            (PostgresRelationQueryScalarType.Bytea, ObservationValue.FromBytes(bytes), bytes)
        ];
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        await using var connection = await db.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT " + string.Join(", ", Enumerable.Range(1, fields.Length).Select(i => $"${i}"));
        foreach (var present in new[] { false, true, false })
        {
            for (var i = 0; i < fields.Length; i++)
                PostgresEntityRepository.BindField(command.Parameters, i,
                    present ? fields[i].Input : ObservationValue.Null, new("Field", "field", fields[i].Type));
            if (!command.IsPrepared)
                await command.PrepareAsync();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                for (var i = 0; i < fields.Length; i++)
                    Assert.Equal(present ? fields[i].Expected : DBNull.Value, reader.GetValue(i));
            }
            PostgresNpgsqlExecution.ClearInputs(command);
            Assert.All(command.Parameters, parameter => Assert.Null(parameter.Value));
        }
    }

    [PostgresFact]
    public async Task OverlappingWritesRebindAcrossConnectorsAndRollback()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable)!)
        {
            MaxPoolSize = 4, MaxAutoPrepare = 16, AutoPrepareMinUsages = 2
        };
        await using var db = NpgsqlDataSource.Create(settings.ConnectionString);
        var table = $"items_{Guid.NewGuid():N}";
        var item = new DomainModelBuilder().Entity<WriteItem>("write/item");
        var mapping = PostgresEntityRepositoryMapping.For(item).Table("public", table)
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "units").Build();
        var bindings = PostgresPersistenceBindings.Define(new("db"), b => b.Entity(item, mapping)
            .Schema(PostgresSchemaInitialization.CreateIfMissing));
        var context = OperationContext.Create();
        try
        {
            await bindings.PrepareSchemaAsync(db);
            var repository = bindings.Bind(db, "writes").Repository(item);
            var items = Enumerable.Range(1, 32).Select(i => new WriteItem($"id-{i}", $"tenant-{i % 3}", i)).ToArray();
            var writes = items.Select(row => repository.Upsert(context, row)).ToArray();
            var original = await Task.WhenAll(writes);
            var updated = items.Select(row => row with { Units = -row.Units }).ToArray();
            var current = await Task.WhenAll(updated.Select((row, i) =>
                repository.Upsert(context, row, original[i].ConcurrencyToken)));

            var conflict = repository.Upsert(context, items[0], original[0].ConcurrencyToken);
            await Assert.ThrowsAsync<ObservationConcurrencyConflictException>(() => conflict);

            EntityBatchWriteRequest<WriteItem> stale = new(
                [new(items[0]), new(items[1], original[1].ConcurrencyToken)], EntityBatchAtomicity.AllOrNothing);
            await Assert.ThrowsAsync<ObservationConcurrencyConflictException>(() => repository.UpsertBatch(context, stale));
            foreach (var row in updated)
                Assert.Equal(row, await repository.TryGetEntity(context, row.Id));

            await repository.Upsert(context, items[0], current[0].ConcurrencyToken);
            await repository.Upsert(context, items[1]);
            Assert.Equal(items[0], await repository.TryGetEntity(context, items[0].Id));
            Assert.Equal(items[1], await repository.TryGetEntity(context, items[1].Id));

            // A later successful write must leave earlier public tasks intact.
            for (var i = 0; i < writes.Length; i++)
                Assert.Same(original[i], await writes[i]);
            await Assert.ThrowsAsync<ObservationConcurrencyConflictException>(() => conflict);
        }
        finally
        {
            await using var cleanup = db.CreateCommand($"DROP TABLE IF EXISTS public.{table}");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresTheory]
    [MemberData(nameof(EntityRepositoryConformance.BasicCases), MemberType = typeof(EntityRepositoryConformance))]
    public async Task Conforms(RepositoryProbe probe)
        => await WithRepository((repository, _, _) => EntityRepositoryConformance.Verify(repository, probe));

    static async Task WithRepository(Func<PostgresEntityRepository, NpgsqlDataSource, string, Task> verify, int maximumReceiptBytes = 1_048_576, ILoggerFactory? loggerFactory = null, EntityStateAuthority? authority = null,
        EntityReconstitutionMode reconstitution = EntityReconstitutionMode.CheckpointAndTail, int maximumReplayActions = 10_000)
    {
        var dataSourceBuilder = new NpgsqlDataSourceBuilder(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        if (loggerFactory is not null) dataSourceBuilder.UseLoggerFactory(loggerFactory);
        await using var dataSource = dataSourceBuilder.Build();
        var schema = "adoption_" + Guid.NewGuid().ToString("N");
        var mapping = Mapping(schema);
        await using var connection = await dataSource.OpenConnectionAsync();
        await using (var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", connection)) await create.ExecuteNonQueryAsync();
        try
        {
            await using (var create = new NpgsqlCommand($"""
                CREATE TABLE {schema}.controls (
                    "Id" text NOT NULL, "Tenant" text NOT NULL, "Status" text NOT NULL,
                    "Attempt" bigint NOT NULL, "Enabled" boolean NOT NULL, "Limit" numeric NOT NULL,
                    "ScheduledAt" timestamptz NOT NULL, "InputDigest" bytea NOT NULL,
                    observation_version bigint NOT NULL, PRIMARY KEY ("Tenant", "Id"))
                """, connection)) await create.ExecuteNonQueryAsync();
            var receipts = new PostgresTransitionReceiptOptions(schema, "receipts", "tenant/a", maximumReceiptBytes);
            await using (var create = new NpgsqlCommand(receipts.SchemaSql, connection)) await create.ExecuteNonQueryAsync();
            var receiptStorage = await receipts.BindAsync(dataSource);
            using var store = DocumentStore.For(options =>
            {
                options.AutoCreateSchemaObjects = JasperFx.AutoCreate.None;
                options.Connection(dataSource);
                options.DatabaseSchemaName = schema;
                options.UseCohesiveEntityHistory();
            });
            PostgresEntityHistoryStorage? history = null;
            if (authority is { } selected)
            {
                await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
                history = await MartenEntityHistoryStorage.BindAsync(dataSource, store, selected, reconstitution, checkpointInterval: 2, maximumReplayActions: maximumReplayActions);
            }
            var repository = new PostgresEntityRepository(RunControlFixture.Entity,
                new(new("adoption/postgres"), dataSource, "cohesive.conformance"), mapping, receiptStorage, history);
            await verify(repository, dataSource, schema);
        }
        finally
        {
            // The random schema belongs exclusively to this test invocation.
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }



    [PostgresFact]
    public Task Oversized_receipt_rolls_back_state_and_leaves_no_replay_evidence() => WithRepository(async (repository, _, _) =>
    {
        var context = OperationContext.Create();
        var before = await repository.Upsert(context, RunControlFixture.Write(RunControlFixture.Initial()));
        var evidence = RunControlFixture.Prepare(before);
        var commit = RunControlFixture.Commit(evidence, evidence.Decision,
            RunControlFixture.Lower(evidence, evidence.Decision, RunControlFixture.Contracts()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.CommitTransitionOperation(context, commit));
        Assert.Equal(before, await repository.TryGet(context, "run/1", new(partitionKey: "tenant/a")));
        Assert.Equal(EntityTransitionOperationDisposition.NotFound,
            (await repository.TryGetTransitionOperation(context, evidence.Request)).Disposition);
    }, maximumReceiptBytes: 1);

    [PostgresFact]
    public Task Competing_create_if_absent_never_overwrites_the_winner() => WithRepository(async (repository, _, _) =>
    {
        var context = OperationContext.Create();
        var state = RunControlFixture.Write(RunControlFixture.Initial()).Entity;
        async Task<bool> Attempt()
        {
            try { await repository.Create(context, state, EntityCreationPolicy.IfAbsent); return true; }
            catch (ObservationConcurrencyConflictException) { return false; }
        }
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Attempt()));
        Assert.Single(results, result => result);
        var winner = await repository.TryGet(context, "run/1", new(partitionKey: "tenant/a"));
        Assert.Equal(state, winner!.Entity);
        await Assert.ThrowsAsync<ObservationConcurrencyConflictException>(() => repository.Create(context,
            RunControlFixture.Write(RunControlFixture.Initial() with { Status = "must-not-overwrite" }).Entity, EntityCreationPolicy.IfAbsent));
        Assert.Equal(winner, await repository.TryGet(context, "run/1", new(partitionKey: "tenant/a")));
    });



    [PostgresFact]
    public Task Corrupt_receipt_is_rejected_instead_of_replayed() => WithRepository(async (repository, database, schema) =>
    {
        var context = OperationContext.Create();
        var before = await repository.Upsert(context, RunControlFixture.Write(RunControlFixture.Initial()));
        var evidence = RunControlFixture.Prepare(before);
        var commit = RunControlFixture.Commit(evidence, evidence.Decision,
            RunControlFixture.Lower(evidence, evidence.Decision, RunControlFixture.Contracts()));
        await repository.CommitTransitionOperation(context, commit);
        await using var corrupt = database.CreateCommand($"UPDATE {schema}.receipts SET content_hash='corrupt'");
        await corrupt.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.TryGetTransitionOperation(context, evidence.Request));
        var stored = await repository.TryGet(context, "run/1", new(partitionKey: "tenant/a"));
        Assert.Equal(1, stored!.Entity.Version);
    });



    [PostgresFact]
    public Task Receipt_schema_is_checked_and_column_order_is_irrelevant() => WithRepository(async (repository, database, schema) =>
    {
        await using (var reorder = database.CreateCommand($"""
            DROP TABLE {schema}.receipts;
            CREATE TABLE {schema}.receipts (
                format_version integer NOT NULL, content_hash text NOT NULL, content bytea NOT NULL,
                creation_subject text NULL, subject_id text NOT NULL, operation_id text NOT NULL,
                partition_key text NOT NULL, entity_type text NOT NULL,
                PRIMARY KEY(entity_type, partition_key, operation_id),
                UNIQUE(entity_type, partition_key, creation_subject));
            """)) await reorder.ExecuteNonQueryAsync();
        var options = new PostgresTransitionReceiptOptions(schema, "receipts", "tenant/a");
        await options.BindAsync(database);
        await EntityTransitionReceiptConformance.ConcurrentReplay(repository);
        await using (var change = database.CreateCommand($"ALTER TABLE {schema}.receipts ALTER COLUMN format_version TYPE bigint"))
            await change.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => options.BindAsync(database));
        Assert.Equal(Cohesive.Adapters.Postgres.PostgresSchemaDiagnosticCodes.ColumnMismatch, failure.Code);
        Assert.Equal("format_version", failure.Column);
    });

    [PostgresFact]
    public Task Standalone_unique_index_violation_is_resolved_as_receipt_conflict() => WithRepository(async (_, database, schema) =>
    {
        var options = new PostgresTransitionReceiptOptions(schema, "receipts", "tenant/a");
        // Create the independent index before the primary key so PostgreSQL checks it first.
        // The admitted schema still contains both required constraints throughout the commit test.
        await using (var recreate = database.CreateCommand($"DROP TABLE {schema}.receipts;" +
            options.SchemaSql.Replace("PRIMARY KEY (entity_type, partition_key, operation_id),", "", StringComparison.Ordinal)))
            await recreate.ExecuteNonQueryAsync();
        const string indexName = "standalone_operation_fence";
        await using (var indexes = database.CreateCommand($"""
            CREATE UNIQUE INDEX {indexName} ON {schema}.receipts(entity_type,partition_key,operation_id);
            ALTER TABLE {schema}.receipts ADD PRIMARY KEY(entity_type,partition_key,operation_id);
            """)) await indexes.ExecuteNonQueryAsync();
        var storage = await options.BindAsync(database);
        var repository = new PostgresEntityRepository(RunControlFixture.Entity,
            new(new("adoption/postgres"), database, "cohesive.conformance"), Mapping(schema), storage);
        var violations = new ConcurrentQueue<string>();
        void Observe(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (args.Exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } error
                && error.SchemaName == schema && error.ConstraintName == indexName)
                violations.Enqueue(error.ConstraintName);
        }
        AppDomain.CurrentDomain.FirstChanceException += Observe;
        try
        {
            // Includes a valid conditional entity write followed by a duplicate receipt insert,
            // structured IdentityConflict resolution, retained replay evidence and rollback of state/token.
            await EntityTransitionReceiptConformance.ConcurrentReplay(repository);
            Assert.NotEmpty(violations);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Observe; }
    });

    [PostgresFact]
    public Task Receipt_conflicts_include_redundant_unique_fences_but_admission_still_requires_primary_key() => WithRepository(async (_, database, schema) =>
    {
        await using (var add = database.CreateCommand($"ALTER TABLE {schema}.receipts ADD CONSTRAINT duplicate_operation_fence UNIQUE(entity_type,partition_key,operation_id)"))
            await add.ExecuteNonQueryAsync();
        await using (var addIndex = database.CreateCommand($"CREATE UNIQUE INDEX standalone_operation_fence ON {schema}.receipts(entity_type,partition_key,operation_id)"))
            await addIndex.ExecuteNonQueryAsync();
        var options = new PostgresTransitionReceiptOptions(schema, "receipts", "tenant/a");
        var storage = await options.BindAsync(database);
        Assert.Contains("standalone_operation_fence", storage.FenceNames);
        Assert.Contains("duplicate_operation_fence", storage.FenceNames);
        Assert.Contains("receipts_pkey", storage.FenceNames);
        await using (var drop = database.CreateCommand($"ALTER TABLE {schema}.receipts DROP CONSTRAINT receipts_pkey"))
            await drop.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => options.BindAsync(database));
        Assert.Equal(Cohesive.Adapters.Postgres.PostgresSchemaDiagnosticCodes.KeyMismatch, failure.Code);
        Assert.Contains("immediate primary/unique key", failure.Message);
        Assert.IsAssignableFrom<InvalidOperationException>(failure);
    });

    [PostgresFact]
    public Task Receipt_schema_requires_both_uniqueness_fences() => WithRepository(async (_, database, schema) =>
    {
        await using var change = database.CreateCommand($"ALTER TABLE {schema}.receipts DROP CONSTRAINT receipts_entity_type_partition_key_creation_subject_key");
        await change.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => new PostgresTransitionReceiptOptions(schema, "receipts", "tenant/a").BindAsync(database));
        Assert.Equal(Cohesive.Adapters.Postgres.PostgresSchemaDiagnosticCodes.KeyMismatch, failure.Code);
    });

    [PostgresFact]
    public Task Validated_storage_is_bound_to_its_native_data_source_and_partition() => WithRepository(async (repository, database, schema) =>
    {
        var binding = new ProcessTransitionOperationBinding(RunControlFixture.Start.Compile().Plan!, repository, RunControlFixture.Contracts());
        Assert.Equal("tenant/a", binding.PartitionKey);
        Assert.Throws<ArgumentException>(() => new ProcessTransitionOperationBinding(binding.Plan, repository,
            RunControlFixture.Contracts(), partitionKey: "wrong"));
        var storage = await new PostgresTransitionReceiptOptions(schema, "receipts", "tenant/a").BindAsync(database);
        await using var other = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        Assert.Throws<ArgumentException>(() => new PostgresEntityRepository(RunControlFixture.Entity,
            new(new("other"), other, "test"), Mapping(schema), storage));
    });

    [PostgresFact]
    public async Task Fresh_native_commits_remove_the_external_receipt_round_trip()
    {
        var counter = new CommandCounter();
        using var logging = LoggerFactory.Create(builder => builder.AddProvider(counter).SetMinimumLevel(LogLevel.Debug));
        await WithRepository(async (repository, _, _) =>
        {
            const int samples = 30;
            var context = OperationContext.Create();
            var elapsed = new double[2];
            var contracts = RunControlFixture.Contracts();
            for (var sample = 0; sample < samples + 2; sample++)
            for (var mode = 0; mode < 2; mode++)
            {
                var index = sample * 2 + mode;
                var before = await repository.Upsert(context, RunControlFixture.Write(RunControlFixture.Initial("run/" + index)));
                var evidence = RunControlFixture.Prepare(before, occurrence: index);
                var commit = RunControlFixture.Commit(evidence, evidence.Decision, RunControlFixture.Lower(evidence, evidence.Decision, contracts));
                counter.Commands.Clear();
                var start = Stopwatch.GetTimestamp();
                // Reconstruct only the former external preflight, with identical native transaction work.
                if (mode == 0) await repository.TryGetTransitionOperation(context, commit.Request);
                var result = await repository.CommitTransitionOperation(context, commit);
                var duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Assert.Equal(EntityTransitionOperationDisposition.Committed, result.Disposition);
                var reads = counter.Commands.Count(command => (command.Contains("SELECT content, content_hash", StringComparison.Ordinal) || command.Contains("SELECT 1 FROM", StringComparison.Ordinal)));
                Assert.Equal(mode == 0 ? 1 : 0, reads);
                if (sample >= 2) elapsed[mode] += duration;
            }
            output.WriteLine($"Warm native commit, {samples} alternating samples: former preflight {elapsed[0]/samples:F3} ms; write-first {elapsed[1]/samples:F3} ms. Receipt SELECTs: 1 -> 0. No timing assertion.");
        }, loggerFactory: logging);
    }

    sealed class CommandCounter : ILoggerProvider
    {
        public ConcurrentQueue<string> Commands { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Commands);
        public void Dispose() { }
        sealed class Logger(string category, ConcurrentQueue<string> commands) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == "Npgsql.Command" && id.Id == 2001) commands.Enqueue(formatter(state, exception));
            }
        }
    }

    static PostgresEntityRepositoryMapping Mapping(string schema) => new PostgresEntityRepositoryMapping(new SqlQualifiedTable(schema, "controls"),
        [
            new(nameof(RunControl.Id), "Id", PostgresRelationQueryScalarType.Text),
            new(nameof(RunControl.Tenant), "Tenant", PostgresRelationQueryScalarType.Text),
            new(nameof(RunControl.Status), "Status", PostgresRelationQueryScalarType.Text),
            new(nameof(RunControl.Attempt), "Attempt", PostgresRelationQueryScalarType.Int64),
            new(nameof(RunControl.Enabled), "Enabled", PostgresRelationQueryScalarType.Boolean),
            new(nameof(RunControl.Limit), "Limit", PostgresRelationQueryScalarType.Numeric),
            new(nameof(RunControl.ScheduledAt), "ScheduledAt", PostgresRelationQueryScalarType.TimestampWithTimeZone),
            new(nameof(RunControl.InputDigest), "InputDigest", PostgresRelationQueryScalarType.Bytea)
        ], identityField: nameof(RunControl.Id), partitionField: nameof(RunControl.Tenant));

    sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute(string? additionalConnection = null, bool requiresOwner = false)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
                Skip = $"Set {ConnectionVariable} to run PostgreSQL repository conformance.";
            else if (additionalConnection != null && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(additionalConnection)))
                Skip = $"Set {additionalConnection} to test a second PostgreSQL instance.";
            else if (requiresOwner && !string.Equals(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_OWNER"),
                         "true", StringComparison.OrdinalIgnoreCase))
                Skip = "Set COHESIVE_POSTGRES_TEST_OWNER=true with a PostgreSQL 14+ database owner login.";
        }
    }

    sealed class PostgresTheoryAttribute : TheoryAttribute
    {
        public PostgresTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
                Skip = $"Set {ConnectionVariable} to run PostgreSQL repository conformance.";
        }
    }
}
