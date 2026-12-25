using Cohesive.Model;
using Cohesive.Model.Expressions;

namespace Cohesive.Storage;

/// <summary>One validated replay step and the change to its entity observation.</summary>
/// <param name="Action">Resulting subject, position and versioned state.</param>
/// <param name="Change">Edit relative to the preceding observation. Excludes stream metadata.</param>
public readonly record struct EntityEventUpdate(EntityStateAction Action, ObservationChange Change);

public sealed partial class EntityEventPolicy
{
    /// <summary>Replay one event or retained patch and derive its change without executing the reducer twice.</summary>
    /// <param name="previous">Previously validated state of the same stream.</param>
    /// <param name="entry">Next consecutive entry after the opening.</param>
    /// <returns>The same state as Apply and a structural edit to advance dependent expressions.</returns>
    /// <exception cref="InvalidOperationException">The history is inconsistent or its reducer is unavailable.</exception>
    public EntityEventUpdate ApplyWithChange(EntityStateAction previous, EntityStreamEntry entry)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var action = Replay(previous, entry, out var writes);
        var before = previous.State.Observation.Value;
        var after = action.State.Observation.Value;

        // A nested removal can prune its parents. Compare each affected root field once
        // against the final state, including writes to recomputed derived fields.
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var write in writes)
            touched.Add(write.Path.Segments[0].Segment!);
        var edits = new (string, ObservationChange)[touched.Count];
        var index = 0;
        foreach (var name in touched)
        {
            var had = before.TryGetProperty(name, out var old);
            var has = after.TryGetProperty(name, out var current);
            ObservationChange change = (had, has) switch
            {
                (true, true) => ObservationValue.Changes.Diff(old, current),
                (true, false) => new ObservationChange.Remove(),
                (false, true) => new ObservationChange.Replace(current),
                _ => ObservationValue.Changes.Identity
            };
            edits[index++] = (name, change);
        }
        return new(action, ObservationChange.Edit(edits));
    }

    /// <summary>Initialize a symbolic expression from a validated opening entry.</summary>
    /// <param name="opening">First entry of the subject stream.</param>
    /// <param name="plan">Differentiated expression over the entity observation.</param>
    /// <returns>An immutable projection at the opening position.</returns>
    public EntityEventProjection Project(EntityStreamEntry opening, ExprDifferential plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var action = Apply(null, opening);
        return new(this, action, plan.Initialize(action.State.Observation.Value));
    }
}

/// <summary>Immutable state of one expression over one subject stream. Keep the next state even for unchanged results.</summary>
public sealed class EntityEventProjection
{
    readonly EntityEventPolicy policy;
    readonly DifferentialState expression;

    internal EntityEventProjection(EntityEventPolicy policy, EntityStateAction action, DifferentialState expression) =>
        (this.policy, Action, this.expression) = (policy, action, expression);

    /// <summary>Validated entity state and stream position.</summary>
    public EntityStateAction Action { get; }

    /// <summary>Expression result at the current position.</summary>
    public ObservationValue Value => expression.Value;

    /// <summary>Validate the next action, propagate the entity change and return a new projection.</summary>
    /// <param name="entry">Next event or retained patch in this subject stream.</param>
    /// <returns>The next projection, both changes and expression evaluation count.</returns>
    public EntityProjectionUpdate Apply(EntityStreamEntry entry)
    {
        var update = policy.ApplyWithChange(Action, entry);
        // Replay produced the new observation and the edit together. Reuse that snapshot
        // rather than copying every field into a second observation for the expression.
        var result = expression.ApplyValidated(update.Change, update.Action.State.Observation.Value);
        return new(new(policy, update.Action, result.State), update.Change, result.Change, result.EvaluatedNodes);
    }
}

/// <summary>A replay step with independent edits for the underlying entity and the expression result.</summary>
/// <param name="Next">New immutable projection, also when the result did not change.</param>
/// <param name="EntityChange">Change to the entity observation.</param>
/// <param name="Change">Change to the previous projection value.</param>
/// <param name="EvaluatedNodes">Executed expression nodes, excluding replay and edit application.</param>
public readonly record struct EntityProjectionUpdate(EntityEventProjection Next, ObservationChange EntityChange,
    ObservationChange Change, int EvaluatedNodes);
