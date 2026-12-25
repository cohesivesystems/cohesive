using System.Linq.Expressions;
using System.Reflection;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.IR;
using static Cohesive.Relations.Execution.DifferentialExpressions;

namespace Cohesive.Relations.Execution;

/// <summary>Lower portable rankings once, sharing each source group's replacement stream.</summary>
internal sealed class RankingOutputs<TOwner, T, TItem>
    where TOwner : notnull where T : class where TItem : class
{
    readonly ILookup<string, DifferentialRanking>? byReport;
    readonly Dictionary<string, object>? outputs;

    internal RankingOutputs(DifferentialPlan plan)
    {
        if (plan.Rankings.IsDefault) return;
        plan.ValidateRankings();
        byReport = plan.Rankings.ToLookup(r => r.Report, StringComparer.Ordinal);
        outputs = new(StringComparer.Ordinal);
    }

    internal IRankedKeys<TOwner, TKey> Get<TKey>(string name) where TKey : notnull
    {
        if (outputs == null || !outputs.TryGetValue(name, out var output))
            throw new KeyNotFoundException("Unknown ranking " + name);
        return output as IRankedKeys<TOwner, TKey> ??
            throw new ArgumentException("Wrong key type for ranking " + name, nameof(name));
    }

    internal void Bind(DifferentialGroup group, IncrementalChildren<TOwner, T, TItem> items,
        DifferentialQuery<T, TItem> schema)
    {
        if (byReport == null) return;
        foreach (var report in group.Reports)
        foreach (var spec in byReport[report.Name])
        {
            var parent = Expression.Parameter(typeof(T));
            var child = Expression.Parameter(typeof(TItem));
            var rank = Field(spec.Rank, parent, schema.Root.Binding);
            var key = Field(spec.Key, child, schema.Child);
            if (rank.Type != typeof(long) || !Scalar(key.Type))
                throw Invalid("expected scalar child key and Int64 parent rank for " + spec.Name);
            typeof(RankingOutputs<TOwner, T, TItem>).GetMethod(nameof(Register),
                BindingFlags.NonPublic | BindingFlags.Instance)!.MakeGenericMethod(key.Type)
                .Invoke(this, BindingFlags.DoNotWrapExceptions, null,
                    [spec, items, child, key, Expression.Lambda<Func<T, long>>(rank, parent).Compile()], null);
        }
    }

    void Register<TKey>(DifferentialRanking spec, IncrementalChildren<TOwner, T, TItem> items,
        ParameterExpression child, Expression key, Func<T, long> rank) where TKey : notnull
    {
        var selector = Expression.Lambda<Func<TItem, TKey>>(key, child).Compile();
        IComparer<TOwner> ascending = typeof(TOwner) == typeof(string)
            ? (IComparer<TOwner>)(object)StringComparer.Ordinal : Comparer<TOwner>.Default;
        var ownerOrder = spec.TieBreak == QuerySortDirection.Ascending
            ? ascending : Comparer<TOwner>.Create((a, b) => ascending.Compare(b, a));
        var rankOrder = spec.Direction == QuerySortDirection.Ascending
            ? Comparer<long>.Default : Comparer<long>.Create((a, b) => b.CompareTo(a));
        outputs!.Add(spec.Name, items.RankByKey(selector, rank, ownerOrder, rankOrder: rankOrder));
    }
}
