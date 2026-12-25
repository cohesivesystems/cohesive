using System.Runtime.InteropServices;

namespace Cohesive.Relations.Execution;

// Bind CLR readers to the canonical shape layout once. Subtypes and unsupported CLR contracts
// retain ordinary observation admission. Each returned observation owns its storage.
static class RootedInputAdmission<T> where T : notnull
{
    sealed record Reader(Observation.CompleteProjectionAdmission Admission, ObservationValue.ScalarProjection Project);
    static readonly WeakPreparationCache<ObservationLayout, Reader?> readers = new();

    static Reader? GetReader(GraphShapeId shape) =>
        readers.Get(ObservationLayout.Create(shape), static layout =>
            ObservationValue.CompileCompleteScalarProjection(typeof(T), layout) is { } project
                ? new(new(layout), project) : null);

    internal static Func<T, Observation> Prepare(GraphShapeId shape)
    {
        var reader = GetReader(shape);
        return value =>
        {
            ArgumentNullException.ThrowIfNull(value);
            if (reader is null || value.GetType() != typeof(T))
                return Observation.Create(shape, ObservationValue.FromObject(value));
            var slots = new ObservationValue[reader.Admission.Layout.Count];
            reader.Project(value, slots, 0);
            return reader.Admission.Admit(ImmutableCollectionsMarshal.AsImmutableArray(slots));
        };
    }

    // One sequential change reader owns the scratch row. Only the selected scalar
    // leaves this closure, so no observation or page can alias the next image.
    internal static Func<T, ObservationValue> PrepareKeyField(GraphShapeId shape, FieldPath path)
    {
        var reader = GetReader(shape);
        if (reader is null || !path.TryGetDirectFieldName(out var name)
            || !reader.Admission.Layout.TryGetOrdinal(name, out var ordinal))
            return General;

        var slots = new ObservationValue[reader.Admission.Layout.Count];
        return row =>
        {
            if (row.GetType() != typeof(T)) return General(row);
            reader.Project(row, slots, 0);
            reader.Admission.ValidateRow(slots, 0);
            return slots[ordinal];
        };

        ObservationValue General(T row)
        {
            var value = Observation.Create(shape, ObservationValue.FromObject(row)).Value;
            return value.TryGetField(path, out var field) ? field : default;
        }
    }

    internal static Func<T, ObservationValue> PrepareValue(GraphShapeId shape, int count = 1, bool compact = false)
    {
        var reader = GetReader(shape);
        var width = reader?.Admission.Layout.Count ?? 0;
        if (compact && reader is not null && width > 0)
        {
            var scratch = new ObservationValue[width];
            ObservationValue.ScalarPage? buffer = null;
            return value =>
            {
                ArgumentNullException.ThrowIfNull(value);
                if (value.GetType() != typeof(T))
                    return Observation.Create(shape, ObservationValue.FromObject(value)).Value;
                reader.Project(value, scratch, 0);
                reader.Admission.ValidateRow(scratch, 0);
                // Decimal fields retain their exact representation on the ordinary path.
                foreach (var field in scratch)
                    if (field.Kind == ObservationValueKind.Decimal)
                        return reader.Admission.AdmitValue([.. scratch]);
                if (buffer is null || buffer.Full)
                    buffer = new(reader.Admission.Layout, Math.Max(1, Math.Min(count, 1024 / width)));
                count--;
                return buffer.Append(scratch);
            };
        }
        var rows = new PageFieldRows<ObservationValue>(width, count);
        ObservationValue.OrdinalPage? page = null;
        return value =>
        {
            ArgumentNullException.ThrowIfNull(value);
            if (reader is null || value.GetType() != typeof(T))
                return Observation.Create(shape, ObservationValue.FromObject(value)).Value;
            var (slots, offset) = rows.Take();
            reader.Project(value, slots, offset);
            if (offset == 0) page = new(reader.Admission, slots);
            return page!.Admit(offset);
        };
    }
}
