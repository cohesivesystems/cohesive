using System.Collections.Immutable;

namespace Cohesive.Model;

/// <summary>Describes edits relative to a base value. Application and composition can reject invalid edits.</summary>
/// <typeparam name="T">Value domain.</typeparam>
/// <typeparam name="TChange">Change domain.</typeparam>
public interface IChangeStructure<T, TChange>
{
    /// <summary>The edit that preserves every value.</summary>
    TChange Identity { get; }

    /// <summary>Derive a change between two values.</summary>
    /// <param name="before">Base value.</param>
    /// <param name="after">Desired value.</param>
    /// <returns>An edit that takes before to after.</returns>
    TChange Diff(T before, T after);

    /// <summary>Interpret a change at its base.</summary>
    /// <param name="before">Base value.</param>
    /// <param name="change">Edit valid at this base.</param>
    /// <returns>The updated value.</returns>
    T Apply(T before, TChange change);

    /// <summary>Compose edits in execution order.</summary>
    /// <param name="before">Base of the first edit.</param>
    /// <param name="first">Initial edit.</param>
    /// <param name="second">Edit relative to the result of the first.</param>
    /// <returns>A change equivalent to sequential application at this base.</returns>
    TChange Compose(T before, TChange first, TChange second);
}

/// <summary>An immutable observation edit. Field names are ordinal and literal, including dots.</summary>
public abstract partial record ObservationChange
{
    private ObservationChange() { }

    /// <summary>Preserve the current value.</summary>
    public sealed record Unchanged : ObservationChange;

    /// <summary>Replace a value, or insert a previously absent field.</summary>
    /// <param name="Value">New observation, including explicit null.</param>
    public sealed record Replace(ObservationValue Value) : ObservationChange;

    /// <summary>Delete an object member. Only valid inside a record edit.</summary>
    public sealed record Remove : ObservationChange;

    /// <summary>Edits by direct member name. Unmentioned members are preserved.</summary>
    public sealed record Record : ObservationChange
    {
        internal Record(ImmutableDictionary<string, ObservationChange> fields) => Fields = fields;

        /// <summary>Child edits, indexed by ordinal field name.</summary>
        public ImmutableDictionary<string, ObservationChange> Fields { get; }
    }

    /// <summary>Construct a nested edit, dropping identity children and rejecting duplicate member names.</summary>
    /// <param name="fields">Direct members to edit. Nest calls to edit a path.</param>
    /// <returns>An immutable record edit or the identity.</returns>
    /// <exception cref="ArgumentException">A name is repeated or a name or change is null.</exception>
    public static ObservationChange Edit(params (string Name, ObservationChange Change)[] fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var edits = ImmutableDictionary.CreateBuilder<string, ObservationChange>(StringComparer.Ordinal);
        foreach (var (name, change) in fields)
        {
            ArgumentNullException.ThrowIfNull(change);
            if (!edits.TryAdd(name, change))
                throw new ArgumentException($"Duplicate edit for '{name}'.", nameof(fields));
        }
        foreach (var (name, change) in fields)
            if (change is Unchanged)
                edits.Remove(name);
        return edits.Count == 0 ? ObservationValue.Changes.Identity : new Record(edits.ToImmutable());
    }

    /// <summary>Test whether an edit may affect a field or any part of its value.</summary>
    /// <param name="path">A path relative to the changed observation.</param>
    /// <returns>False when the path is provably independent of this edit.</returns>
    public bool Affects(FieldPath path)
    {
        ObservationChange current = this;
        foreach (var segment in path.Segments)
        {
            if (current is not Record record || segment.Kind != SegmentKind.Field)
                break;
            if (!record.Fields.TryGetValue(segment.Segment!, out var child))
                return false;
            current = child;
        }
        return current is not Unchanged;
    }
}

/// <summary>Structural record edits and atomic replacement for all other observations.</summary>
internal sealed class ObservationChangeStructure : IChangeStructure<ObservationValue, ObservationChange>
{
    public ObservationChange Identity { get; } = new ObservationChange.Unchanged();
    static readonly ObservationChange Removed = new ObservationChange.Remove();

    public ObservationChange Diff(ObservationValue before, ObservationValue after) =>
        Diff(before, after, null);

    internal ObservationChange Diff(ObservationValue before, ObservationValue after,
        IReadOnlyDictionary<string, string>? collections)
    {
        if (before.Fields is not { } left || after.Fields is not { } right)
            return Same(before, after) ? Identity : new ObservationChange.Replace(after);
        if (ReferenceEquals(left, right))
            return Identity;

        ImmutableDictionary<string, ObservationChange>.Builder? edits = null;
        foreach (var (name, previous) in left)
        {
            ObservationChange change;
            if (!right.TryGetValue(name, out var next)) change = Removed;
            else if (collections is not null && collections.TryGetValue(name, out var key)
                && previous.Kind == ObservationValueKind.Array && next.Kind == ObservationValueKind.Array)
                change = ObservationChange.DiffCollection(previous, next, key);
            else change = Diff(previous, next);
            if (change is not ObservationChange.Unchanged)
                (edits ??= NewFields()).Add(name, change);
        }
        foreach (var (name, value) in right)
            if (!left.ContainsKey(name))
                (edits ??= NewFields()).Add(name, new ObservationChange.Replace(value));
        return edits is null ? Identity : new ObservationChange.Record(edits.ToImmutable());

        static ImmutableDictionary<string, ObservationChange>.Builder NewFields() =>
            ImmutableDictionary.CreateBuilder<string, ObservationChange>(StringComparer.Ordinal);
    }

    // Observation equality deliberately equates numeric kinds. A later expression may inspect the representation.
    internal static bool Same(ObservationValue a, ObservationValue b)
    {
        if (a.Kind != b.Kind)
            return false;
        if (a.Kind == ObservationValueKind.Double)
            return BitConverter.DoubleToInt64Bits(a.Double) == BitConverter.DoubleToInt64Bits(b.Double);
        if (a.Kind == ObservationValueKind.Decimal)
        {
            Span<int> left = stackalloc int[4];
            Span<int> right = stackalloc int[4];
            decimal.GetBits(a.Decimal, left);
            decimal.GetBits(b.Decimal, right);
            return left.SequenceEqual(right);
        }
        if (a.Kind == ObservationValueKind.Array)
        {
            if (a.Array == b.Array)
                return true;
            if (a.Array.Length != b.Array.Length)
                return false;
            for (int i = 0; i < a.Array.Length; i++)
                if (!Same(a.Array[i], b.Array[i]))
                    return false;
            return true;
        }
        if (a.Kind == ObservationValueKind.Object)
        {
            if (ReferenceEquals(a.Fields, b.Fields))
                return true;
            if (a.Fields!.Count != b.Fields!.Count)
                return false;
            foreach (var (name, value) in a.Fields)
                if (!b.TryGetProperty(name, out var other) || !Same(value, other))
                    return false;
            return true;
        }
        return a.Equals(b);
    }

    public ObservationValue Apply(ObservationValue before, ObservationChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change is ObservationChange.Unchanged)
            return before;
        if (change is ObservationChange.Replace replacement)
            return replacement.Value;
        if (change is ObservationChange.Collection collection)
            return collection.Apply(before);
        if (change is not ObservationChange.Record record || before.Fields is not { } fields)
            throw new ArgumentException("Record edits require an object and removal requires a parent field.", nameof(change));

        var result = new Dictionary<string, ObservationValue>(fields, StringComparer.Ordinal);
        foreach (var (name, edit) in record.Fields)
        {
            if (edit is ObservationChange.Remove)
                result.Remove(name);
            else
                result[name] = Apply(result.GetValueOrDefault(name), edit);
        }
        return ObservationValue.FromOwnedObject(result);
    }

    public ObservationChange Compose(ObservationValue before, ObservationChange first, ObservationChange second) =>
        Diff(before, Apply(Apply(before, first), second));
}
