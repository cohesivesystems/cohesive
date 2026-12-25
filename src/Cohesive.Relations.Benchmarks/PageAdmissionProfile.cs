using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cohesive.Model;
using Cohesive.Relations.Execution;

namespace Cohesive.Relations.Benchmarks;

// Isolate scalar projection, admission storage and retained row tuples without provider I/O.
static class PageAdmissionProfile
{
    sealed record Stop(string Id, string Owner, int Sequence, string Name);
    sealed record Item(string Id, string Owner, string Name);

    internal static int Run()
    {
        Console.WriteLine($"value={Unsafe.SizeOf<ObservationValue>()}, tuple={Unsafe.SizeOf<(string, ObservationValue)>()}");
        Profile(Enumerable.Range(0, 100).Select(i => new Item(i.ToString(), "load", "item")).ToArray());
        Profile(Enumerable.Range(0, 100).Select(i => new Stop(i.ToString(), "load", i, "stop")).ToArray());
        return 0;
    }

    static void Profile<T>(T[] rows) where T : class
    {
        var shape = new ClrShapeGraphBuilder().UsePublicJsonContracts(JsonSerializerOptions.Default)
            .AddShape<T>().BuildResult().GetShape<T>();
        var layout = ObservationLayout.Create(shape);
        var project = ObservationValue.CompileCompleteScalarProjection(typeof(T), layout)!;
        var admission = new Observation.CompleteProjectionAdmission(layout);
        var scratch = new ObservationValue[layout.Count];
        Measure("convert+validate", () =>
        {
            foreach (var row in rows)
            {
                project(row, scratch, 0);
                admission.ValidateRow(scratch, 0);
            }
        });
        Measure("compact admission", () =>
        {
            var admit = RootedInputAdmission<T>.PrepareValue(shape, rows.Length, compact: true);
            foreach (var row in rows) admit(row);
        });
        Measure("compact admission + tuple array", () =>
        {
            var admit = RootedInputAdmission<T>.PrepareValue(shape, rows.Length, compact: true);
            var snapshot = ImmutableArray.CreateBuilder<(string, ObservationValue)>(rows.Length);
            foreach (var row in rows)
            {
                var value = admit(row);
                snapshot.Add((value.GetProperty("Id").GetRequiredString(), value));
            }
            if (snapshot.MoveToImmutable().Length != rows.Length) throw new InvalidOperationException();
        });

        Measure("compact admission + page positions", () =>
        {
            var admit = RootedInputAdmission<T>.PrepareValue(shape, rows.Length, compact: true);
            var snapshot = new AdmittedRows.Builder(rows.Length, "Id");
            foreach (var row in rows)
            {
                var value = admit(row);
                snapshot.Add(value.GetProperty("Id").GetRequiredString(), value);
            }
            var captured = snapshot.Finish();
            if (captured.Length != rows.Length || captured[99].Id != "99") throw new InvalidOperationException();
        });

        static void Measure(string name, Action measure)
        {
            for (var i = 0; i < 100; i++) measure();
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++) measure();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            Console.WriteLine($"{typeof(T).Name} {name}: {bytes / 1000d} bytes/page");
        }
    }
}
