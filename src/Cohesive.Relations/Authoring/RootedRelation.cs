using System.Collections.Immutable;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Diagnostics;
using Cohesive.Relations.Observability;
using Cohesive.Relations.Serialization;

namespace Cohesive.Relations.Authoring;

/// <summary>A rooted row relation with portable per-root nested-result assembly.</summary>
/// <typeparam name="TResult">CLR projection of the declared nested result shape.</typeparam>
/// <remarks>The retained relation is the shared definition. Keyed queries add only invocation selection;
/// neither path owns a second set of joins, filters or field mappings.</remarks>
public sealed class RootedRelation<TResult> where TResult : class
{
    readonly ImmutableDictionary<Type, QualifiedShapeId> sourceTypes;
    readonly Lazy<Func<ObservationValue, TResult?>> materializer = new(ObservationMaterializer.PrepareJsonValue<TResult>);

    internal RootedRelation(RelationQueryCompilationResult compilation, ImmutableDictionary<Type, QualifiedShapeId> sourceTypes)
    {
        Definition = compilation.Request;
        Plan = compilation.Plan!;
        this.sourceTypes = sourceTypes;
    }

    /// <summary>Validated plan retained from nested result authoring.</summary>
    public CompiledRelationQueryPlan Plan { get; }

    /// <summary>Evaluates a finite root batch using indexed snapshots of related collections.</summary>
    /// <typeparam name="TRoot">Root row type matching the declared source.</typeparam>
    /// <param name="roots">Complete roots with distinct string identities.</param>
    /// <param name="configure">Binds acquired sources and optionally configures identity and gap policy.</param>
    /// <param name="maximumRows">Positive snapshot and execution bound.</param>
    /// <param name="cancellationToken">Cancels root admission and execution.</param>
    /// <returns>The canonical outcome with evidence and diagnostics, including unsuccessful evaluations.</returns>
    /// <exception cref="ArgumentNullException">Roots or the callback are null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The bound is not positive.</exception>
    /// <exception cref="ArgumentException">A row, identity or binding is invalid.</exception>
    /// <exception cref="InvalidOperationException">Placement is unsupported or a required collection is unbound.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<RelationQueryEvaluationOutcome> EvaluateInMemoryAsync<TRoot>(
        IEnumerable<TRoot> roots, Action<RelationQueryInMemorySources> configure,
        int maximumRows = (int)RelationQueryEvaluator.DefaultMaximumRootRows,
        CancellationToken cancellationToken = default) where TRoot : notnull
    {
        ArgumentNullException.ThrowIfNull(roots);
        var (_, evaluator) = Bind(configure, maximumRows, cancellationToken, prepareScalarReaders: false);
        var field = evaluator.RequireRootIdentityField(Definition, nameof(configure));
        var evaluation = new RelationQueryEvaluationBuilder(Definition, new(Guid.NewGuid().ToString("N")))
            .SupplyByIdentityField(roots, field, cancellationToken).Build();
        return evaluator.EvaluateAsync(evaluation, cancellationToken);
    }

    /// <summary>Maps finite in-memory inputs to nested DTOs, retaining the admitted snapshot for detailed evaluation.</summary>
    /// <typeparam name="TRoot">Root row type matching the declared source.</typeparam>
    /// <param name="roots">Complete roots with unique string identities.</param>
    /// <param name="configure">Binds the acquired collections and optional gap policy once for this call.</param>
    /// <param name="maximumRows">Positive admission and execution bound.</param>
    /// <param name="cancellationToken">Cancels admission or mapping.</param>
    /// <returns>Mapped rows and access to the canonical outcome for the same evaluation identity.
    /// An unsuccessful canonical evaluation returns no mapped rows.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">A binding, root or identity is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The bound is not positive.</exception>
    /// <exception cref="InvalidOperationException">Sources or output values violate their contracts.</exception>
    /// <exception cref="OperationCanceledException">Mapping was cancelled.</exception>
    public ValueTask<RootedMappingResult<TResult>> MapInMemoryAsync<TRoot>(
        IEnumerable<TRoot> roots, Action<RelationQueryInMemorySources> configure,
        int maximumRows = (int)RelationQueryEvaluator.DefaultMaximumRootRows,
        CancellationToken cancellationToken = default) where TRoot : notnull =>
        MapCore(roots, configure, false, null, maximumRows, cancellationToken);

    /// <summary>Maps represented roots in supplied order, optionally ordering their child DTOs.</summary>
    /// <typeparam name="TRoot">CLR type of the supplied roots.</typeparam>
    /// <param name="roots">Finite roots with distinct string identities, enumerated once.</param>
    /// <param name="configure">Binds the acquired collections and gap policy.</param>
    /// <param name="integerChildOrderField">Optional wire name of a non-nullable signed integer field in the sole
    /// child collection. Items sort ascending by its numeric value, then by ordinal child identity.
    /// Omitting it preserves canonical child order.</param>
    /// <param name="maximumRows">Positive admission and execution bound.</param>
    /// <param name="cancellationToken">Cancels admission or mapping.</param>
    /// <returns>Ordered DTOs on success and canonical detailed evidence for the same frozen inputs.</returns>
    /// <exception cref="ArgumentException">The order field, inputs or bindings violate their contracts.</exception>
    /// <exception cref="ArgumentNullException">Roots or configuration are null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The bound is not positive.</exception>
    /// <exception cref="InvalidOperationException">Placement or mapped values violate the relation contract.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public ValueTask<RootedMappingResult<TResult>> MapInInputOrderAsync<TRoot>(
        IEnumerable<TRoot> roots, Action<RelationQueryInMemorySources> configure, string? integerChildOrderField = null,
        int maximumRows = (int)RelationQueryEvaluator.DefaultMaximumRootRows,
        CancellationToken cancellationToken = default) where TRoot : notnull =>
        MapCore(roots, configure, true, integerChildOrderField, maximumRows, cancellationToken);

    async ValueTask<RootedMappingResult<TResult>> MapCore<TRoot>(
        IEnumerable<TRoot> roots, Action<RelationQueryInMemorySources> configure, bool inputOrder,
        string? integerChildOrderField, int maximumRows, CancellationToken cancellationToken) where TRoot : notnull
    {
        ArgumentNullException.ThrowIfNull(roots);
        if (integerChildOrderField is not null) ValidateChildOrderField(integerChildOrderField);
        var (sources, evaluator) = Bind(configure, maximumRows, cancellationToken, prepareScalarReaders: true);
        var id = new RelationQueryEvaluationId(Guid.NewGuid().ToString("N"));
        var identityField = evaluator.RequireRootIdentityField(Definition, nameof(configure));
        var admit = RootedInputAdmission<TRoot>.Prepare(sources.RootShape);
        var capacity = roots.TryGetNonEnumeratedCount(out var count) ? Math.Min(count, maximumRows) : 0;
        List<(string Id, Observation Value)> snapshot = new(capacity);
        HashSet<string> identities = new(capacity, StringComparer.Ordinal);
        foreach (var row in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = admit(row);
            _ = value.TryGetField(identityField, out var key);
            var identity = RelationQueryEvaluationBuilder.RequireRootIdentity(key, identityField);
            if (!identities.Add(identity))
                throw new ArgumentException("Supplied roots cannot repeat an observation identity.", nameof(roots));
            snapshot.Add((identity, value));
        }
        if (!inputOrder) snapshot.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));

        Task<RelationQueryEvaluationOutcome> Evaluate(CancellationToken token)
        {
            var evaluation = new RelationQueryEvaluationBuilder(Definition, id)
                .Supply(snapshot.Select(row => RelationQuerySuppliedRoot.FromObservation(row.Id, row.Value))).Build();
            return evaluator.EvaluateAsync(evaluation, token).AsTask();
        }

        if (sources.UsesDefaultPlacement
            && ReferenceEquals(sources.GapPolicy, RelationRequirementGapPolicy.OptionalNull)
            && !RelationQueryTelemetryRuntime.IsSourceReadEnabled
            && !RelationQueryTelemetryRuntime.IsInterpretationEnabled
            && !RelationQueryTelemetryRuntime.IsDtoMappingEnabled
            && RootedMappingKernel<TResult>.For(Plan) is { } kernel
            && kernel.TryMap(snapshot, sources, maximumRows, cancellationToken, ToDto, integerChildOrderField, out var rows))
        {
            return new(rows, id, () => Evaluate(CancellationToken.None));
        }

        var outcome = await Evaluate(cancellationToken).ConfigureAwait(false);
        return new(outcome.IsSuccessful
            ? MaterializeCore(outcome, cancellationToken, inputOrder ? snapshot : null, integerChildOrderField)
            : [], outcome);
    }

    void ValidateChildOrderField(string integerChildOrderField)
    {
        var assembly = ((RelationDefinition)Plan.Definition).Assembly!;
        if (assembly.Collections is [var collection])
        {
            var graph = Plan.Provenance.ShapeDocuments.Single(document => document.Graph.Id == assembly.Shape.GraphId).Graph;
            var parent = graph.GetShape(assembly.Shape.ShapeId);
            var field = parent.GetField(collection.Target.Segments[0].Segment!);
            var element = field.Type is ArrayTypeRef array ? array.ElementType : field.Type;
            if (element is NamedTypeRef named && graph.GetType(named.TypeId) is TypeDefinition.Structural child
                && child.Fields.Any(member => member.Name.Value == integerChildOrderField
                    && member.Cardinality == FieldCardinality.Single && member.Nullability == FieldNullability.NonNullable
                    && member.Type is ScalarTypeRef { Kind: ScalarTypeKind.Int32 or ScalarTypeKind.Int64 }))
                return;
        }
        throw new ArgumentException("Child ordering requires a non-nullable signed integer field in the sole child collection.",
            nameof(integerChildOrderField));
    }

    (RelationQueryInMemorySources, RelationQueryInMemorySources.BoundEvaluator) Bind(
        Action<RelationQueryInMemorySources> configure, int maximumRows, CancellationToken cancellationToken,
        bool prepareScalarReaders)
    {
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRows);
        cancellationToken.ThrowIfCancellationRequested();
        var sources = new RelationQueryInMemorySources(Plan, sourceTypes, maximumRows, prepareScalarReaders);
        configure(sources);
        return (sources, sources.Build(Definition));
    }

    /// <summary>Assembles one typed nested result per represented root in canonical order.</summary>
    /// <param name="outcome">Successful evaluation of this exact definition.</param>
    /// <param name="cancellationToken">Cancels assembly between rows.</param>
    /// <returns>Owned results, excluding roots removed by relation filters.</returns>
    /// <exception cref="ArgumentNullException">The outcome is null.</exception>
    /// <exception cref="ArgumentException">The outcome belongs to another definition.</exception>
    /// <exception cref="InvalidOperationException">Evaluation failed or assembled values violate the result contract.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public TResult[] Materialize(RelationQueryEvaluationOutcome outcome, CancellationToken cancellationToken = default) =>
        MaterializeCore(outcome, cancellationToken, null, null);

    TResult[] MaterializeCore(RelationQueryEvaluationOutcome outcome, CancellationToken cancellationToken,
        List<(string Id, Observation Value)>? inputOrder, string? childOrderField)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (!ReferenceEquals(Definition, outcome.Evaluation.Compilation))
            throw new ArgumentException("The evaluation belongs to a different relation.", nameof(outcome));
        if (!outcome.IsSuccessful || outcome.Result?.Relation is not { } relation)
            throw new InvalidOperationException("Nested materialization requires successful relation evaluation.");
        var assembly = ((RelationDefinition)Definition.DefinitionDocument.Definition).Assembly!;
        var rows = NestedQueryResultAssembler.AssembleRoots(assembly, relation.Rows, cancellationToken);
        var graph = Definition.ShapeDocuments.Single(snapshot => snapshot.Graph.Id == assembly.Shape.GraphId).Graph;
        var shape = graph.GetShape(assembly.Shape.ShapeId);
        if (inputOrder is not null && rows.Length > 1)
        {
            var byIdentity = rows.ToDictionary(row => row.Root!.ObservationIdentity!, StringComparer.Ordinal);
            var ordered = ImmutableArray.CreateBuilder<RelationQueryOutputRow>(rows.Length);
            foreach (var root in inputOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (byIdentity.TryGetValue(root.Id, out var row)) ordered.Add(row);
            }
            rows = ordered.MoveToImmutable();
        }
        var results = new TResult[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ObservationValidator.TryValidateAgainstShape(rows[i].Value, shape, out _, graph))
                throw new InvalidOperationException("Nested result violates the relation's declared output shape.");
            var value = rows[i].Value;
            if (childOrderField is not null)
            {
                var collection = assembly.Collections[0].Target;
                value.TryGetField(collection, out var items);
                // Canonical assembly has already deduplicated and sorted by ordinal child identity.
                // Stable numeric ordering retains that tie breaker even when identity is not projected.
                if (items.Array.Length > 1)
                    value = value.WithField(collection, ObservationValue.FromArray([.. items.Array.OrderBy(item =>
                        item.GetProperty(childOrderField).GetInt64())]));
            }
            results[i] = ToDto(value);
        }
        return results;
    }

    TResult ToDto(ObservationValue value) => materializer.Value(value)
        ?? throw new InvalidOperationException("A nested relation result cannot be null.");

    /// <summary>Canonical parameter-free relation, shape snapshots and relationships used for hydration.</summary>
    public RelationQueryCompilationRequest Definition { get; }

    /// <summary>Derives a keyed live read without changing the relation's joins, filters or result assembly.</summary>
    /// <param name="id">Stable identity of the derived query.</param>
    /// <returns>A query returning null for an absent or filtered root.</returns>
    /// <exception cref="ArgumentException">A generated identity collides with a declaration.</exception>
    public RelationQuery<string, TResult?> ReadById(QueryId id)
    {
        var relation = (RelationDefinition)Definition.DefinitionDocument.Definition;
        var assembly = relation.Assembly!;
        var projection = (ProjectQueryNode)relation.Body.Nodes.Single(node => node.Id == relation.Output.Node);
        var key = projection.Assignments.Single(assignment => assignment.Target == assembly.Identity).Value;
        // BuildRelation admits the complete immutable request, including root key shape and graph structure.
        var source = relation.Body.Nodes.OfType<SourceQueryNode>().Single(node => node.Binding == relation.RootBinding);
        QueryNodeId scanId = new(id.Value + "/root-source");
        if (relation.Body.Nodes.Any(node => node.Id == scanId))
            throw new ArgumentException("Derived root-source identity collides with the relation graph.", nameof(id));
        QueryParameterId parameter = new("rootId");
        // Keep the old source-node identity on the filter so every downstream edge is preserved.
        var body = new LogicalQueryDefinition(
            [.. relation.Body.Nodes.Where(node => node.Id != source.Id), source with { Id = scanId },
                new FilterQueryNode(source.Id, scanId, new BinaryExpr(BinaryOperator.Eq, key, new ParameterExpr(parameter.Value)))],
            [new(parameter, new ScalarTypeRef(ScalarTypeKind.String))]);
        var query = new QueryDefinition(id, new(id.Value), body, [new RowsQueryResultDefinition(assembly.Result, projection.Id)])
        { Assembly = assembly };
        var document = RelationQueryDocument.FromDefinition(query, new(
            origin: DocumentOrigin.Generated,
            sourceUri: "cohesive-relation://" + Uri.EscapeDataString(relation.Id.Value) + "/" + Definition.DefinitionDocument.DefinitionFingerprint.Value,
            producer: "cohesive.relations/rooted-keyed-read", producerVersion: "1"));
        var request = new RelationQueryCompilationRequest(document, Definition.ShapeDocuments, Definition.RelationshipCatalogDocument);
        var materialize = ObservationMaterializer.PrepareJsonValue<TResult>();
        var resultGraph = Definition.ShapeDocuments.Single(snapshot => snapshot.Graph.Id == assembly.Shape.GraphId).Graph;
        return new(request, parameter, rows =>
        {
            var result = NestedQueryResultAssembler.Assemble(assembly, rows);
            if (result.Kind == ObservationValueKind.Null) return null;
            if (!ObservationValidator.TryValidateAgainstShape(result, resultGraph.GetShape(assembly.Shape.ShapeId), out _, resultGraph))
                throw new InvalidOperationException("Nested result violates the relation's declared output shape.");
            return materialize(result);
        });
    }
}

/// <summary>A flat row projection and its impact authority, derived from one rooted node graph.</summary>
public sealed class RootedRowProjection<TRow> where TRow : class
{
    internal RootedRowProjection(RelationQueryCompilationRequest relation, RelationQueryCompilationRequest rows,
        System.Linq.Expressions.Expression<Func<TRow, string>> key, FieldPath keyField) =>
        (Relation, Rows, Key, KeyField) = (relation, rows, key, keyField);

    /// <summary>Canonical parameter-free relation used for impact planning.</summary>
    public RelationQueryCompilationRequest Relation { get; }
    /// <summary>Rows query sharing the complete relation body.</summary>
    public RelationQueryCompilationRequest Rows { get; }
    /// <summary>Typed projected root identity for lookup and replacement.</summary>
    public System.Linq.Expressions.Expression<Func<TRow, string>> Key { get; }
    /// <summary>Canonical output path bound by the typed key declaration.</summary>
    public FieldPath KeyField { get; }
}
