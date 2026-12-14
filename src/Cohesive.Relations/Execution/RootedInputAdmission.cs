using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace Cohesive.Relations.Execution;

// Bind CLR readers to the canonical shape layout once. Subtypes and unsupported CLR contracts
// retain ordinary observation admission. Each returned observation owns its storage.
static class RootedInputAdmission<T> where T : notnull
{
    sealed record Reader(Observation.CompleteProjectionAdmission Admission, ObservationValue.ScalarProjection Project);
    static readonly WeakPreparationCache<ObservationLayout, Reader?> readers = new();

    internal static Func<T, Observation> Prepare(GraphShapeId shape) =>
        Prepare(shape, static row => row, static (admission, slots) => admission.Admit(slots));

    internal static Func<T, ObservationValue> PrepareValue(GraphShapeId shape) =>
        Prepare(shape, static row => row.Value, static (admission, slots) => admission.AdmitValue(slots));

    static Func<T, TResult> Prepare<TResult>(GraphShapeId shape, Func<Observation, TResult> fallback,
        Func<Observation.CompleteProjectionAdmission, ImmutableArray<ObservationValue>, TResult> admit)
    {
        var layout = ObservationLayout.Create(shape);
        var reader = readers.Get(layout, static l => ObservationValue.CompileCompleteScalarProjection(typeof(T), l)
            is { } project ? new(new(l), project) : null);
        return value =>
        {
            ArgumentNullException.ThrowIfNull(value);
            if (reader is null || value.GetType() != typeof(T))
                return fallback(Observation.Create(shape, ObservationValue.FromObject(value)));
            var slots = new ObservationValue[layout.Count];
            reader.Project(value, slots, 0);
            return admit(reader.Admission, ImmutableCollectionsMarshal.AsImmutableArray(slots));
        };
    }
}
