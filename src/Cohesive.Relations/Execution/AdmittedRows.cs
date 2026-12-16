using System.Collections.Immutable;

namespace Cohesive.Relations.Execution;

// A single scalar page already stores every identity and the row order. Recreate
// the value handle by position and expand only if the interpreter needs evidence.
internal readonly struct AdmittedRows
{
    readonly ImmutableArray<(string Id, ObservationValue Value)> rows;
    readonly ObservationValue.ScalarPage? page;
    readonly int identity;

    internal AdmittedRows(ImmutableArray<(string Id, ObservationValue Value)> rows)
    {
        this.rows = rows;
        Length = rows.Length;
    }

    AdmittedRows(ObservationValue.ScalarPage page, int identity, int count)
    {
        this.page = page;
        this.identity = identity;
        Length = count;
    }

    internal ObservationLayout? Layout => page?.Layout ?? (Length == 0 ? null : rows[0].Value.PageAt(0)?.Layout);

    internal int Length { get; }
    internal (string Id, ObservationValue Value) this[int position] =>
        page is null ? rows[position] : (uint)position < (uint)Length
            ? page.Row(position, identity) : throw new IndexOutOfRangeException();

    internal ImmutableArray<(string Id, ObservationValue Value)> Materialize()
    {
        if (page is null) return rows;
        var result = ImmutableArray.CreateBuilder<(string, ObservationValue)>(Length);
        for (var i = 0; i < Length; i++) result.Add(this[i]);
        return result.MoveToImmutable();
    }

    internal struct Builder(int capacity, string? identityField)
    {
        ImmutableArray<(string Id, ObservationValue Value)>.Builder? stored;
        ObservationValue.ScalarPage? page;
        int identity;
        internal int Count { get; private set; }

        internal void Add(string id, ObservationValue value)
        {
            if (stored is null)
            {
                if (identityField is not null && value.PageAt(Count) is { } current &&
                    (Count == 0 ? current.TryOrdinal(identityField, out identity) : current == page))
                {
                    page = current;
                    Count++;
                    return;
                }

                // A second chunk or a non-scalar row needs the ordinary representation.
                // Copy only the captured prefix, never read a provider object twice.
                stored = ImmutableArray.CreateBuilder<(string, ObservationValue)>(capacity);
                for (var i = 0; i < Count; i++) stored.Add(page!.Row(i, identity));
            }
            stored.Add((id, value));
            Count++;
        }

        internal readonly AdmittedRows Finish() => stored is not null ? new(stored.DrainToImmutable())
            : page is null ? new([]) : new(page, identity, Count);
    }
}
