namespace Cohesive.Relations.Execution;

// Page-local, append-only storage. Each returned range belongs to one observation forever.
// Cap each chunk even when the provider returns a large page or overstates the row count.
internal struct PageFieldRows<T>(int width, int remaining)
{
    T[] buffer = [];
    int next;

    internal (T[] Buffer, int Offset) Take()
    {
        if (next == buffer.Length && width > 0)
        {
            buffer = new T[width * Math.Max(1, Math.Min(remaining, 1024 / width))];
            next = 0;
        }
        var offset = next;
        next += width;
        remaining--;
        return (buffer, offset);
    }
}
