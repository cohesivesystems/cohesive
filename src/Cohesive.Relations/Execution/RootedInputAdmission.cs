using System.Runtime.InteropServices;

namespace Cohesive.Relations.Execution;

// Bind CLR readers to the canonical shape layout once. Subtypes and unsupported CLR contracts
// retain ordinary observation admission. Each returned observation owns its storage.
static class RootedInputAdmission<T> where T : notnull
{
    sealed record Reader(Observation.CompleteProjectionAdmission Admission, ObservationValue.ScalarProjection Project);
    static readonly WeakPreparationCache<ObservationLayout, Reader?> readers = new();

    internal static Func<T, Observation> Prepare(GraphShapeId shape) =>
        Prepare(shape, static row => row, static (admission, slots, _) => admission.Admit(ImmutableCollectionsMarshal.AsImmutableArray(slots)), 1);

    internal static Func<T, ObservationValue> PrepareValue(GraphShapeId shape, int count = 1) =>
        Prepare(shape, static row => row.Value, static (admission, slots, offset) => admission.AdmitRow(slots, offset), count);

    static Func<T, TResult> Prepare<TResult>(GraphShapeId shape, Func<Observation, TResult> fallback,
        Func<Observation.CompleteProjectionAdmission, ObservationValue[], int, TResult> admit, int count)
    {
        var layout = ObservationLayout.Create(shape);
        var reader = readers.Get(layout, static l => ObservationValue.CompileCompleteScalarProjection(typeof(T), l)
            is { } project ? new(new(l), project) : null);
        var rows = new PageFieldRows<ObservationValue>(layout.Count, count);
        return value =>
        {
            ArgumentNullException.ThrowIfNull(value);
            if (reader is null || value.GetType() != typeof(T))
                return fallback(Observation.Create(shape, ObservationValue.FromObject(value)));
            var (slots, offset) = rows.Take();
            reader.Project(value, slots, offset);
            return admit(reader.Admission, slots, offset);
        };
    }
}
