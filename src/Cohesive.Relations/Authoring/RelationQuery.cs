using Cohesive.Authoring;
using System.Linq.Expressions;

namespace Cohesive.Relations.Authoring;

/// <summary>Entry point for structural and typed expression authoring of canonical relation/query definitions.</summary>
public static class RelationQuery
{
    /// <summary>Filter a source with a typed (row, input) predicate. Each terminal creates a fresh query session.</summary>
    /// <param name="predicate">The second parameter supplies the invocation type and name.</param>
    /// <param name="shape">Optional authoritative source shape to import into each session.</param>
    public static FilteredQuery<TRow, TInput> Where<TRow, TInput>(
        Expression<Func<TRow, TInput, bool>> predicate,
        Func<RelationQueryExpressionAuthoring, ClrAuthoringShape<TRow>>? shape = null) where TRow : notnull =>
        new(predicate, shape);

    /// <summary>
    /// Creates a fresh structural authoring core that can be used directly by developers or as the
    /// lowering target of a higher-level frontend.
    /// </summary>
    /// <returns>An empty structural authoring core.</returns>
    public static RelationQueryAuthoringCore Structural() => new();

    /// <summary>
    /// Creates a typed C# expression-authoring session that lowers exclusively through the structural core.
    /// </summary>
    /// <param name="clr">
    /// Optional deterministic CLR shape/member context. A default context is created when omitted.
    /// </param>
    /// <returns>An empty expression-authoring session.</returns>
    public static RelationQueryExpressionAuthoring Expression(
        ClrAuthoringContext? clr = null) =>
        new(clr);
}
