using System.Collections.Immutable;
using BenchmarkDotNet.Attributes;
using Cohesive.Adapters.Postgres;
using Cohesive.Storage.Processes;

namespace Cohesive.Relations.Benchmarks;

/// <summary>Paging work on an unchanged durable aggregate with already fetched PostgreSQL pages.</summary>
[MemoryDiagnoser]
public class PostgresCheckpointPagingBenchmarks
{
    readonly PostgresProcessDurableStoreOptions options = new("benchmark/postgres-paging");
    readonly PostgresProcessDurableStorePaging paging = new();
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
        root = PostgresProcessDurableStorePaging.Page(document, options);
        pages = root.Pages.GroupBy(page => page.Fingerprint, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Content, StringComparer.Ordinal);
        _ = VerifiedRead();
    }

    /// <summary>Models the former cold decode and unconditional replacement paging on a load.</summary>
    [Benchmark(Baseline = true)]
    public ProcessDurableAggregateDocument DecodeAndRepage()
    {
        var document = Read(new PostgresProcessDurableStorePaging());
        _ = PostgresProcessDurableStorePaging.Page(document, options);
        return document;
    }

    /// <summary>Checks every page and the complete aggregate on each unchanged read.</summary>
    [Benchmark]
    public ProcessDurableAggregateDocument VerifiedRead() => Read(paging);

    ProcessDurableAggregateDocument Read(PostgresProcessDurableStorePaging decoder) =>
        decoder.Reconstruct(root.AggregateFingerprint, root.AggregateBytes, root.Manifest, pages, options);
}
