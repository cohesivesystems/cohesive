using System.Globalization;
using System.Text.Json;
using Cohesive.Model;

namespace Cohesive.Relations.Execution;

/// <summary>Canonical integer and text observation identities shared by relation readers.</summary>
public static class RelationRowIdentity
{
    /// <summary>Encodes source observation identity without ambiguous tuple concatenation.</summary>
    /// <param name="components">One or more non-null integer/text components in declared key order.</param>
    /// <returns>A scalar's invariant decimal or exact text value; composite values use a versioned JSON array of type-tagged components.</returns>
    /// <exception cref="ArgumentException">The tuple is empty or contains an unsupported value kind.</exception>
    public static string EncodeIdentity(ReadOnlySpan<ObservationValue> components)
    {
        if (components.IsEmpty) throw new ArgumentException("An identity needs at least one component.", nameof(components));
        if (components.Length == 1) return EncodeIdentity(components[0]);
        var values = new string[components.Length];
        for (var index = 0; index < components.Length; index++)
            values[index] = (components[index].Kind == ObservationValueKind.Int64 ? "i:" : "s:") + Scalar(components[index]);
        return "tuple/v1:" + JsonSerializer.Serialize(values);
    }

    /// <summary>Encodes a scalar source observation identity without allocating a component collection.</summary>
    /// <param name="component">One non-null integer or nonblank text identity value.</param>
    /// <returns>The invariant decimal integer or exact string value.</returns>
    /// <exception cref="ArgumentException">The value is not an integer or nonblank string.</exception>
    public static string EncodeIdentity(ObservationValue component)
    {
        if (component.Kind == ObservationValueKind.String && string.IsNullOrWhiteSpace(component.String))
            throw new ArgumentException("A scalar observation identity cannot be blank.", nameof(component));
        return Scalar(component);
    }

    static string Scalar(ObservationValue component) => component.Kind switch
    {
        ObservationValueKind.Int64 => component.Int64.ToString(CultureInfo.InvariantCulture),
        ObservationValueKind.String => component.String!,
        _ => throw new ArgumentException("Identity components must be non-null integers or strings.", nameof(component))
    };
}
