namespace Cohesive.Relations.Execution;

/// <summary>Writes to one effective-dated correction layer on a ranked window.
/// The latest active start wins per candidate, with ties resolved by the supplied comparer.</summary>
public sealed class EffectiveCorrections<TGroup, TId, TRevision, TEdit>
    where TGroup : notnull where TId : notnull where TRevision : notnull where TEdit : class
{
    readonly Action<TGroup, TId, TRevision, TEdit?, long, long> replace;

    internal EffectiveCorrections(Action<TGroup, TId, TRevision, TEdit?, long, long> replace)
        => this.replace = replace;

    /// <summary>Capture or replace one revision for [from, until). Null retracts it regardless of bounds.</summary>
    public void Replace(TGroup group, TId id, TRevision revision, TEdit? edit, long from, long until)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(revision);
        replace(group, id, revision, edit, from, until);
    }

    /// <summary>Retract a revision and reveal the next active correction or original value.</summary>
    public void Remove(TGroup group, TId id, TRevision revision) => Replace(group, id, revision, null, 0, 0);
}
