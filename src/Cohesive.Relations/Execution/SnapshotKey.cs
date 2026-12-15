namespace Cohesive.Relations.Execution;

// Resolve once outside the row loop. TryReadSnapshot checks layout identity on
// every read, including after a compact page spills to ordinary observations.
internal readonly struct SnapshotKey(ObservationLayout? layout, string name)
{
    readonly int ordinal = layout is not null && layout.TryGetOrdinal(name, out var index)
        ? index : -1;

    internal bool TryRead(ObservationValue value, out ObservationValue key) =>
        layout is null ? value.TryGetProperty(name, out key) : value.TryReadSnapshot(layout, ordinal, name, out key);

    internal static SnapshotKey ForPath(ObservationLayout? layout, FieldPath path) =>
        path.TryGetDirectFieldName(out var field) ? new(layout, field) : default;

    internal bool TryRead(ObservationValue value, FieldPath path, out ObservationValue key) =>
        name is null ? value.TryGetField(path, out key) : TryRead(value, out key);
}
