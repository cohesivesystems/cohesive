using Cohesive.Adapters.Postgres.Integrations;
using Cohesive.Execution;
using Cohesive.Integrations;
using Cohesive.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Tests.Integrations;

public sealed class CursorCoverageTests
{
    static readonly IngestionLedgerAddress Address = new("live", "source", "warehouse", "west");
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(100);
    static readonly ExecutionDefinitionReference Definition = ExecutionDefinitionDocument.Create(
        new("test.coverage"), new("sensor"), new("1"), Address,
        new(new("tests", "1"), new("ledger"), DocumentOrigin.Generated)).Reference;

    static IngestionLedgerEntry At(string? token) =>
        new(Address, Definition, Revision: 789, new IngestionCursorPosition("v1", token));

    static CursorCoverage Manifest() => new(Address, "v1", [
        new("zz+/漢", [new("a", 1, 10), new("b", 1, 60), new("a", 2, 35)]),
        new("a", [new("b", 1, 80), new("d", 1, 30)]),
        new(null, [new("d", 1, 90)])]);

    [Fact]
    public void ReportsCompareIssuesByValueInDispatchOrder()
    {
        static CursorCoverageReport Report() => new(4, 3, 1, 1, 70,
            [new("b", 1, "bad", 40), new("a", 2, "other", 65)]);

        var report = Report();
        Assert.Contains(Report(), new HashSet<CursorCoverageReport> { report });
        Assert.Equal(report.GetHashCode(), Report().GetHashCode());
        Assert.NotEqual(report, report with { Unresolved = [report.Unresolved[1], report.Unresolved[0]] });
        Assert.NotEqual(report, report with { LagSeconds = 71 });
    }

    [Fact]
    public async Task InvalidArgumentsFailBeforeAnyStoreRead()
    {
        var source = new ReadOnlySource();
        Assert.Throws<ArgumentNullException>("ledger", () => new CursorCoverageReader(null!, source));
        Assert.Throws<ArgumentNullException>("issues", () => new CursorCoverageReader(source, null!));
        var reader = new CursorCoverageReader(source, source);
        await Assert.ThrowsAsync<ArgumentNullException>("coverage", async () =>
            await reader.ReadAsync(null!, Now, default));
        var coverage = Manifest();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("asOf", async () =>
            await reader.ReadAsync(coverage, DateTimeOffset.FromUnixTimeSeconds(59), default));
        Assert.Equal(0, source.ProgressReads);
        Assert.Empty(source.Reads);

        // First dispatches end at 60 even though a duplicate arrives at 90.
        Assert.NotNull(await reader.ReadAsync(coverage, DateTimeOffset.FromUnixTimeSeconds(60), default));
        Assert.Equal(1, source.ProgressReads);
    }

    [Fact]
    public async Task ExplicitReaderWinsOverPostgresDefaults()
    {
        var source = new ReadOnlySource();
        var reader = new CursorCoverageReader(source, source);
        await using var services = new ServiceCollection().AddSingleton<ICursorCoverageReader>(reader)
            .AddPostgresIngestion().BuildServiceProvider();
        Assert.Same(reader, Assert.Single(services.GetServices<ICursorCoverageReader>()));
    }

    [Fact]
    public void CountsDistinctRevisionsAndAgesTheOldestGapEvenOutOfTimeOrder()
    {
        var coverage = Manifest();
        var issues = new Dictionary<IngestionIssueKey, IngestionIssue>
        {
            [new(Address, "b", 1)] = new("bad", false),
            [new(Address, "a", 2)] = new("other", false),
            [new(Address, "d", 1)] = new("late", false),
            [new(Address with { Partition = "east" }, "a", 1)] = new("foreign", false),
        };
        var first = coverage.Evaluate(At("zz+/漢"), issues, Now)!;
        Assert.Equal((4, 3, 1, 1, 70L), (first.Announced, first.Processed, first.Covered, first.Through, first.LagSeconds));
        Assert.Equal([new CursorCoverageIssue("b", 1, "bad", 40), new("a", 2, "other", 65)], first.Unresolved.ToArray());
        issues[new(Address, "a", 2)] = new("other", true);
        var later = coverage.Evaluate(At("a"), issues, Now.AddSeconds(5))!;
        Assert.Equal((4, 2, 1, 75L), (later.Processed, later.Covered, later.Through, later.LagSeconds));
        Assert.Equal(45, later.Unresolved[0].AgeSeconds);
        issues.Clear();
        var done = coverage.Evaluate(At(null), issues, Now)!;
        Assert.Equal((4, 4, 0L), (done.Covered, done.Through, done.LagSeconds));
        Assert.Empty(done.Unresolved);
    }

    [Fact]
    public void MissingProgressIsDifferentFromUnmatchedAndExhaustedCursors()
    {
        var coverage = Manifest();
        var empty = coverage.Evaluate(null, new Dictionary<IngestionIssueKey, IngestionIssue>(), Now)!;
        Assert.Equal((0, 0, 90L), (empty.Processed, empty.Through, empty.LagSeconds));
        Assert.Null(coverage.ProcessedKeys(At("A")));
        Assert.Null(coverage.ProcessedKeys(At("a") with { Position = new IngestionCursorPosition("v2", "a") }));
        Assert.Null(coverage.ProcessedKeys(At("a") with { Position = new IngestionDateRangePosition(new(2026, 1, 1), new(2026, 1, 2)) }));
        Assert.Throws<ArgumentException>(() => coverage.ProcessedKeys(At("a") with { Address = Address with { Flow = "backfill" } }));
        Assert.Null(new CursorCoverage(Address, "v1", []).ProcessedKeys(At(null)));
        var firstEmpty = new CursorCoverage(Address, "v1", [new("started", [])]);
        Assert.True(firstEmpty.ProcessedKeys(At("started"))!.Value.IsEmpty);
        Assert.Equal(4, coverage.ProcessedKeys(At(null))!.Value.Length);
    }

    [Fact]
    public void PreparationFreezesSourceListsAndRejectsAmbiguousBoundaries()
    {
        var changes = new List<CursorDispatch> { new("a", 1, 20) };
        var page = new CursorDispatchPage("x", changes);
        var coverage = new CursorCoverage(Address, "v1", [page, new("y", [])]);
        changes.Clear();
        Assert.Equal(1, coverage.ProcessedKeys(At("y"))!.Value.Length);
        Assert.Throws<ArgumentException>(() => new CursorCoverage(Address, "v1", [page, page]));
        Assert.Throws<ArgumentException>(() => new CursorCoverage(Address, "v1", [new(null, []), page]));
        Assert.Throws<ArgumentException>(() => new CursorCoverage(Address, "v1", [new("", [])]));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            coverage.Evaluate(null, new Dictionary<IngestionIssueKey, IngestionIssue>(), Now.AddSeconds(-81)));
    }

    [Fact]
    public async Task CustomStoresUseScopedPointReadsWithoutAcquiringOrResolving()
    {
        var source = new ReadOnlySource();
        await using var services = new ServiceCollection()
            .AddSingleton<IIngestionLedger>(source)
            .AddSingleton<IIngestionIssueStore>(source)
            .AddPostgresIngestion().BuildServiceProvider();
        var reader = services.GetRequiredService<ICursorCoverageReader>();
        source.Position = At("unknown");
        Assert.Null(await reader.ReadAsync(Manifest(), Now, default));
        Assert.Empty(source.Reads);
        source.Position = At("zz+/漢");
        var report = await reader.ReadAsync(Manifest(), Now, default);
        Assert.Equal(2, report!.Covered);
        Assert.Equal(Manifest().ProcessedKeys(source.Position)!.Value.ToArray(), source.Reads);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await reader.ReadAsync(Manifest(), Now, cancellation.Token));
    }

    sealed class ReadOnlySource : IIngestionLedger, IIngestionIssueStore
    {
        public IngestionLedgerEntry? Position { get; set; }
        public int ProgressReads { get; private set; }
        public List<IngestionIssueKey> Reads { get; } = [];

        public ValueTask<IngestionLedgerEntry?> ReadAsync(IngestionLedgerAddress address, CancellationToken cancellationToken)
        {
            ProgressReads++;
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal(Address, address);
            return ValueTask.FromResult(Position);
        }

        public ValueTask<IngestionIssue?> FindAsync(IngestionIssueKey key, CancellationToken ct)
        {
            Reads.Add(key);
            return ValueTask.FromResult<IngestionIssue?>(new("invalid", Resolved: key.RecordId != "b"));
        }

        public ValueTask<IngestionLedgerResult> AdvanceAsync(ExecutionDefinitionDocument advance,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask ResolveAsync(IngestionIssueKey key, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask RecordAsync(IngestionIssueKey key, string reason, CancellationToken ct) => throw new NotSupportedException();
    }
}
