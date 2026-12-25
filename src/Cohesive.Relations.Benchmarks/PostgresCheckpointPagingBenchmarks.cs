using System.Collections.Immutable;
using BenchmarkDotNet.Attributes;
using Cohesive.Adapters.Postgres;
using Cohesive.Execution;
using Cohesive.Storage.Processes;

namespace Cohesive.Relations.Benchmarks;

/// <summary>Paging work on an unchanged durable aggregate with already fetched PostgreSQL pages.</summary>
[MemoryDiagnoser]
public class PostgresCheckpointPagingBenchmarks
{
    readonly PostgresProcessDurableStoreOptions options = new("benchmark/postgres-paging");
    ProcessInstanceId instanceId;
    PostgresProcessDurableStorePaging paging = null!;
    PostgresProcessDurablePagedAggregate root = null!;
    Dictionary<string, ImmutableArray<byte>> pages = null!;

    /// <summary>Builds canonical pages from a collection checkpoint and primes the reusable decoder.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var fixture = new ObservationCheckpointBenchmarks { Workload = "collection" };
        fixture.Setup();
        var document = new ProcessDurableAggregateDocument(
            fixture.DecodeAndAdmit(), ProcessStorageRevision.Initial, null, 0, [], [], []);
        instanceId = document.InstanceId;
        paging = new(instanceId);
        root = PostgresProcessDurableStorePaging.Page(document, options);
        pages = root.Pages.GroupBy(page => page.Fingerprint, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Content, StringComparer.Ordinal);
        _ = VerifiedRead();
    }

    /// <summary>Models the former cold decode and unconditional replacement paging on a load.</summary>
    [Benchmark(Baseline = true)]
    public ProcessDurableAggregateDocument DecodeAndRepage()
    {
        var document = Read(new PostgresProcessDurableStorePaging(instanceId));
        _ = PostgresProcessDurableStorePaging.Page(document, options);
        return document;
    }

    /// <summary>Checks every page and the complete aggregate on each unchanged read.</summary>
    [Benchmark]
    public ProcessDurableAggregateDocument VerifiedRead() => Read(paging);

    ProcessDurableAggregateDocument Read(PostgresProcessDurableStorePaging decoder) =>
        decoder.Reconstruct(root.AggregateFingerprint, root.AggregateBytes, root.Manifest, pages, options);
}

/// <summary>Read adjacent revisions with the same immutable receipt history from already fetched pages.</summary>
[MemoryDiagnoser]
public class PostgresCheckpointHistoryBenchmarks
{
    readonly PostgresProcessDurableStoreOptions options = new("benchmark/postgres-history");
    ProcessInstanceId instanceId;
    PostgresProcessDurableStorePaging paging = null!;
    readonly Dictionary<string, ImmutableArray<byte>> pages = new(StringComparer.Ordinal);
    PostgresProcessDurablePagedAggregate[] roots = null!;
    int index;

    /// <summary>Retained snapshots in addition to the current checkpoint.</summary>
    [Params(0, 8, 20)]
    public int Receipts { get; set; }

    /// <summary>Vary only the revision so no read can use whole-document equality.</summary>
    [GlobalSetup]
    public void Setup()
    {
        var fixture = new ObservationCheckpointBenchmarks { Workload = "nested" };
        fixture.Setup();
        var checkpoint = fixture.DecodeAndAdmit();
        instanceId = checkpoint.ContinuationIdentity.ProcessInstanceId;
        paging = new(instanceId);
        var snapshot = new ProcessDurableStoreSnapshot(checkpoint, ProcessStorageRevision.Initial, null, []);
        ImmutableArray<ProcessDurableCommitReceiptDocument> receipts = [.. Enumerable.Range(0, Receipts)
            .Select(i => new ProcessDurableCommitReceiptDocument(new($"commit/{i:D4}"), null, snapshot))];
        roots = [Create(new("2")), Create(new("3"))];
        foreach (var root in roots)
            foreach (var page in root.Pages)
                pages.TryAdd(page.Fingerprint, page.Content);
        for (var i = 0; i < 4; i++)
        {
            var decoded = AdjacentRevision();
            var encoded = PostgresProcessDurableStorePaging.Page(decoded, options);
            if (encoded.AggregateFingerprint != roots[index].AggregateFingerprint || decoded.CommitReceipts.Length != Receipts)
                throw new InvalidOperationException("The reconstructed aggregate changed.");
        }

        PostgresProcessDurablePagedAggregate Create(ProcessStorageRevision revision) =>
            PostgresProcessDurableStorePaging.Page(new(checkpoint, revision, null, 0, [], [], receipts), options);
    }

    /// <summary>Fresh store with no verified predecessor.</summary>
    [Benchmark(Baseline = true)]
    public ProcessDurableAggregateDocument Cold() => Read(new(instanceId));

    /// <summary>Same store reading alternating roots with their complete evidence.</summary>
    [Benchmark]
    public ProcessDurableAggregateDocument AdjacentRevision() => Read(paging);

    ProcessDurableAggregateDocument Read(PostgresProcessDurableStorePaging decoder)
    {
        index ^= 1;
        var root = roots[index];
        return decoder.Reconstruct(root.AggregateFingerprint, root.AggregateBytes, root.Manifest, pages, options);
    }
}
