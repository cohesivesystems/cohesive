using System.Collections.Immutable;

namespace Cohesive.Adapters.Sql;

public abstract partial record SqlExpression
{
    /// <summary>Marks a row inside the nullable input of an outer join without a bind parameter.</summary>
    /// <returns>A fixed SQL predicate, true for input rows and null after null extension.</returns>
    public static SqlExpression JoinPresence { get; } = new PresenceExpression();

    sealed record PresenceExpression : SqlExpression
    {
        internal override void WriteTo(SqlRenderContext context, System.Text.StringBuilder builder) =>
            builder.Append("(1 = 1)");
    }

    // A strict equality can match only when the participating right column
    // is non-null. A left join miss nulls that column even if it is nullable
    // in storage. Keep SQL NULL (not false) for the missing row.
    internal SqlExpression? MatchMarker(SqlIdentifier right)
    {
        if (this is not BinaryExpression { Operator: SqlBinaryOperator.Equal } equal) return null;
        var key = RightKey(equal.Left) ?? RightKey(equal.Right);
        return key is null ? null : new MatchExpression(key);

        ColumnExpression? RightKey(SqlExpression operand)
        {
            if (operand is CollateExpression collated) operand = collated.Operand;
            return operand is ColumnExpression column && column.SourceAlias == right ? column : null;
        }
    }

    sealed record MatchExpression(ColumnExpression Key) : SqlExpression
    {
        internal override void WriteTo(SqlRenderContext context, System.Text.StringBuilder builder)
        {
            builder.Append("(CASE WHEN ");
            Key.WriteTo(context, builder);
            builder.Append(" IS NOT NULL THEN TRUE END)");
        }
    }

    // Look only through conjunctions. An alternative under OR, a null-safe
    // comparison or a different collation does not constrain every output row.
    internal bool RequiresTextParameter(ColumnExpression field, string binding, SqlIdentifier collation)
    {
        if (this is BinaryExpression { Operator: SqlBinaryOperator.And } both)
            return both.Left.RequiresTextParameter(field, binding, collation)
                || both.Right.RequiresTextParameter(field, binding, collation);
        if (this is not BinaryExpression { Operator: SqlBinaryOperator.Equal,
                Left: CollateExpression left, Right: CollateExpression right }
            || left.Collation != collation || right.Collation != collation) return false;
        return Matches(left.Operand, right.Operand) || Matches(right.Operand, left.Operand);

        bool Matches(SqlExpression column, SqlExpression value) =>
            column == field && value is RuntimeParameterExpression parameter && parameter.Binding == binding;
    }

    // Only direct columns and the compiler's constant outer-presence markers
    // may cross projection boundaries. An absent expression denotes a marker.
    internal bool IsPresenceConstant => this is PresenceExpression
        || this is ConstantExpression constant && constant.Value == SqlConstant.Capture(true);

    internal SqlExpression? RebindLookup(Func<ColumnExpression, SqlExpression?> resolve) => this switch
    {
        ColumnExpression column => resolve(column),
        RuntimeParameterExpression or ConstantExpression => this,
        CollateExpression collation when collation.Operand.RebindLookup(resolve) is { } operand =>
            collation with { Operand = operand },
        BinaryExpression { Operator: SqlBinaryOperator.And or SqlBinaryOperator.Equal } binary
            when binary.Left.RebindLookup(resolve) is { } left && binary.Right.RebindLookup(resolve) is { } right =>
            binary with { Left = left, Right = right },
        _ => null
    };
}

public sealed partial class SqlSelectQuery
{
    /// <summary>Omit a leading field fixed to the named input by a strict collated equality.</summary>
    /// <remarks>The caller must guarantee exact text equality for this collation and restore
    /// the bound input for every admitted row. No filter or bind slot is removed.</remarks>
    /// <param name="binding">Runtime parameter name in the SQL tree.</param>
    /// <param name="collation">Required collation on both operands.</param>
    /// <returns>The reduced projection or null when the equality cannot be proven.</returns>
    public SqlSelectQuery? WithoutBoundLeadingText(string binding, SqlIdentifier collation)
    {
        if (!IsPlainSelect || selections.Length < 2 || from is not SqlTableFromItem table
            || joins.Any(join => join.Kind is not (SqlJoinKind.Inner or SqlJoinKind.Left))
            || selections[0].Expression is not SqlExpression.ColumnExpression first
            || first.SourceAlias != table.Alias
            || !predicates.Any(filter => filter.RequiresTextParameter(first, binding, collation)))
            return null;
        return new(from, selections.RemoveAt(0), joins, predicates, groupings, orderings, distinct, limit, offset, forUpdate);
    }

    /// <summary>Flattens a left-deep lookup whose trailing presence markers the caller can reconstruct.</summary>
    /// <param name="width">Number of leading data columns to keep. Remaining columns must be true markers.</param>
    /// <returns>A lookup with data aliases c0, c1, …, or null for an unsupported shape or width.</returns>
    /// <remarks>Never moves right-side filters across a left join. Rebind the returned query's
    /// parameters because removed markers can change the parameter slots.</remarks>
    public SqlSelectQuery? FlattenLookup(int width) =>
        width <= 0 || width >= selections.Length ? null : RewriteLookup(width);

    /// <summary>Fold plain lookup joins while retaining every output alias and nullable marker.</summary>
    /// <returns>The original query if a join or projection cannot be safely rebound.</returns>
    /// <remarks>For strict SQL equality on scalar keys. Render and bind the returned query together.</remarks>
    public SqlSelectQuery FoldLookupJoins() => RewriteLookup(null) ?? this;

    // With no reduced width, keep the complete wire shape. The narrower
    // schema-backed projection instead reconstructs its own trailing markers.
    SqlSelectQuery? RewriteLookup(int? reducedWidth)
    {
        var width = reducedWidth ?? selections.Length;
        var tables = new HashSet<SqlIdentifier>();
        var chain = ImmutableArray.CreateBuilder<SqlJoinItem>();
        var filters = ImmutableArray.CreateBuilder<SqlExpression>();
        SqlTableFromItem? root = null;
        var result = Visit(this, right: false);
        if (result is null || root is null || chain.Count == 0) return null;
        var fields = ImmutableArray.CreateBuilder<SqlSelectItem>(width);
        for (var i = 0; i < selections.Length; i++)
        {
            var value = result[selections[i].Alias];
            if (i >= width)
            {
                if (value is not null) return null;
                continue;
            }
            if (value is null) return null;
            var alias = reducedWidth is null ? selections[i].Alias : new SqlIdentifier(FormattableString.Invariant($"c{i}"));
            fields.Add(new(value, alias));
        }
        return new(root, fields.MoveToImmutable(), chain.ToImmutable(), filters.ToImmutable(),
            [], [], distinct: false, limit: null, offset: null, forUpdate: false);

        Dictionary<SqlIdentifier, SqlExpression?>? Visit(SqlSelectQuery query, bool right)
        {
            if (!query.IsPlainSelect || query.from is null ||
                (right && (!query.predicates.IsEmpty || !query.joins.IsEmpty))) return null;
            var scope = new Dictionary<SqlIdentifier, Dictionary<SqlIdentifier, SqlExpression?>?>();
            SqlExpression? Resolve(SqlExpression.ColumnExpression column)
            {
                if (column.SourceAlias is not { } alias || !scope.TryGetValue(alias, out var map)) return null;
                return map is null ? column : map.GetValueOrDefault(column.ColumnName);
            }

            if (query.from is SqlTableFromItem table && tables.Add(table.Alias))
            {
                if (!right) root = table;
                scope.Add(table.Alias, null);
            }
            else if (query.from is SqlDerivedFromItem derived && Visit(derived.Query, right) is { } input)
                scope.Add(derived.Alias, input);
            else return null;

            foreach (var join in query.joins)
            {
                if (join.Kind is not (SqlJoinKind.Inner or SqlJoinKind.Left)
                    || join.Source is not SqlDerivedFromItem source
                    || Visit(source.Query, true) is not { } columns
                    || !scope.TryAdd(source.Alias, columns)
                    || join.Predicate?.RebindLookup(Resolve) is not { } predicate) return null;
                var leaf = source.Query.from;
                while (leaf is SqlDerivedFromItem nested) leaf = nested.Query.from;
                if (leaf is not SqlTableFromItem physical) return null;
                if (reducedWidth is null && columns.ContainsValue(null))
                {
                    if (predicate.MatchMarker(physical.Alias) is not { } marker) return null;
                    foreach (var column in columns.Keys)
                        columns[column] ??= marker;
                }
                chain.Add(new(physical, join.Kind, predicate));
            }
            foreach (var filter in query.predicates)
            {
                if (filter.RebindLookup(Resolve) is not { } rebound) return null;
                filters.Add(rebound);
            }

            var output = new Dictionary<SqlIdentifier, SqlExpression?>();
            foreach (var item in query.selections)
            {
                SqlExpression? value;
                if (item.Expression is SqlExpression.ColumnExpression { SourceAlias: { } alias } column
                    && scope.TryGetValue(alias, out var map))
                {
                    value = column;
                    if (map is not null && !map.TryGetValue(column.ColumnName, out value)) return null;
                }
                else if (right && (reducedWidth is null
                    ? item.Expression == SqlExpression.JoinPresence : item.Expression.IsPresenceConstant)) value = null;
                else return null;
                if (!output.TryAdd(item.Alias, value)) return null;
            }
            return output;
        }
    }
}
