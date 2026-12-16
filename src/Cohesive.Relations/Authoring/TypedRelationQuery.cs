using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;
using Cohesive.Relations.Execution;
using Cohesive.Relations.Diagnostics;

namespace Cohesive.Relations.Authoring;

/// <summary>A singleton candidate. Ambiguous and missing results never expose an arbitrary row.</summary>
/// <param name="IsAmbiguous">At least two rows matched.</param>
/// <param name="Row">The sole match, or null when missing or ambiguous.</param>
public sealed record QueryMatch<TRow>(bool IsAmbiguous, TRow? Row) where TRow : class
{
    /// <summary>Classify direct rows without changing query identity, ordering or source bindings.</summary>
    public static RelationQuery<TInput, QueryMatch<TRow>> From<TInput>(RelationQuery<TInput, TRow[]> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (!rows.IsDirectRowArray)
            throw new ArgumentException("Match requires a direct row array.", nameof(rows));
        var materialize = ObservationMaterializer.PrepareJsonValue<TRow>();
        return new(rows.CompilationRequest, rows.InvocationParameter,
            values => new(values.Length > 1, values.Length == 1 ? materialize(values[0]) : null),
            sourceTypes: rows.SourceTypes) { ClassifiesMatches = true };
    }
}

/// <summary>A typed invocation and local result projection attached to one canonical row query.</summary>
/// <typeparam name="TInput">Type of the single canonical invocation parameter.</typeparam>
/// <typeparam name="TResult">Public application result, including its explicit empty-result policy.</typeparam>
/// <remarks>The captured compilation request is the portable query authority. The result callback is a local CLR
/// presentation projection unless produced from canonical nested-result assembly metadata. No compiler, backend or runtime is retained here.</remarks>
public sealed class RelationQuery<TInput, TResult>
{
    /// <summary>True for a flat projection requiring a single complete row.</summary>
    public bool RequiresExactlyOne { get; private init; }

    /// <summary>
    /// Project a direct row array to one scalar row. Assembly rejects both zero and multiple matches. Use QueryMatch
    /// result when the caller needs to distinguish missing from duplicate rows.
    /// </summary>
    /// <param name="rows">Direct array query preserving one result per source row.</param>
    /// <returns>A scalar projection which rejects missing or duplicate rows during assembly.</returns>
    /// <exception cref="ArgumentException">The query is missing or uses a custom projection.</exception>
    public static RelationQuery<TInput, TResult> ExactlyOne(RelationQuery<TInput, TResult[]> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (!rows.IsDirectRowArray)
            throw new ArgumentException("ExactlyOne requires a direct row array.", nameof(rows));
        var materialize = ObservationMaterializer.PrepareJsonValue<TResult>();
        return new(rows.CompilationRequest, rows.InvocationParameter,
            values => values.Length == 1 ? materialize(values[0])! : throw new QueryCardinalityException(),
            sourceTypes: rows.sourceTypes) { RequiresExactlyOne = true };
    }

    readonly Func<ImmutableArray<ObservationValue>, TResult> project;

    /// <summary>Two rows suffice to establish ambiguity. No particular two must be selected.</summary>
    public bool ClassifiesMatches { get; internal init; }

    internal ImmutableDictionary<Type, QualifiedShapeId> SourceTypes => sourceTypes;
    readonly ImmutableDictionary<Type, QualifiedShapeId> sourceTypes;
    readonly Lazy<RelationQueryCompilationResult> localCompilation;

    internal RelationQuery(RelationQueryCompilationRequest request, QueryParameterId? parameter,
        Func<ImmutableArray<ObservationValue>, TResult> project, bool isDirectRowArray = false,
        ImmutableDictionary<Type, QualifiedShapeId>? sourceTypes = null, ShapeGraph? nestedResultGraph = null)
    {
        NestedResultGraph = nestedResultGraph;
        this.sourceTypes = sourceTypes ?? ImmutableDictionary<Type, QualifiedShapeId>.Empty;
        CompilationRequest = request;
        localCompilation = new(() => RelationQueryStaticCompiler.Compile(request));
        InvocationParameter = parameter;
        this.project = project;
        IsDirectRowArray = isDirectRowArray;
    }

    // Only the canonical nested builder opts in. Never substitute an arbitrary result callback.
    internal ShapeGraph? NestedResultGraph { get; }

    /// <summary>True when typed assembly preserves each projected row without a custom result transformation.</summary>
    public bool IsDirectRowArray { get; }

    /// <summary>Exact canonical query, shapes and relationships captured at authoring completion.</summary>
    public RelationQueryCompilationRequest CompilationRequest { get; }
    /// <summary>Canonical identity of the typed invocation parameter.</summary>
    public QueryParameterId Parameter => InvocationParameter ?? throw new InvalidOperationException("This query has no invocation parameter.");

    /// <summary>Canonical invocation parameter, or null for a query with no parameters.</summary>
    public QueryParameterId? InvocationParameter { get; }

    /// <summary>Bind a typed invocation to exactly the canonical parameters declared by this query.</summary>
    public IReadOnlyDictionary<QueryParameterId, ObservationValue> BindParameters(TInput input) =>
        InvocationParameter is { } parameter ? new Dictionary<QueryParameterId, ObservationValue>
            { [parameter] = ObservationValue.FromObject(input) } : ImmutableDictionary<QueryParameterId, ObservationValue>.Empty;

    /// <summary>Evaluate a typed query over complete, bounded source collections with unique string identities.</summary>
    public TResult EvaluateInMemory(TInput input, Action<RelationQueryInMemorySources> configure,
        int maximumRows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        cancellationToken.ThrowIfCancellationRequested();
        var compilation = localCompilation.Value;
        if (compilation.Plan is not { } plan)
            throw new InvalidOperationException(string.Join(", ", compilation.Diagnostics.Select(d => d.Message)));
        if (!plan.InputContract.Traversals.IsDefaultOrEmpty)
            throw new InvalidOperationException("Local row queries require source sets. Use a prepared DTO mapping for indexed relationship traversal.");
        var sources = new RelationQueryInMemorySources(plan, sourceTypes, maximumRows);
        configure(sources);
        var invocation = new RelationQueryEvaluationBuilder(CompilationRequest, new(Guid.NewGuid().ToString("N")));
        foreach (var (id, value) in BindParameters(input))
            invocation.Set(id, value);
        var evidence = sources.Snapshot(invocation.Build(), cancellationToken);
        var result = RelationQueryInMemoryInterpreter.Default.Execute(new(plan, evidence, sources.GapPolicy ?? RelationRequirementGapPolicy.Conventional), cancellationToken);
        if (result.Status != RelationQueryExecutionStatus.Succeeded)
            throw new InvalidOperationException($"Local query {result.Status}: " + string.Join(", ", result.Diagnostics.Select(d => d.Message)));
        return AssembleComplete(result, maximumRows, long.MaxValue);
    }

    /// <summary>Projects complete canonical rows into the declared local result.</summary>
    /// <param name="rows">Complete rows from this query; adapters retain missing-field semantics until this boundary.</param>
    /// <returns>The declared application result.</returns>
    /// <remarks>The callback must be safe for concurrent invocations and must not perform backend work.</remarks>
    public TResult AssembleResult(ImmutableArray<ObservationValue> rows) => project(rows);

    /// <summary>Projects a complete composed evaluation without discarding or replacing its retained evidence.</summary>
    /// <param name="outcome">Evaluation of this exact compilation request; the caller retains the full outcome.</param>
    /// <param name="maximumRows">Maximum complete flat rows before typed assembly.</param>
    /// <param name="maximumBytes">Maximum decoded scalar payload bytes across rows: UTF-8 strings, raw binary,
    /// one-byte booleans, eight-byte numeric/time scalars, sixteen-byte decimal/date-time-offset; excludes object overhead.</param>
    /// <returns>The same application result produced from native complete rows.</returns>
    /// <exception cref="ArgumentNullException">The outcome is null.</exception>
    /// <exception cref="ArgumentException">The outcome belongs to another query snapshot.</exception>
    /// <exception cref="InvalidOperationException">Execution failed, was incomplete or suppressed, or returned unresolved rows.</exception>
    public TResult AssembleResult(RelationQueryEvaluationOutcome outcome, int maximumRows = int.MaxValue, long maximumBytes = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        if (!ReferenceEquals(outcome.Evaluation.Compilation, CompilationRequest))
            throw new ArgumentException("The outcome must belong to this exact query compilation request.", nameof(outcome));
        if (!outcome.IsSuccessful || outcome.Result is not { } result)
            throw new InvalidOperationException("Typed projection requires a successful query outcome.");
        return AssembleComplete(result, maximumRows, maximumBytes);
    }

    TResult AssembleComplete(RelationQueryExecutionResult result, int maximumRows, long maximumBytes)
    {
        if (result.QueryResults.Length != 1
            || result.QueryResults[0].State != RelationQueryExecutionOutputState.Complete
            || result.QueryResults[0].Rows.Any(row => !row.IsComplete))
            throw new InvalidOperationException("Typed projection requires a complete, unsuppressed query outcome.");
        var rows = result.QueryResults[0].Rows;
        if (rows.Length > maximumRows) throw new InvalidOperationException("Composed query exceeded its complete-result row bound.");
        if (maximumBytes != long.MaxValue)
        {
            var remaining = maximumBytes;
            foreach (var row in rows) Consume(row.Value, ref remaining);
        }
        return project([.. rows.Select(row => row.Value)]);
    }

    static void Consume(ObservationValue value, ref long remaining)
    {
        if (value.Kind == ObservationValueKind.Object)
        {
            foreach (var field in value.Fields!) Consume(field.Value, ref remaining);
            return;
        }
        if (value.Kind == ObservationValueKind.Array)
        {
            foreach (var item in value.Array) Consume(item, ref remaining);
            return;
        }
        long size = value.Kind switch
        {
            ObservationValueKind.Undefined or ObservationValueKind.Null => 0,
            ObservationValueKind.String => System.Text.Encoding.UTF8.GetByteCount(value.GetRequiredString()),
            ObservationValueKind.Bytes => value.Bytes.Length,
            ObservationValueKind.Bool => 1,
            ObservationValueKind.Decimal or ObservationValueKind.DateTimeOffset => 16,
            ObservationValueKind.Int64 or ObservationValueKind.Double or ObservationValueKind.DateOnly
                or ObservationValueKind.TimeOnly or ObservationValueKind.TimeSpan => 8,
            _ => throw new InvalidOperationException("Unknown observation kind in query result.")
        };
        if (size > remaining) throw new InvalidOperationException("Composed query exceeded its complete-result byte bound.");
        remaining -= size;
    }

}

public sealed partial class RelationQueryExpressionAuthoring
{
    internal ImmutableDictionary<Type, QualifiedShapeId> SnapshotQueryTypes() =>
        clrPaths.ToImmutableDictionary(entry => entry.Key, entry => entry.Value.Id);

    /// <summary>Captures a row query with a typed input and public result, without compiling or choosing a backend.</summary>
    /// <typeparam name="TNode">Canonical output node.</typeparam>
    /// <typeparam name="TRow">Inferred flat row projection type; may be anonymous.</typeparam>
    /// <typeparam name="TInput">Canonical invocation parameter type.</typeparam>
    /// <typeparam name="TResult">Application result type.</typeparam>
    /// <param name="id">Stable query identity.</param>
    /// <param name="name">Human-readable query name.</param>
    /// <param name="rows">Typed projection produced by this session.</param>
    /// <param name="parameter">The query's single invocation parameter, owned by this session.</param>
    /// <param name="result">Local presentation mapping of complete typed rows; defines empty and collection behavior.</param>
    /// <returns>An immutable typed handle; preparation is delegated to the selected runtime adapter.</returns>
    /// <exception cref="ArgumentException">Handles have a different owner or the query has other parameters.</exception>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    public RelationQuery<TInput, TResult> BuildQuery<TNode, TRow, TInput, TResult>(
        QueryId id, QueryName name, RelationQueryExpressionBoundNode<TNode, TRow> rows,
        RelationQueryExpressionParameter<TInput> parameter, Func<IReadOnlyList<TRow>, TResult> result)
        where TNode : LogicalQueryNode where TRow : notnull
    {
        ArgumentNullException.ThrowIfNull(result);
        return BuildProjectedQuery(id, name, rows, parameter, result);
    }

    internal RelationQuery<TInput, TRow[]> BuildArrayQuery<TNode, TRow, TInput>(
        QueryId id, QueryName name, RelationQueryExpressionBoundNode<TNode, TRow> rows,
        RelationQueryExpressionParameter<TInput> parameter)
        where TNode : LogicalQueryNode where TRow : notnull =>
        BuildProjectedQuery(id, name, rows, parameter, static (TRow[] values) => values, isDirectRowArray: true);

    RelationQuery<TInput, TResult> BuildProjectedQuery<TNode, TRow, TInput, TResult>(
        QueryId id, QueryName name, RelationQueryExpressionBoundNode<TNode, TRow> rows,
        RelationQueryExpressionParameter<TInput> parameter, Func<TRow[], TResult> result, bool isDirectRowArray = false)
        where TNode : LogicalQueryNode where TRow : notnull
    {
        ArgumentNullException.ThrowIfNull(parameter);
        if (!ReferenceEquals(parameter.Owner, this))
            throw new ArgumentException("The invocation parameter belongs to another query session.", nameof(parameter));
        return CaptureRows<TNode, TRow, TInput, TResult>(id, name, rows, parameter.Id, result, isDirectRowArray);
    }

    internal RelationQuery<Unit, TRow[]> BuildArrayQuery<TNode, TRow>(
        QueryId id, QueryName name, RelationQueryExpressionBoundNode<TNode, TRow> rows)
        where TNode : LogicalQueryNode where TRow : notnull =>
        CaptureRows<TNode, TRow, Unit, TRow[]>(id, name, rows, null, static values => values, true);

    RelationQuery<TInput, TResult> CaptureRows<TNode, TRow, TInput, TResult>(
        QueryId id, QueryName name, RelationQueryExpressionBoundNode<TNode, TRow> rows, QueryParameterId? parameter,
        Func<TRow[], TResult> result, bool isDirectRowArray)
        where TNode : LogicalQueryNode where TRow : notnull
    {
        RelationQueryExpressionResult output = structural.HasAggregateAncestry(rows.Node.Id)
            ? new RelationQueryExpressionAggregationResult<TRow>(this, structural.Aggregation(rows.Node), RequireShape(rows.Binding))
            : Rows(rows);
        var authored = BuildQuery(id, name, output);
        var request = new RelationQueryCompilationRequest(authored.CreateDocument(), ShapeDocuments, CreateRelationshipCatalogDocument());
        var declared = request.DefinitionDocument.Definition.Body.Parameters;
        if (parameter is { } supplied ? declared.Length != 1 || declared[0].Id != supplied : !declared.IsEmpty)
            throw new ArgumentException("The supplied invocation must match the declared query parameters.", nameof(parameter));
        var materialize = ObservationMaterializer.PrepareJsonValue<TRow>();
        return new(request, parameter, values =>
        {
            var typed = new TRow[values.Length];
            for (var index = 0; index < typed.Length; index++)
                typed[index] = materialize(values[index])!;
            return result(typed);
        }, isDirectRowArray, SnapshotQueryTypes());
    }

    /// <summary>Filters a focused typed branch, retaining its binding for subsequent traversal or projection.</summary>
    /// <typeparam name="TNode">Input node type.</typeparam>
    /// <typeparam name="T">Focused row type.</typeparam>
    /// <param name="input">Branch owned by this session.</param>
    /// <param name="predicate">Canonical predicate over the focused row.</param>
    /// <returns>A filtered branch retaining its typed binding.</returns>
    /// <exception cref="ArgumentException">The branch belongs to another session.</exception>
    public RelationQueryExpressionBoundNode<FilterQueryNode, T> Where<TNode, T>(
        RelationQueryExpressionBoundNode<TNode, T> input, Expression<Func<T, bool>> predicate)
        where TNode : LogicalQueryNode where T : notnull
    {
        ArgumentNullException.ThrowIfNull(input);
        var filtered = Filter(input.Node, predicate, input.Binding);
        return new(filtered, input.Binding, input.RelationRoot);
    }

    /// <summary>
    /// Limits a focused typed branch to its first <paramref name="count"/> rows, retaining its binding.
    /// </summary>
    /// <remarks>
    /// Lowers to a canonical offset page with no offset, so callers do not construct page definitions directly.
    /// </remarks>
    /// <typeparam name="TNode">Input node type.</typeparam>
    /// <typeparam name="T">Focused row type.</typeparam>
    /// <param name="input">Branch owned by this session.</param>
    /// <param name="count">Maximum number of rows the branch yields; must be positive.</param>
    /// <returns>A paged branch retaining its typed binding.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="input"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is not positive.</exception>
    /// <exception cref="ArgumentException">The branch belongs to another session.</exception>
    public RelationQueryExpressionBoundNode<PageQueryNode, T> Take<TNode, T>(
        RelationQueryExpressionBoundNode<TNode, T> input, int count)
        where TNode : LogicalQueryNode where T : notnull
    {
        ArgumentNullException.ThrowIfNull(input);
        var paged = Page(input.Node, new OffsetPageDefinition(limit: count));
        return new(paged, input.Binding, input.RelationRoot);
    }
}


/// <summary>The complete flat result does not contain exactly one row.</summary>
public sealed class QueryCardinalityException : InvalidOperationException
{
    /// <summary>Creates a failure without disclosing row contents.</summary>
    public QueryCardinalityException() : base("The query requires exactly one matching row.") { }
}
