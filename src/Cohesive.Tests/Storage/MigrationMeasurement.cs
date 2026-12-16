namespace Cohesive.Tests;

internal static class MigrationMeasurement
{
    internal static void RecordPeak(ref long peak, long sample)
    {
        var current = Volatile.Read(ref peak);
        while (sample > current)
        {
            if (Interlocked.CompareExchange(ref peak, sample, current) == current) return;
            current = Volatile.Read(ref peak);
        }
    }
}
