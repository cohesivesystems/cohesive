using System.Diagnostics;
using System.Runtime.CompilerServices;
using Cohesive.Model;
using Cohesive.Relations.Authoring;

namespace Cohesive.Relations.Benchmarks;

// Run the identical driver in separate processes for each SDK revision. The providers
// return existing arrays synchronously, so the comparison excludes transport and row decoding.
internal sealed class RootedAcquisitionProfile
{
    public sealed record Load(string Id, string CarrierId, string Market, long Amount);
    public sealed record Carrier(string Id, string Name);
    public sealed record Stop(string Id, string LoadId, int Rank);
    public sealed record Item(string Id, int Rank);
    public sealed record Document(string Id, string Carrier, string Market, long Amount, Item[] Stops);

    readonly Load[] loads;
    readonly Carrier[] carriers = [new("c", "First")];
    readonly Dictionary<string, Stop[]> stops;
    readonly RootedPageSources sources;
    readonly RootedDifferential<Load, Document> empty;
    readonly bool shared;
    readonly int size;
    int calls;

    RootedAcquisitionProfile(int size, int fanout, bool shared)
    {
        this.shared = shared;
        this.size = size;
        loads = Enumerable.Range(0, fanout).Select(i => new Load($"l{i}", "c", "US", 10)).ToArray();
        stops = loads.ToDictionary(l => l.Id, l => Enumerable.Range(0, size)
            .Select(i => new Stop($"{l.Id}.{i}", l.Id, i)).ToArray());
        sources = new RootedPageSources()
            .Bind<Carrier>((keys, _) =>
            {
                calls++;
                if (keys.Single() != "c") throw new InvalidOperationException("Unexpected carrier.");
                return Task.FromResult(carriers);
            })
            .Bind<Stop>((keys, _) =>
            {
                calls++;
                return Task.FromResult(stops[keys.Single()]);
            });

        var branch = RelationQuery.Expression().Rooted<Load>(l => l.Id);
        var carrier = branch.Optional<Carrier>(l => l.CarrierId);
        var children = branch.Children<Stop>(s => s.LoadId);
        var relation = branch.Project<Document>().Identity(d => d.Id)
            .Field(d => d.Carrier, carrier, c => c.Name)
            .Field(d => d.Market, branch.Root, l => l.Market)
            .Field(d => d.Amount, branch.Root, l => l.Amount)
            .Collection(d => d.Stops, children, s => s.Id, i => i.Id, item =>
            {
                item.Field(i => i.Rank, children, s => s.Rank);
                item.OrderBy(i => i.Rank);
            }).BuildRelation(new("Search"));
        empty = relation.Differentiate<Load>(new(1, size, 4),
            Expr.Gt(Expr.Field("Amount"), Expr.Const(0)), Expr.Field("Market"), Expr.Field("Amount"));
    }

    RootedDifferential<Load, Document> Open()
    {
        var state = empty;
        foreach (var load in loads)
            state = state.ApplyAsync(null, load, sources).GetAwaiter().GetResult().Next;
        return state;
    }

    RootedUpdate<Load, Document> Step(RootedDifferential<Load, Document> state)
    {
        if (shared)
        {
            var prior = carriers[0];
            carriers[0] = prior with { Name = prior.Name == "First" ? "Second" : "First" };
            return state.ApplyAsync(prior, carriers[0], sources).GetAwaiter().GetResult();
        }
        var rows = stops[loads[0].Id];
        var old = rows[0];
        rows[0] = old with { Rank = old.Rank == 0 ? size : 0 };
        return state.ApplyAsync(old, rows[0], sources).GetAwaiter().GetResult();
    }

    void Check(RootedDifferential<Load, Document> state, RootedUpdate<Load, Document> update)
    {
        var expected = loads.ToDictionary(l => l.Id, l => ObservationValue.FromClrPropertyBag(
            new Document(l.Id, carriers[0].Name, l.Market, l.Amount, stops[l.Id].OrderBy(s => s.Rank)
                .Select(s => new Item(s.Id, s.Rank)).ToArray())));
        var docs = ObservationValue.FromObject(expected);
        if (update.AffectedRoots.Length != loads.Length ||
            !docs.Equals(ObservationValue.FromObject(update.Next.Documents)) ||
            !docs.Equals(ObservationValue.Changes.Apply(ObservationValue.FromObject(state.Documents), update.Documents)) ||
            update.Groups is not ObservationChange.Unchanged ||
            !update.Next.Groups["US"].Equals(ObservationValue.FromObject(new { Count = (long)loads.Length, Sum = 10L * loads.Length })))
            throw new InvalidOperationException("Unexpected document, edit, or group.");
    }

    // Hold multiple independent snapshots to amortize GC noise. All source objects and
    // the compiled plan are rooted before the baseline collection and remain shared.
    [MethodImpl(MethodImplOptions.NoInlining)]
    long Retained()
    {
        var copies = Math.Clamp(4096 / (size * loads.Length), 2, 64);
        var live = new RootedDifferential<Load, Document>[copies];
        var baseline = ObservationBenchmarkMemory.CollectLiveBytes();
        for (var i = 0; i < copies; i++)
            live[i] = Step(Step(Open()).Next).Next;
        var bytes = ObservationBenchmarkMemory.CollectLiveBytes() - baseline;
        GC.KeepAlive(live);
        return bytes / copies;
    }

    void Measure(int count)
    {
        var state = Open();
        for (var i = 0; i < 16; i++)
        {
            var update = Step(state);
            if (i < 2) Check(state, update);
            state = update.Next;
        }
        var retained = Retained();
        var ticks = new long[count];
        calls = 0;
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        for (var i = 0; i < count; i++)
        {
            var start = Stopwatch.GetTimestamp();
            state = Step(state).Next;
            ticks[i] = Stopwatch.GetTimestamp() - start;
        }
        allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        var reads = calls;
        Check(state, Step(state));
        Array.Sort(ticks);
        double Us(double percentile) => ticks[(int)Math.Ceiling(count * percentile) - 1] * 1e6 / Stopwatch.Frequency;
        var kind = shared ? "carrier" : "stop";
        Console.WriteLine(FormattableString.Invariant($"{kind},{size},{loads.Length},{count},{Us(.5):F2},{Us(.95):F2},{allocated / count},{retained},{(double)reads / count:F2}"));
    }

    // Isolate conversion on the first edit and the cost of requesting a flat view.
    // Open outside the counters so acquisition does not dominate the first-edit case.
    void MeasureBoundary(int count, bool first)
    {
        var state = Open();
        var ticks = new long[count];
        long allocated = 0;
        for (int i = -16; i < count; i++)
        {
            if (first) state = Open();
            calls = 0;
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var update = Step(state);
            if (!first && update.Next.Documents["l0"].GetProperty("Stops").Array.Length != size)
                throw new InvalidOperationException("Unexpected child count.");
            var elapsed = Stopwatch.GetTimestamp() - start;
            var cost = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (calls != 0) throw new InvalidOperationException("Unexpected provider read.");
            if (i >= 0)
            {
                ticks[i] = elapsed;
                allocated += cost;
            }
            if (i == -1 || i == count - 1) Check(state, update);
            state = update.Next;
        }
        Array.Sort(ticks);
        var kind = first ? "first" : "read";
        var median = ticks[(count - 1) / 2] * 1e6 / Stopwatch.Frequency;
        Console.WriteLine(FormattableString.Invariant($"{kind},{size},{count},{median:F2},{allocated / count}"));
    }

    internal static int Run(string[] args)
    {
        if (args is ["--boundaries", .. var boundaryArgs])
        {
            var samples = AllocationMeasurement.Iterations(boundaryArgs);
            Console.WriteLine("edit,children,samples,p50_us,thread_bytes");
            foreach (var first in new[] { true, false })
                new RootedAcquisitionProfile(256, 1, false).MeasureBoundary(samples, first);
            return 0;
        }
        var count = args.Length == 0 ? 100 : AllocationMeasurement.Iterations(args);
        Console.WriteLine("edit,children,roots,samples,p50_us,p95_us,allocated_bytes,retained_bytes,reads_per_edit");
        foreach (var size in new[] { 1, 32, 256 })
        {
            new RootedAcquisitionProfile(size, 1, false).Measure(count);
            foreach (var fanout in new[] { 1, 8, 32 })
                new RootedAcquisitionProfile(size, fanout, true).Measure(count);
        }
        return 0;
    }
}
