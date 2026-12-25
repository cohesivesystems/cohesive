using System.Collections;
using System.Text.Json;

namespace Cohesive.Model;

// Owns a bounded, sorted field vector. No caller can access its mutable array; lookup is linear
// over a bounded number of keys. Unlike graph-qualified ordinal layouts, names belong to this value.
internal sealed class SmallObservationFields : IReadOnlyDictionary<string, ObservationValue>
{
    internal const int ProjectionLimit = 16;
    internal const int JsonFieldLimit = 8;
    readonly KeyValuePair<string, ObservationValue>[] fields;
    readonly int offset;
    public int Count { get; }
    SmallObservationFields(KeyValuePair<string, ObservationValue>[] fields, int count, int offset = 0)
    { this.offset = offset; this.fields = fields; Count = count; }

    internal static SmallObservationFields Read(JsonElement element, int capacity, ObservationJsonPropertyNames? names, bool rejectDuplicates = false)
    {
        System.Diagnostics.Debug.Assert(capacity is > 0 and <= JsonFieldLimit);
        var fields = new KeyValuePair<string, ObservationValue>[capacity];
        var count = 0;
        foreach (var property in element.EnumerateObject())
        {
            var key = names?.Get(property) ?? property.Name;
            var value = ObservationValue.FromJsonElement(property.Value, names, rejectDuplicates);
            var index = FindSlot(fields.AsSpan(0, count), key);
            if (rejectDuplicates && index < count) throw new JsonException("Duplicate object property.");
            fields[index] = new(key, value); // Token acquisition retains last-property-wins semantics.
            if (index == count) count++;
        }
        fields.AsSpan(0, count).Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
        return new(fields, count);
    }

    // Return the first free slot when the key is new. Each producer decides whether
    // a duplicate replaces the previous value or must fail before reading the next one.
    internal static int FindSlot(ReadOnlySpan<KeyValuePair<string, ObservationValue>> fields, string key)
    {
        for (var i = 0; i < fields.Length; i++)
            if (StringComparer.Ordinal.Equals(fields[i].Key, key))
                return i;
        return fields.Length;
    }

    // The caller transfers exclusive ownership of the populated range.
    internal static SmallObservationFields FromOwnedProperties(KeyValuePair<string, ObservationValue>[] fields, int count, int offset = 0)
    {
        System.Diagnostics.Debug.Assert(count <= ProjectionLimit && offset + count <= fields.Length);
        var row = fields.AsSpan(offset, count);
        row.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Key, right.Key));
        for (var i = 1; i < count; i++)
            if (StringComparer.Ordinal.Equals(row[i - 1].Key, row[i].Key)) throw new JsonException("Duplicate graph property.");
        return new(fields, count, offset);
    }

    internal SmallObservationFields Without(string name)
    {
        var index = 0;
        while (index < Count && !StringComparer.Ordinal.Equals(fields[offset + index].Key, name)) index++;
        if (index == Count) return this;
        var remaining = new KeyValuePair<string, ObservationValue>[Count - 1];
        fields.AsSpan(offset, index).CopyTo(remaining);
        fields.AsSpan(offset + index + 1, Count - index - 1).CopyTo(remaining.AsSpan(index));
        return new(remaining, remaining.Length);
    }

    internal KeyValuePair<string, ObservationValue> At(int index) => fields[offset + index];
    public ObservationValue this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);
    public bool ContainsKey(string key) => TryGetValue(key, out _);
    public bool TryGetValue(string key, out ObservationValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        for (var i = 0; i < Count; i++)
            if (StringComparer.Ordinal.Equals(fields[offset + i].Key, key)) { value = fields[offset + i].Value; return true; }
        value = default;
        return false;
    }
    public IEnumerable<string> Keys { get { for (var i = 0; i < Count; i++) yield return fields[offset + i].Key; } }
    public IEnumerable<ObservationValue> Values { get { for (var i = 0; i < Count; i++) yield return fields[offset + i].Value; } }
    public Enumerator GetEnumerator() => new(this);
    IEnumerator<KeyValuePair<string, ObservationValue>> IEnumerable<KeyValuePair<string, ObservationValue>>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    internal struct Enumerator(SmallObservationFields owner) : IEnumerator<KeyValuePair<string, ObservationValue>>
    {
        int index = -1;
        public KeyValuePair<string, ObservationValue> Current => owner.At(index);
        object IEnumerator.Current => Current;
        public bool MoveNext() => ++index < owner.Count;
        public void Dispose() { }
        public void Reset() => throw new NotSupportedException();
    }
}
