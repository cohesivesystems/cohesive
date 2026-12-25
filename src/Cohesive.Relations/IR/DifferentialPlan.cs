using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Relations.Serialization;

namespace Cohesive.Relations.IR;

/// <summary>Portable owner-replacement algebra. A missing clock means immediate membership.</summary>
public sealed record DifferentialPlan(int Version, SourceQueryNode Source, FieldExpr Owner,
    DifferentialClock? Clock, ExpandCollectionQueryNode Expand, ImmutableArray<DifferentialGroup> Groups)
{
    /// <summary>Latest selection chooses the greatest active start per owner, then orders by this candidate id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueryOrdering? LatestBy { get; init; }

    /// <summary>Version 3 continues filtered report inputs into named cross-owner rankings.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ImmutableArray<DifferentialRanking> Rankings { get; init; }

    /// <summary>Return a new plan. The input report supplies both eligibility and expansion filters.</summary>
    public DifferentialPlan WithRanking(DifferentialRanking ranking)
    {
        ArgumentNullException.ThrowIfNull(ranking);
        if (!ConsistentVersion()) throw new ArgumentException("Invalid source plan.");
        var result = this with { Version = 3, Rankings = Rankings.IsDefault ? [ranking] : Rankings.Add(ranking) };
        result.ValidateRankings();
        return result;
    }

    internal bool ConsistentVersion()
    {
        if (Groups.IsDefault || (LatestBy != null && Clock == null) ||
            (LatestBy == null && Groups.Any(g => g?.Eligible != null))) return false;
        return Version switch
        {
            1 => LatestBy == null && Rankings.IsDefault,
            2 => LatestBy != null && Rankings.IsDefault,
            3 => !Rankings.IsDefaultOrEmpty,
            _ => false
        };
    }

    internal void ValidateRankings()
    {
        if (Rankings.IsDefault) return;
        HashSet<string> reports = new(StringComparer.Ordinal);
        foreach (var group in Groups)
        {
            if (group == null || group.Reports.IsDefaultOrEmpty)
                throw new ArgumentException("Missing ranking source group.");
            foreach (var report in group.Reports)
                if (string.IsNullOrWhiteSpace(report?.Name) || !reports.Add(report.Name))
                    throw new ArgumentException("Expected unique report names.");
        }
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (var rank in Rankings)
        {
            if (string.IsNullOrWhiteSpace(rank?.Name) || !names.Add(rank.Name) || reports.Contains(rank.Name))
                throw new ArgumentException("Expected a unique ranking name.", nameof(Rankings));
            if (!reports.Contains(rank.Report))
                throw new ArgumentException("Unknown source report for ranking " + rank.Name, nameof(Rankings));
            if (rank.Key == null || rank.Rank == null || !Enum.IsDefined(rank.Direction) || !Enum.IsDefined(rank.TieBreak))
                throw new ArgumentException("Invalid fields or order for ranking " + rank.Name, nameof(Rankings));
        }
    }

    /// <summary>Write the canonical relation wire format without execution state.</summary>
    public string Serialize() => JsonSerializer.Serialize(this, RelationQueryJsonSerializer.ReadOnlyOptions);

    /// <summary>Read the wire format. Open checks the operator domain and physical bindings.</summary>
    public static DifferentialPlan Deserialize(string json) =>
        JsonSerializer.Deserialize<DifferentialPlan>(json, RelationQueryJsonSerializer.ReadOnlyOptions)
            switch
        {
            { } plan when plan.ConsistentVersion() => plan,
            _ => throw new JsonException("Inconsistent differential plan version, ranking or selection.")
        };
}

/// <summary>Distinct child keys from a named report before grouping. Order owners by the parent
/// Int64 rank and break ties by owner identity. Emit key winners and positive owner loss counts.</summary>
public sealed record DifferentialRanking(string Name, string Report, FieldExpr Key, FieldExpr Rank,
    QuerySortDirection Direction = QuerySortDirection.Ascending,
    QuerySortDirection TieBreak = QuerySortDirection.Ascending);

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
