using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Relations.Serialization;

namespace Cohesive.Relations.IR;

/// <summary>Portable owner-replacement algebra. A missing clock means immediate membership.</summary>
public sealed record DifferentialPlan(int Version, SourceQueryNode Source, FieldExpr Owner,
    DifferentialClock? Clock, ExpandCollectionQueryNode Expand, ImmutableArray<DifferentialGroup> Groups)
{
    /// <summary>Version 2 chooses the greatest active start per owner, then orders by this candidate id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryOrdering? LatestBy { get; init; }

    /// <summary>Write the canonical relation wire format without execution state.</summary>
    public string Serialize() => JsonSerializer.Serialize(this, RelationQueryJsonSerializer.ReadOnlyOptions);

    /// <summary>Read the wire format. Open checks the operator domain and physical bindings.</summary>
    public static DifferentialPlan Deserialize(string json) =>
        JsonSerializer.Deserialize<DifferentialPlan>(json, RelationQueryJsonSerializer.ReadOnlyOptions)
            switch
        {
            { Version: 1, LatestBy: null } plan when !plan.Groups.IsDefault &&
                plan.Groups.All(g => g?.Eligible is null) => plan,
            { Version: 2, LatestBy: not null, Clock: not null } plan => plan,
            _ => throw new JsonException("Inconsistent differential plan version or winner selection.")
        };
}

/// <summary>Required Int64 parameter and half-open source membership predicate.</summary>
public sealed record DifferentialClock(ParameterExpr Point, FilterQueryNode Filter);

/// <summary>Apply the parent filter before expansion and the item filter before grouping.
/// The ordered key vector defines both group identity and deterministic snapshot order.</summary>
public sealed record DifferentialGroup(ImmutableArray<QueryOrdering> Keys,
    ImmutableArray<DifferentialReport> Reports, Expr? ParentFilter = null, Expr? ItemFilter = null)
{
    /// <summary>Candidate predicate before winner selection. ParentFilter tests only the chosen row.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Expr? Eligible { get; init; }
}

/// <summary>Output columns are the ordered keys followed by the named counts in declaration order.</summary>
public sealed record DifferentialReport(string Name, ImmutableArray<DifferentialCount> Counts,
    ImmutableArray<int> MinimumOwners);

/// <summary>A filtered count preserves groups even when no contribution qualifies.</summary>
public sealed record DifferentialCount(string Name, CountDomain Domain = CountDomain.Rows,
    FieldExpr? Value = null, Expr? Filter = null);

/// <summary>Distinct and shared values exclude null. Shared values count distinct contributing owners.</summary>
public enum CountDomain
{
    /// <summary>Count matching rows, including duplicates.</summary>
    Rows,
    /// <summary>Count contributing owners once each.</summary>
    Owners,
    /// <summary>Count unique non-null values.</summary>
    Distinct,
    /// <summary>Count non-null values reaching the selected owner minimum.</summary>
    Shared
}
