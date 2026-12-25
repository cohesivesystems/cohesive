namespace Cohesive.Transitions.IR;

/// <summary>
/// Stable built-in binding identities owned by canonical Transition IR and shared by every producer and
/// interpretation.
/// </summary>
public static class TransitionBindingIds
{
    /// <summary>The complete typed invocation input.</summary>
    public static ValueBindingId Input { get; } = new("transition.input");

    /// <summary>Original entity state, available explicitly in event payloads.</summary>
    public static ValueBindingId Before { get; } = new("transition.event.before");

    /// <summary>Final validated candidate, available only in deferred event payloads.</summary>
    public static ValueBindingId After { get; } = new("transition.event.after");

    /// <summary>The coherent finite aggregate observation and implicit field root.</summary>
    public static ValueBindingId Observation { get; } = new("transition.observation");
}
