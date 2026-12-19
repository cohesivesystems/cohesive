using System.Collections.Immutable;

namespace Cohesive.Relations.Authoring;

/// <summary>One temporal lookup in a rooted relation, expressed in CLR property names.</summary>
public sealed class AsOfRelationship
{
    internal AsOfRelationship(Type child, Type history, string[] keys, string[] columns,
        string instant, string start, string? expiration)
    {
        Child = child;
        History = history;
        Partition = [.. keys.Zip(columns)];
        Instant = instant;
        Start = start;
        Expiration = expiration;
    }

    /// <summary>Visible child whose instant selects a version.</summary>
    public Type Child { get; }
    /// <summary>Versioned input receiving change images.</summary>
    public Type History { get; }
    /// <summary>Ordered child and history properties paired by On.</summary>
    public ImmutableArray<(string Child, string History)> Partition { get; }
    /// <summary>Child lookup time.</summary>
    public string Instant { get; }
    /// <summary>Inclusive version start.</summary>
    public string Start { get; }
    /// <summary>Exclusive end property, or null for a start-only lookup.</summary>
    public string? Expiration { get; }

    /// <summary>Explain the declared lookup and refresh bounds without evaluating source rows.</summary>
    public string Describe()
    {
        var keys = string.Join(", ", Partition.Select(p => $"{Child.Name}.{p.Child} = {History.Name}.{p.History}"));
        var time = $"{Child.Name}.{Instant}";
        var start = $"{History.Name}.{Start}";
        var selection = $"{History.Name} by {keys}. Choose the latest {start} at or before {time}.";
        var owners = $"Refresh distinct roots with visible children from each supplied {start} (inclusive) " +
            "until the next start in that partition in current history (exclusive), even if the display is unchanged.";
        if (Expiration is null) return $"{selection}\n{owners}";
        var end = $"{History.Name}.{Expiration}";
        return $"{selection} At or after {end} the match is missing. A null end is open.\n{owners}\n" +
            $"Same partition and start, including a rename: restrict refresh to the union of the old and new validity windows. " +
            $"Exclude {time} at or beyond the later {end} unless either end is null.\n" +
            "For inserts, deletes and moves, include gaps after expiration on each affected timeline.";
    }
}

internal interface ITemporalLookup
{
    AsOfRelationship Inspect();
}

public sealed partial class RootedRelation<TResult>
{
    /// <summary>Inspect declared AsOf lookups and owner refresh rules in declaration order.
    /// No database, sample data or execution is required.</summary>
    public ImmutableArray<AsOfRelationship> InspectAsOf() =>
        [.. Operations.OfType<ITemporalLookup>().Select(lookup => lookup.Inspect())];
}
