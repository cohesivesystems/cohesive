using System.Security.Cryptography;
using System.Text;
using Cohesive.Adapters.Postgres;
using Cohesive.Execution;
using Cohesive.Storage.Processes;
using Cohesive.Tests.ExecutionKernel;
using Npgsql;
using NpgsqlTypes;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresProcessDurableStoreTests
{
    [Fact]
    public async Task Paging_InterleavedInstancesKeepIndependentBoundedReaders()
    {
        var readers = new PostgresProcessReaders();
        var id = new ProcessInstanceId("instance/first");
        var first = readers.For(id);
        var second = readers.For(new("instance/FIRST"));
        Assert.NotSame(first, second);
        var hits = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => readers.For(id))));
        Assert.All(hits, hit => Assert.Same(first, hit));

        for (int i = 2; i < PostgresProcessReaders.Capacity; i++)
            readers.For(new($"instance/{i}"));
        Assert.Same(first, readers.For(id));
        readers.For(new("instance/overflow"));
        Assert.Same(second, readers.For(new("instance/FIRST")));
        Assert.NotSame(first, readers.For(id));
    }

    [Fact]
    public void Paging_VerifiesCurrentRootAndBoundsAfterInterleavingAndEviction()
    {
        var checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;
        var document = new ProcessDurableAggregateDocument(
            checkpoint, ProcessStorageRevision.Initial, null, 0, [], [], []);
        var options = new PostgresProcessDurableStoreOptions("authority/bounded");
        var root = PostgresProcessDurableStorePaging.Page(document, options);
        var pages = root.Pages.DistinctBy(page => page.Fingerprint)
            .ToDictionary(page => page.Fingerprint, page => page.Content, StringComparer.Ordinal);
        var readers = new PostgresProcessReaders();
        var original = readers.For(document.InstanceId);
        Assert.Equal(document.InstanceId, Read(original, options).InstanceId);
        Assert.Throws<InvalidDataException>(() => Read(readers.For(new("different")), options));
        var limited = new PostgresProcessDurableStoreOptions(
            "authority/bounded", maximumAggregateBytes: root.AggregateBytes - 1);
        Assert.Throws<InvalidOperationException>(() => Read(readers.For(document.InstanceId), limited));

        for (int i = 0; i < PostgresProcessReaders.Capacity; i++)
            readers.For(new($"other/{i}"));
        var current = readers.For(document.InstanceId);
        Assert.NotSame(original, current);
        // A call already holding an evicted reader can finish without replacing the new one.
        Assert.Equal(document.InstanceId, Read(original, options).InstanceId);
        Assert.Same(current, readers.For(document.InstanceId));
        Assert.Equal(document.InstanceId, Read(current, options).InstanceId);
        pages.Clear();
        Assert.Throws<InvalidDataException>(() => Read(current, options));

        ProcessDurableAggregateDocument Read(
            PostgresProcessDurableStorePaging reader, PostgresProcessDurableStoreOptions limits) =>
            reader.Reconstruct(root.AggregateFingerprint, root.AggregateBytes, root.Manifest, pages, limits);
    }

    [Fact]
    public void Paging_RejectsUnknownAndMislabeledFormatsEvenWithAWarmReader()
    {
        var checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;
        var document = new ProcessDurableAggregateDocument(checkpoint, ProcessStorageRevision.Initial, null, 0, [], [], []);
        var options = new PostgresProcessDurableStoreOptions("authority/formats");
        var reader = new PostgresProcessDurableStorePaging(document.InstanceId);
        foreach (var inline in new[] { true, false })
        {
            var root = PostgresProcessDurableStorePaging.Page(document, options, inline);
            var pages = root.Pages.DistinctBy(page => page.Fingerprint)
                .ToDictionary(page => page.Fingerprint, page => page.Content, StringComparer.Ordinal);
            Assert.Equal(document.Revision, Read(root.StorageFormat).Revision);
            Assert.Throws<InvalidDataException>(() => Read("unknown"));
            Assert.Throws<InvalidDataException>(() => Read(inline
                ? PostgresProcessDurableStorePaging.Format : PostgresProcessDurableStorePaging.PreviousFormat));

            ProcessDurableAggregateDocument Read(string format) =>
                reader.Reconstruct(root.AggregateFingerprint, root.AggregateBytes, root.Manifest, pages, options, format);
        }
    }

    [Fact]
    public async Task Paging_ReconstructsCanonicalAggregateAndReusesUnchangedEvidencePages()
    {
        var fixture = ProcessDurabilityTestFixture.Create(
            definitionId: "process/postgres-durable-store/paging",
            semanticVariant: "postgres-paging");
        var reference = new InMemoryProcessDurableStore();
        var initialized = await reference.InitializeAsync(
            context: OperationContext.Create(),
            commitId: new("commit/postgres-process-paging"),
            checkpoint: fixture.Checkpoint);
        var before = Assert.Single(reference.CaptureDocument().Aggregates);
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-paging",
            minimumPageBytes: 256,
            targetPageBytes: 512,
            maximumPageBytes: 1024);
        var first = PostgresProcessDurableStorePaging.Page(before, options);

        _ = await reference.AcquireWorkerAsync(
            context: OperationContext.Create(),
            instanceId: before.InstanceId,
            expectedRevision: initialized.Snapshot!.Revision,
            owner: "worker/paging",
            leaseDuration: TimeSpan.FromMinutes(5),
            observedAtUtc: fixture.Checkpoint.UpdatedAtUtc.AddMinutes(1));
        var after = Assert.Single(reference.CaptureDocument().Aggregates);
        var second = PostgresProcessDurableStorePaging.Page(after, options);
        var pages = second.Pages
            .GroupBy(static page => page.Fingerprint, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group.First().Content,
                StringComparer.Ordinal);

        var paging = new PostgresProcessDurableStorePaging(before.InstanceId);
        var originalPages = first.Pages.DistinctBy(page => page.Fingerprint)
            .ToDictionary(page => page.Fingerprint, page => page.Content, StringComparer.Ordinal);
        var original = paging.Reconstruct(
            first.AggregateFingerprint, first.AggregateBytes, first.Manifest, originalPages, options);
        Assert.Equal(before.Revision, original.Revision);
        Assert.NotEqual(before.Revision, after.Revision);
        var reconstructed = paging.Reconstruct(
            aggregateFingerprint: second.AggregateFingerprint,
            aggregateBytes: second.AggregateBytes,
            manifest: second.Manifest,
            pages: pages,
            options: options);
        var expectedDocument = ProcessDurableStoreJsonSerializer.Serialize(new(
            schemaVersion: ProcessDurableStoreDocument.CurrentSchemaVersion,
            aggregates: [after]));
        var reconstructedDocument = ProcessDurableStoreJsonSerializer.Serialize(new(
            schemaVersion: ProcessDurableStoreDocument.CurrentSchemaVersion,
            aggregates: [reconstructed]));
        var firstFingerprints = first.Pages
            .Select(static page => page.Fingerprint)
            .ToHashSet(StringComparer.Ordinal);
        var newlyWrittenBytes = second.Pages
            .Where(page => !firstFingerprints.Contains(page.Fingerprint))
            .Sum(static page => page.Content.Length);

        Assert.Equal(expectedDocument, reconstructedDocument);
        Assert.All(second.Pages, page => Assert.InRange(page.Content.Length, 1, options.MaximumPageBytes));
        Assert.Contains(second.Pages, page => firstFingerprints.Contains(page.Fingerprint));
        Assert.True(newlyWrittenBytes < second.AggregateBytes);

        Assert.True(pages.Remove(second.Pages[0].Fingerprint));
        Assert.Throws<InvalidDataException>(() => paging.Reconstruct(
            aggregateFingerprint: second.AggregateFingerprint,
            aggregateBytes: second.AggregateBytes,
            manifest: second.Manifest,
            pages: pages,
            options: options));
    }

    [Fact]
    public void Paging_ShiftedReceiptHistoryResynchronizesAndOlderManifestsStillLoad()
    {
        var checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;
        var options = new PostgresProcessDurableStoreOptions("authority/receipt-pages");
        var fingerprint = new ProcessCommitFingerprint("sha256-v1:" + new string('a', 64));
        ProcessDurableAggregateDocument Document(int first) => new(
            checkpoint, ProcessStorageRevision.Initial, null, 0, [],
            [.. Enumerable.Range(first, 5000 - first).Select(index =>
                new ProcessDurableLocalMutationReceipt($"receipt/{index:D6}", fingerprint))], []);

        var original = PostgresProcessDurableStorePaging.Page(Document(1), options);
        var extended = PostgresProcessDurableStorePaging.Page(Document(0), options);
        var retained = original.Pages.Select(page => page.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var reused = extended.Pages.Where(page => retained.Contains(page.Fingerprint)).Sum(page => page.Content.Length);
        Assert.True(reused > extended.AggregateBytes / 2);
        Assert.All(extended.Pages, page => Assert.InRange(page.Content.Length, 1, options.MaximumPageBytes));

        // Existing manifests describe their actual cuts. A reader must never re-split to verify them.
        var fixedSize = new PostgresProcessDurableStoreOptions("authority/receipt-pages",
            minimumPageBytes: 65536, targetPageBytes: 65536, maximumPageBytes: 65536);
        var legacy = PostgresProcessDurableStorePaging.Page(Document(0), fixedSize);
        Assert.NotEqual(extended.Manifest, legacy.Manifest);
        Assert.Equal(extended.AggregateFingerprint, legacy.AggregateFingerprint);
        var pages = legacy.Pages.DistinctBy(page => page.Fingerprint)
            .ToDictionary(page => page.Fingerprint, page => page.Content, StringComparer.Ordinal);
        var restored = new PostgresProcessDurableStorePaging(checkpoint.ContinuationIdentity.ProcessInstanceId).Reconstruct(
            legacy.AggregateFingerprint, legacy.AggregateBytes, legacy.Manifest, pages, options);
        Assert.Equal(Document(0).LocalMutationReceipts.ToArray(), restored.LocalMutationReceipts.ToArray());
    }

    [Fact]
    public void Paging_ReconstructsExactHistoryAcrossRevisionChangesAndInsertions()
    {
        var checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;
        var paging = new PostgresProcessDurableStorePaging(checkpoint.ContinuationIdentity.ProcessInstanceId);
        var options = new PostgresProcessDurableStoreOptions("authority/history");
        var first = Receipt("commit/b");
        var last = Receipt("commit/d");
        var middle = Receipt("commit/c");
        Check("2", first, last);
        Check("3", first, last);
        Check("4", first, middle, last);
        Check("5", Receipt("commit/a"), first, middle, last);
        Check("6", Receipt("commit/a"), first, middle, last, Receipt("commit/e"));
        // Same identity, different snapshot. Reading a different root must never
        // substitute an old receipt based on its id or the aggregate revision.
        Check("6", Receipt("commit/a"), Receipt("commit/b", "2"), middle, last, Receipt("commit/e"));
        Check("2", first, last);
        Check("7", first, middle, last, Receipt("commit/e"));

        ProcessDurableCommitReceiptDocument Receipt(string id, string revision = "1") =>
            new(new(id), null, new(checkpoint, new(revision), null, []));

        void Check(string revision, params ProcessDurableCommitReceiptDocument[] history)
        {
            var document = new ProcessDurableAggregateDocument(checkpoint, new(revision), null, 0, [], [], [.. history]);
            var root = PostgresProcessDurableStorePaging.Page(document, options);
            var pages = root.Pages.DistinctBy(page => page.Fingerprint)
                .ToDictionary(page => page.Fingerprint, page => page.Content, StringComparer.Ordinal);
            var actual = paging.Reconstruct(root.AggregateFingerprint, root.AggregateBytes, root.Manifest, pages, options);
            Assert.Equal(Serialize(document), Serialize(actual));
        }

        static string Serialize(ProcessDurableAggregateDocument document) =>
            ProcessDurableStoreJsonSerializer.Serialize(new(ProcessDurableStoreDocument.CurrentSchemaVersion, [document]));
    }

    [Fact]
    public void Paging_RejectsNoncanonicalOrUnorderedHistoryEvenWithValidPageHashes()
    {
        var checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;
        var snapshot = new ProcessDurableStoreSnapshot(checkpoint, ProcessStorageRevision.Initial, null, []);
        var paging = new PostgresProcessDurableStorePaging(checkpoint.ContinuationIdentity.ProcessInstanceId);
        var options = new PostgresProcessDurableStoreOptions("authority/verify",
            minimumPageBytes: 1024, targetPageBytes: 65536, maximumPageBytes: 1024 * 1024);
        var document = new ProcessDurableAggregateDocument(checkpoint, new("2"), null, 0, [], [],
            [new(new("commit/b"), null, snapshot), new(new("commit/d"), null, snapshot)]);
        var root = PostgresProcessDurableStorePaging.Page(document, options);
        var json = Encoding.UTF8.GetString(root.Pages.SelectMany(page => page.Content).ToArray());
        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        var receipt = parsed.RootElement.GetProperty("commitReceipts")[0].GetRawText();
        Assert.Contains(receipt + ",", json);
        Read(json);
        Assert.Throws<InvalidDataException>(() => Read(json.Replace(receipt + ",", receipt + ", ")));
        Assert.Throws<InvalidDataException>(() => Read(json.Replace(receipt, " " + receipt)));
        Assert.Throws<InvalidDataException>(() => Read(json.Replace(receipt, receipt + " ")));
        Assert.Throws<InvalidDataException>(() => Read(json + " "));
        Assert.Throws<InvalidDataException>(() => Read(json.Replace(receipt, receipt + ",{")));
        Assert.Throws<ArgumentException>(() => Read(json.Replace(receipt, receipt + "," + receipt)));
        var earlier = receipt.Replace("commit/b", "commit/a");
        Assert.NotEqual(receipt, earlier);
        Assert.Throws<ArgumentException>(() => Read(json.Replace(receipt, receipt + "," + earlier)));
        Assert.Equal(2, Read(json).CommitReceipts.Length);

        ProcessDurableAggregateDocument Read(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            var fingerprint = PostgresProcessDurableStorePaging.Fingerprint(bytes);
            return paging.Reconstruct(fingerprint, bytes.Length, fingerprint,
                new Dictionary<string, System.Collections.Immutable.ImmutableArray<byte>> { [fingerprint] = [.. bytes] }, options);
        }
    }

    [Fact]
    public void Paging_EnforcesTheOptionalAggregateReconstructionBound()
    {
        var fixture = ProcessDurabilityTestFixture.Create(
            definitionId: "process/postgres-durable-store/aggregate-bound",
            semanticVariant: "postgres-aggregate-bound");
        var aggregate = new ProcessDurableAggregateDocument(
            checkpoint: fixture.Checkpoint,
            revision: ProcessStorageRevision.Initial,
            workerLease: null,
            latestWorkerFence: 0,
            localState: [],
            localMutationReceipts: [],
            commitReceipts: []);
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-aggregate-bound",
            minimumPageBytes: 1,
            targetPageBytes: 1,
            maximumPageBytes: 1,
            maximumAggregateBytes: 1);

        Assert.Throws<InvalidOperationException>(() =>
            PostgresProcessDurableStorePaging.Page(aggregate, options));
    }

    [Fact]
    public void ExceptionClassifier_PreservesAmbiguousProviderFailuresAndRejectsLocalFailures()
    {
        var classifier = PostgresProcessStoreMutationExceptionClassifier.Instance;

        Assert.Equal(
            ProcessStoreMutationExceptionClassification.Ambiguous,
            classifier.Classify(new NpgsqlException("provider boundary")));
        Assert.Equal(
            ProcessStoreMutationExceptionClassification.Ambiguous,
            classifier.Classify(new OperationCanceledException("provider-local cancellation")));
        Assert.Equal(
            ProcessStoreMutationExceptionClassification.NotAmbiguous,
            classifier.Classify(new InvalidOperationException("local validation")));
    }

    [Fact]
    public async Task Capabilities_DeclareAtomicDurableProcessGuaranteesAndConfiguredLimit()
    {
        await using var dataSource = NpgsqlDataSource.Create(
            "Host=localhost;Database=unused;Username=unused;Password=unused");
        var store = new PostgresProcessDurableStore(
            dataSource,
            new(
                authorityId: "authority/process-tests",
                maximumAggregateBytes: 1024));

        Assert.True(store.Capabilities.SupportsAtomicAggregateCommit);
        Assert.True(store.Capabilities.SupportsCompareAndSwap);
        Assert.True(store.Capabilities.SupportsWorkerFencing);
        Assert.Equal(1024, store.Capabilities.MaxCommitBytes);
    }

    [Theory]
    [InlineData("", "processes")]
    [InlineData("schema", "")]
    [InlineData("schema", "bad\0table")]
    public void Options_ReuseSharedPostgresIdentifierValidation(string schema, string table)
    {
        Assert.Throws<ArgumentException>(() => new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-tests",
            schema: schema,
            table: table));
    }

    [Fact]
    public void Options_ExposeExplicitPagingPolicyAndQualifiedTables()
    {
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-tests",
            minimumPageBytes: 512,
            targetPageBytes: 1024,
            maximumPageBytes: 2048,
            maximumAggregateBytes: 4096);

        Assert.Equal(512, options.MinimumPageBytes);
        Assert.Equal(1024, options.TargetPageBytes);
        Assert.Equal(2048, options.MaximumPageBytes);
        Assert.Equal(4096, options.MaximumAggregateBytes);
        Assert.Equal("\"cohesive\".\"process_durable_stores\"", options.QualifiedTable);
        Assert.Equal("\"cohesive\".\"process_durable_stores_instances\"", options.QualifiedInstanceTable);
        Assert.Equal("\"cohesive\".\"process_durable_stores_pages\"", options.QualifiedPageTable);
    }

    [Fact]
    public void Options_QuoteEverySharedPostgresIdentifierCharacter()
    {
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-tests",
            schema: "process-schema",
            table: "process\"stores");

        Assert.Equal("\"process-schema\".\"process\"\"stores\"", options.QualifiedTable);
        Assert.Equal("\"process-schema\"", options.QualifiedSchema);
    }

    [Fact]
    public void Options_RejectInvalidContentDefinedPagingPolicy()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-tests",
            minimumPageBytes: 0));
        Assert.Throws<ArgumentException>(() => new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-tests",
            minimumPageBytes: 512,
            targetPageBytes: 768,
            maximumPageBytes: 1024));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-tests",
            minimumPageBytes: 512,
            targetPageBytes: 1024,
            maximumPageBytes: 768));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-tests",
            maximumAggregateBytes: 0));
    }

    [PostgresFact]
    public async Task LocalPostgres_RepeatedLoadsRepairDiscoveryAndRejectChangedPageBytes()
    {
        var connectionString = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException("Missing PostgreSQL connection string.");
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: "authority/process-load",
            schema: $"process_load_{Guid.NewGuid():N}");
        var fixture = ProcessDurabilityTestFixture.Create(
            definitionId: "process/postgres-durable-store/load",
            semanticVariant: "postgres-load");
        var context = OperationContext.Create();
        var instanceId = fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId;
        var store = new PostgresProcessDurableStore(dataSource, options);
        try
        {
            await store.EnsureCreatedAsync(context);
            await store.InitializeAsync(context, new("commit/postgres-load"), fixture.Checkpoint);
            Assert.NotNull(await store.LoadAsync(context, instanceId));
            await using var revision = dataSource.CreateCommand(
                $"SELECT physical_revision FROM {options.QualifiedInstanceTable} WHERE NOT is_terminal");
            var initial = Assert.IsType<long>(await revision.ExecuteScalarAsync());
            Assert.NotNull(await store.LoadAsync(context, instanceId));
            Assert.Equal(initial, await revision.ExecuteScalarAsync());

            await using var damage = dataSource.CreateCommand(
                $"UPDATE {options.QualifiedInstanceTable} SET is_terminal = TRUE");
            Assert.Equal(1, await damage.ExecuteNonQueryAsync());
            Assert.NotNull(await store.LoadAsync(context, instanceId));
            Assert.Equal(initial + 1, await revision.ExecuteScalarAsync());

            await using var corrupt = dataSource.CreateCommand(
                $"UPDATE {options.QualifiedPageTable} SET content = set_byte(content, 0, get_byte(content, 0) # 1)");
            Assert.True(await corrupt.ExecuteNonQueryAsync() > 0);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadAsync(context, instanceId));
        }
        finally
        {
            await using var cleanup = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {options.QualifiedSchema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task LocalPostgres_SerializesConcurrentSameInstanceCompareAndSwap()
    {
        var connectionString = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The PostgreSQL integration-test connection string disappeared after test discovery.");
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var schema = $"process_concurrency_{Guid.NewGuid():N}";
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: $"authority/process-concurrency/{Guid.NewGuid():N}",
            schema: schema);
        var fixture = ProcessDurabilityTestFixture.Create(
            definitionId: "process/postgres-durable-store/concurrency",
            semanticVariant: "postgres-concurrency");
        var context = OperationContext.Create();

        try
        {
            var bootstrap = new PostgresProcessDurableStore(
                dataSource: dataSource,
                options: options);
            await bootstrap.EnsureCreatedAsync(context);
            ProcessCommitId commitId = new("commit/postgres-process-concurrency");
            var stores = Enumerable.Range(0, 12)
                .Select(_ => new PostgresProcessDurableStore(
                    dataSource: dataSource,
                    options: options))
                .ToArray();

            var results = await Task.WhenAll(stores.Select(store => store.InitializeAsync(
                context: context,
                commitId: commitId,
                checkpoint: fixture.Checkpoint)));

            Assert.Contains(results, static result => result.Disposition == ProcessStoreMutationDisposition.Applied);
            Assert.All(results, static result => Assert.Contains(
                result.Disposition,
                new[] { ProcessStoreMutationDisposition.Applied, ProcessStoreMutationDisposition.Replayed }));
        }
        finally
        {
            await using var cleanup = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task LocalPostgres_RollbackPreservesReceiptsAndOnlyARealMutationUpgradesPages()
    {
        await using var source = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        var options = new PostgresProcessDurableStoreOptions("rollback", schema: $"rollback_{Guid.NewGuid():N}");
        var checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;
        var id = checkpoint.ContinuationIdentity.ProcessInstanceId;
        var context = OperationContext.Create();
        var store = new PostgresProcessDurableStore(source, options);
        try
        {
            await store.EnsureCreatedAsync(context);
            Assert.Null(await store.RewriteInPreviousFormatAsync(context, id));
            var start = await store.InitializeAsync(context, new("start"), checkpoint);
            var original = await ReadStorageAsync(source, options);
            var limited = new PostgresProcessDurableStore(source, new(options.AuthorityId,
                schema: options.Schema, maximumAggregateBytes: original.AggregateBytes));
            Assert.Equal(start.Snapshot!.Revision, (await limited.LoadAsync(context, id))!.Revision);
            var oversize = await Assert.ThrowsAsync<InvalidOperationException>(() => limited.RewriteInPreviousFormatAsync(context, id));
            Assert.Contains("configured reconstruction maximum", oversize.Message);
            Assert.Equal(original, await ReadStorageAsync(source, options));
            var first = await store.RewriteInPreviousFormatAsync(context, id);
            Assert.Equal(start.Snapshot!.Revision, first!.Revision);
            var inline = await Root();
            Assert.Equal(PostgresProcessDurableStorePaging.PreviousFormat, inline.Format);
            store = new(source, options);
            await store.EnsureCreatedAsync(context);
            await store.RewriteInPreviousFormatAsync(context, id);
            Assert.Equal(ProcessStoreMutationDisposition.Replayed,
                (await store.InitializeAsync(context, new("start"), checkpoint)).Disposition);
            Assert.Equal(inline, await Root());
            var leased = await store.AcquireWorkerAsync(context, id, first.Revision, "owner",
                TimeSpan.FromMinutes(10), DateTimeOffset.UtcNow);
            Assert.Equal(ProcessStoreMutationDisposition.Applied, leased.Disposition);
            Assert.Equal(PostgresProcessDurableStorePaging.Format, (await Root()).Format);
            await store.RewriteInPreviousFormatAsync(context, id);
            var restarted = new PostgresProcessDurableStore(source, options);
            Assert.Equal(first.Revision, (await restarted.InitializeAsync(context, new("start"), checkpoint)).Snapshot!.Revision);
            var latest = await restarted.LoadAsync(context, id);
            Assert.Equal(leased.Snapshot!.Revision, latest!.Revision);
            Assert.Equal(leased.Snapshot.WorkerLease, latest.WorkerLease);
            Assert.Equal(PostgresProcessDurableStorePaging.PreviousFormat, (await Root()).Format);
        }
        finally
        {
            await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {options.QualifiedSchema} CASCADE");
            await drop.ExecuteNonQueryAsync();
        }

        async Task<(string Format, long Revision)> Root()
        {
            await using var command = source.CreateCommand($"SELECT storage_format, physical_revision FROM {options.QualifiedInstanceTable}");
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetString(0), reader.GetInt64(1));
        }
    }

    [PostgresFact]
    public Task LocalPostgres_MigratesLegacyDocumentIntoExactInstancePages() =>
        VerifyDocumentMigrationAsync(inline: false);

    [PostgresFact]
    public Task LocalPostgres_MigratesInlineDocumentAndResumesAfterProgress() =>
        VerifyDocumentMigrationAsync(inline: true);

    static async Task VerifyDocumentMigrationAsync(bool inline)
    {
        var connectionString = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The PostgreSQL integration-test connection string disappeared after test discovery.");
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var schema = $"process_migration_{Guid.NewGuid():N}";
        var authorityId = $"authority/process-migration/{Guid.NewGuid():N}";
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: authorityId,
            schema: schema,
            minimumPageBytes: 256,
            targetPageBytes: 512,
            maximumPageBytes: 1024);
        var fixture = ProcessDurabilityTestFixture.Create(
            definitionId: "process/postgres-durable-store/migration",
            semanticVariant: "postgres-migration");
        var context = OperationContext.Create();
        var legacy = new InMemoryProcessDurableStore();
        ProcessCommitId initializationId = new("commit/postgres-process-migration");
        var initialized = await legacy.InitializeAsync(context, initializationId, fixture.Checkpoint);
        var acquired = await legacy.AcquireWorkerAsync(
            context: context,
            instanceId: fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId,
            expectedRevision: initialized.Snapshot!.Revision,
            owner: "worker/legacy",
            leaseDuration: TimeSpan.FromMinutes(5),
            observedAtUtc: DateTimeOffset.UtcNow);
        var legacyJson = inline ? ProcessDurableStoreJsonSerializer.SerializeV2(legacy.CaptureDocument())
            : ProcessDurableStoreJsonSerializer.Serialize(legacy.CaptureDocument());
        var legacyFingerprint = Fingerprint(legacyJson);

        try
        {
            await using (var create = dataSource.CreateCommand($$"""
                CREATE SCHEMA {{options.QualifiedSchema}};
                CREATE TABLE {{options.QualifiedTable}} (
                    authority_id text PRIMARY KEY,
                    revision bigint NOT NULL CHECK (revision > 0),
                    document jsonb NOT NULL,
                    document_fingerprint text NOT NULL,
                    updated_at timestamptz NOT NULL
                );
                """))
            {
                await create.ExecuteNonQueryAsync();
            }
            await using (var insert = dataSource.CreateCommand($$"""
                INSERT INTO {{options.QualifiedTable}}
                    (authority_id, revision, document, document_fingerprint, updated_at)
                VALUES (@authority_id, 2, @document, @fingerprint, clock_timestamp());
                """))
            {
                insert.Parameters.AddWithValue("authority_id", authorityId);
                insert.Parameters.AddWithValue("document", NpgsqlDbType.Jsonb, legacyJson);
                insert.Parameters.AddWithValue("fingerprint", legacyFingerprint);
                await insert.ExecuteNonQueryAsync();
            }

            var normalized = new PostgresProcessDurableStore(dataSource, options);
            await normalized.EnsureCreatedAsync(context);
            var loaded = await normalized.LoadAsync(
                context,
                fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId);
            var replayed = await normalized.InitializeAsync(context, initializationId, fixture.Checkpoint);
            var physical = await ReadStorageAsync(dataSource, options);

            Assert.NotNull(loaded);
            Assert.Equal(acquired.Snapshot!.Revision, loaded.Revision);
            Assert.Equal(acquired.Snapshot.WorkerLease, loaded.WorkerLease);
            Assert.Equal(
                ProcessDurableCheckpointJsonSerializer.Serialize(acquired.Snapshot.Checkpoint),
                ProcessDurableCheckpointJsonSerializer.Serialize(loaded.Checkpoint));
            Assert.Equal(ProcessStoreMutationDisposition.Replayed, replayed.Disposition);
            Assert.Equal(ProcessStorageRevision.Initial, replayed.Snapshot!.Revision);
            Assert.Equal(1, physical.InstanceCount);
            Assert.True(physical.PageCount > 1);
            Assert.Equal(legacyJson, await ReadLegacyDocumentAsync(dataSource, options));

            var id = fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId;
            var progressed = await normalized.RenewWorkerAsync(context, id, "worker/legacy", loaded.WorkerLease!.Fence,
                TimeSpan.FromMinutes(10), DateTimeOffset.UtcNow);
            Assert.Equal(ProcessStoreMutationDisposition.Applied, progressed.Disposition);
            var restarted = new PostgresProcessDurableStore(dataSource, options);
            await restarted.EnsureCreatedAsync(context);
            Assert.Equal(progressed.Snapshot!.Revision, (await restarted.LoadAsync(context, id))!.Revision);
            Assert.Equal(legacyJson, await ReadLegacyDocumentAsync(dataSource, options));
            await using var corrupt = dataSource.CreateCommand(
                $"UPDATE {options.QualifiedTable} SET imported_fingerprint = 'different'");
            await corrupt.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<InvalidDataException>(() => restarted.EnsureCreatedAsync(context));
            Assert.Equal(progressed.Snapshot.Revision, (await restarted.LoadAsync(context, id))!.Revision);
            await using var remove = dataSource.CreateCommand($$"""
                UPDATE {{options.QualifiedTable}} SET imported_fingerprint = document_fingerprint;
                DELETE FROM {{options.QualifiedInstanceTable}};
                """);
            await remove.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<InvalidDataException>(() => restarted.EnsureCreatedAsync(context));
            Assert.Null(await restarted.LoadAsync(context, id));
        }
        finally
        {
            await using var cleanup = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task LocalPostgres_PageCompressionIsScopedToCreationAndPreservesExistingPolicy()
    {
        var dsn = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException("Missing PostgreSQL connection string.");
        await using var source = NpgsqlDataSource.Create(dsn);
        var schema = $"compression_{Guid.NewGuid():N}";
        var fresh = new PostgresProcessDurableStoreOptions("authority/one", schema);
        var inherited = new PostgresProcessDurableStoreOptions("authority/two", schema, "inherited")
            { PreferLz4PageCompression = false };
        var context = OperationContext.Create();
        try
        {
            await new PostgresProcessDurableStore(source, fresh).EnsureCreatedAsync(context);
            await new PostgresProcessDurableStore(source, inherited).EnsureCreatedAsync(context);
            var original = await CompressionAsync(inherited);
            Assert.Equal(string.Empty, original);
            await new PostgresProcessDurableStore(source, inherited with { PreferLz4PageCompression = true })
                .EnsureCreatedAsync(context);
            Assert.Equal(original, await CompressionAsync(inherited));

            await using var support = source.CreateCommand("""
                SELECT enumvals FROM pg_catalog.pg_settings WHERE name = 'default_toast_compression'
                """);
            var methods = await support.ExecuteScalarAsync() as string[];
            Assert.Equal(methods?.Contains("lz4") == true ? "l" : string.Empty, await CompressionAsync(fresh));
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {fresh.QualifiedSchema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }

        async Task<string> CompressionAsync(PostgresProcessDurableStoreOptions options)
        {
            await using var command = source.CreateCommand("""
                SELECT coalesce(to_jsonb(a)->>'attcompression', '')
                FROM pg_catalog.pg_attribute a WHERE attrelid = $1::regclass AND attname = 'content'
                """);
            command.Parameters.AddWithValue(options.QualifiedPageTable);
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }
    }

    [PostgresFact]
    public async Task LocalPostgres_LatePageOrRootFailureRollsBackAllPagesAndAllowsExactReplay()
    {
        var connectionString = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException("Missing PostgreSQL connection string.");
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: "authority/page-rollback", schema: $"page_rollback_{Guid.NewGuid():N}",
            minimumPageBytes: 64, targetPageBytes: 64, maximumPageBytes: 64);
        var checkpoint = ProcessDurabilityTestFixture.Create().Checkpoint;
        ProcessCommitId id = new("commit/page-rollback");
        var context = OperationContext.Create();
        var store = new PostgresProcessDurableStore(dataSource, options);
        try
        {
            await store.EnsureCreatedAsync(context);
            // The sequence survives rollback and proves that the failure came after earlier inserts.
            await using var failPage = dataSource.CreateCommand($$"""
                CREATE SEQUENCE {{options.QualifiedSchema}}.attempt;
                ALTER TABLE {{options.QualifiedPageTable}} ADD CONSTRAINT stop_page
                    CHECK (nextval('{{options.QualifiedSchema}}.attempt') <= 17);
                """);
            await failPage.ExecuteNonQueryAsync();
            await AssertRejectedAsync("stop_page");

            await using var failRoot = dataSource.CreateCommand($$"""
                ALTER TABLE {{options.QualifiedPageTable}} DROP CONSTRAINT stop_page;
                ALTER TABLE {{options.QualifiedInstanceTable}} ADD CONSTRAINT stop_root CHECK (false);
                """);
            await failRoot.ExecuteNonQueryAsync();
            await AssertRejectedAsync("stop_root");

            await using var restore = dataSource.CreateCommand(
                $"ALTER TABLE {options.QualifiedInstanceTable} DROP CONSTRAINT stop_root");
            await restore.ExecuteNonQueryAsync();
            var applied = await store.InitializeAsync(context, id, checkpoint);
            Assert.Equal(ProcessStoreMutationDisposition.Applied, applied.Disposition);
            var stored = await ReadStorageAsync(dataSource, options);
            Assert.True(stored.PageCount > 17);
            var restarted = new PostgresProcessDurableStore(dataSource, options);
            var replay = await restarted.InitializeAsync(context, id, checkpoint);
            Assert.Equal(ProcessStoreMutationDisposition.Replayed, replay.Disposition);
            Assert.Equal(ProcessDurableCheckpointJsonSerializer.Serialize(checkpoint),
                ProcessDurableCheckpointJsonSerializer.Serialize(replay.Snapshot!.Checkpoint));
            Assert.Equal(stored, await ReadStorageAsync(dataSource, options));
        }
        finally
        {
            await using var cleanup = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS {options.QualifiedSchema} CASCADE");
            await cleanup.ExecuteNonQueryAsync();
        }

        async Task AssertRejectedAsync(string constraint)
        {
            var failure = await Assert.ThrowsAsync<PostgresException>(() => store.InitializeAsync(context, id, checkpoint));
            Assert.Equal(constraint, failure.ConstraintName);
            var storage = await ReadStorageAsync(dataSource, options);
            Assert.Equal(0, storage.PageCount);
            Assert.Equal(0, storage.InstanceCount);
        }
    }

    [PostgresFact]
    public async Task LocalPostgres_RewritesOnlyNewBoundedPagesForLeaseMutation()
    {
        var connectionString = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The PostgreSQL integration-test connection string disappeared after test discovery.");
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var schema = $"process_paging_{Guid.NewGuid():N}";
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: $"authority/process-paging/{Guid.NewGuid():N}",
            schema: schema,
            minimumPageBytes: 256,
            targetPageBytes: 512,
            maximumPageBytes: 1024);
        var fixture = ProcessDurabilityTestFixture.Create(
            definitionId: "process/postgres-durable-store/page-reuse",
            semanticVariant: "postgres-page-reuse");
        var context = OperationContext.Create();

        try
        {
            var store = new PostgresProcessDurableStore(dataSource, options);
            await store.EnsureCreatedAsync(context);
            var initialized = await store.InitializeAsync(
                context: context,
                commitId: new("commit/postgres-process-page-reuse"),
                checkpoint: fixture.Checkpoint);
            var before = await ReadStorageAsync(dataSource, options);
            _ = await store.AcquireWorkerAsync(
                context: context,
                instanceId: fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId,
                expectedRevision: initialized.Snapshot!.Revision,
                owner: "worker/page-reuse",
                leaseDuration: TimeSpan.FromMinutes(5),
                observedAtUtc: fixture.Checkpoint.UpdatedAtUtc.AddMinutes(1));
            var after = await ReadStorageAsync(dataSource, options);
            var writtenPageBytes = after.UniquePageBytes - before.UniquePageBytes;

            Assert.True(writtenPageBytes > 0);
            Assert.True(writtenPageBytes < after.AggregateBytes);
            Assert.True(after.PageCount > before.PageCount);
            Assert.InRange(after.MaximumPageBytes, 1, options.MaximumPageBytes);
        }
        finally
        {
            await using var cleanup = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task LocalPostgres_RetainsProcessSnapshotAndReplayEvidenceAcrossAdapterReconstruction()
    {
        var connectionString = Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")
            ?? throw new InvalidOperationException(
                "The PostgreSQL integration-test connection string disappeared after test discovery.");
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        var schema = $"ari403_{Guid.NewGuid():N}";
        var authorityId = $"authority/process-restart/{Guid.NewGuid():N}";
        var options = new PostgresProcessDurableStoreOptions(
            authorityId: authorityId,
            schema: schema);
        var fixture = ProcessDurabilityTestFixture.Create(
            definitionId: "process/postgres-durable-store/restart",
            semanticVariant: "postgres-restart");
        var context = OperationContext.Create();

        try
        {
            var firstHostStore = new PostgresProcessDurableStore(dataSource, options);
            await firstHostStore.EnsureCreatedAsync(context);
            ProcessCommitId initializationId = new("commit/postgres-process-restart");
            var initialized = await firstHostStore.InitializeAsync(
                context,
                initializationId,
                fixture.Checkpoint);
            var acquired = await firstHostStore.AcquireWorkerAsync(
                context,
                fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId,
                initialized.Snapshot!.Revision,
                owner: "worker/first-host",
                leaseDuration: TimeSpan.FromMinutes(5),
                observedAtUtc: fixture.Checkpoint.UpdatedAtUtc.AddMinutes(1));

            var restartedHostStore = new PostgresProcessDurableStore(dataSource, options);
            var loaded = await restartedHostStore.LoadAsync(
                context,
                fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId);
            var replayed = await restartedHostStore.InitializeAsync(
                context,
                initializationId,
                fixture.Checkpoint);

            Assert.NotNull(loaded);
            Assert.Equal(acquired.Snapshot!.Revision, loaded.Revision);
            Assert.Equal(acquired.Snapshot.WorkerLease, loaded.WorkerLease);
            Assert.Equal(ProcessStoreMutationDisposition.Replayed, replayed.Disposition);
            Assert.Equal(ProcessStorageRevision.Initial, replayed.Snapshot!.Revision);

            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restartedHostStore.LoadAsync(
                context: context.WithCancellationToken(cancellation.Token),
                instanceId: fixture.Checkpoint.ContinuationIdentity.ProcessInstanceId));
        }
        finally
        {
            await using var cleanup = dataSource.CreateCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    internal sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(
                    Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")))
            {
                Skip = "Set COHESIVE_POSTGRES_TEST_CONNECTION_STRING or run the materialization harness.";
            }
        }
    }

    static async Task<StorageMeasurement> ReadStorageAsync(
        NpgsqlDataSource dataSource,
        PostgresProcessDurableStoreOptions options)
    {
        await using var command = dataSource.CreateCommand($$"""
            SELECT
                (SELECT count(*) FROM {{options.QualifiedInstanceTable}} WHERE authority_id = @authority_id),
                (SELECT count(*) FROM {{options.QualifiedPageTable}} WHERE authority_id = @authority_id),
                COALESCE((SELECT sum(content_bytes) FROM {{options.QualifiedPageTable}} WHERE authority_id = @authority_id), 0),
                COALESCE((SELECT max(content_bytes) FROM {{options.QualifiedPageTable}} WHERE authority_id = @authority_id), 0),
                COALESCE((SELECT max(aggregate_bytes) FROM {{options.QualifiedInstanceTable}} WHERE authority_id = @authority_id), 0);
            """);
        command.Parameters.AddWithValue("authority_id", options.AuthorityId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new(
            InstanceCount: reader.GetInt64(0),
            PageCount: reader.GetInt64(1),
            UniquePageBytes: reader.GetInt64(2),
            MaximumPageBytes: reader.GetInt32(3),
            AggregateBytes: reader.GetInt64(4));
    }

    static async Task<string> ReadLegacyDocumentAsync(
        NpgsqlDataSource dataSource,
        PostgresProcessDurableStoreOptions options)
    {
        await using var command = dataSource.CreateCommand($$"""
            SELECT document::text
            FROM {{options.QualifiedTable}}
            WHERE authority_id = @authority_id;
            """);
        command.Parameters.AddWithValue("authority_id", options.AuthorityId);
        var json = (string?)await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("The legacy Process durable-store document disappeared.");
        var document = ProcessDurableStoreJsonSerializer.Deserialize(json, out var inline);
        return inline ? ProcessDurableStoreJsonSerializer.SerializeV2(document)
            : ProcessDurableStoreJsonSerializer.Serialize(document);
    }

    static string Fingerprint(string document) =>
        $"sha256-v1:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(document)))}";

    sealed record StorageMeasurement(
        long InstanceCount,
        long PageCount,
        long UniquePageBytes,
        int MaximumPageBytes,
        long AggregateBytes);
}
