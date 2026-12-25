using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Cohesive.Model.Expressions;
using Cohesive.Execution;
using Cohesive.Relations.Model;

namespace Cohesive.Relations.IR;

/// <summary>
/// Describes whether a query parameter declares a persisted fallback value.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum QueryParameterDefaultKind
{
    /// <summary>No fallback is declared; an omitted optional parameter remains absent.</summary>
    None = 0,

    /// <summary>
    /// A fallback is declared. The corresponding value may be an explicit
    /// <see cref="ObservationValue.Null"/>.
    /// </summary>
    Value = 1
}

/// <summary>
/// Declares one parameter accepted by a persisted logical query definition.
/// Runtime parameter values belong to a separate invocation.
/// </summary>
public sealed record QueryParameterDefinition
{
    /// <summary>Creates a query parameter declaration.</summary>
    /// <param name="id">Stable parameter identifier.</param>
    /// <param name="type">Semantic parameter type.</param>
    /// <param name="presence">Whether an invocation must provide the parameter.</param>
    /// <param name="defaultValue">
    /// Fallback used when an optional parameter is omitted. CLR <see langword="null"/> or
    /// <see cref="ObservationValue.Undefined"/> means no effective fallback;
    /// <see cref="ObservationValue.Null"/> declares an explicit null fallback.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="presence"/> is <see cref="FieldPresence.Required"/> and
    /// <paramref name="defaultValue"/> declares a non-undefined fallback.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="presence"/> is unsupported.</exception>
    public QueryParameterDefinition(
        QueryParameterId id,
        TypeRef type,
        FieldPresence presence = FieldPresence.Required,
        ObservationValue? defaultValue = null)
        : this(
            id,
            type,
            presence,
            defaultValue is { Kind: not ObservationValueKind.Undefined }
                ? QueryParameterDefaultKind.Value
                : QueryParameterDefaultKind.None,
            defaultValue)
    {
    }

    /// <summary>Creates a query parameter declaration from its persisted default-value representation.</summary>
    /// <param name="id">Stable parameter identifier.</param>
    /// <param name="type">Semantic parameter type.</param>
    /// <param name="presence">Whether an invocation must provide the parameter.</param>
    /// <param name="defaultKind">
    /// Whether a fallback is declared. This discriminator distinguishes no fallback from an explicit null fallback.
    /// </param>
    /// <param name="defaultValue">
    /// Persisted fallback value when <paramref name="defaultKind"/> is
    /// <see cref="QueryParameterDefaultKind.Value"/>. CLR <see langword="null"/> is normalized to
    /// <see cref="ObservationValue.Null"/>. When <paramref name="defaultKind"/> is
    /// <see cref="QueryParameterDefaultKind.None"/>, CLR <see langword="null"/> or
    /// <see cref="ObservationValue.Undefined"/> is normalized to no fallback.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="presence"/> is <see cref="FieldPresence.Required"/> and
    /// <paramref name="defaultKind"/> is <see cref="QueryParameterDefaultKind.Value"/>;
    /// <paramref name="defaultKind"/> is <see cref="QueryParameterDefaultKind.None"/> and
    /// <paramref name="defaultValue"/> contains a value; or <paramref name="defaultKind"/> is
    /// <see cref="QueryParameterDefaultKind.Value"/> and <paramref name="defaultValue"/> is
    /// <see cref="ObservationValue.Undefined"/>.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="presence"/> or <paramref name="defaultKind"/> is unsupported.
    /// </exception>
    [JsonConstructor]
    public QueryParameterDefinition(
        QueryParameterId id,
        TypeRef type,
        FieldPresence presence,
        QueryParameterDefaultKind defaultKind,
        ObservationValue? defaultValue = null)
    {
        if (!Enum.IsDefined(presence))
            throw new ArgumentOutOfRangeException(nameof(presence), presence, "Unsupported parameter presence.");
        if (!Enum.IsDefined(defaultKind))
            throw new ArgumentOutOfRangeException(nameof(defaultKind), defaultKind, "Unsupported parameter default kind.");
        if (defaultKind == QueryParameterDefaultKind.None
            && defaultValue is { Kind: not ObservationValueKind.Undefined })
        {
            throw new ArgumentException(
                "A parameter without a declared default cannot contain a default value.",
                nameof(defaultValue));
        }
        if (defaultKind == QueryParameterDefaultKind.Value
            && defaultValue is { Kind: ObservationValueKind.Undefined })
        {
            throw new ArgumentException(
                "An explicit parameter default cannot be undefined.",
                nameof(defaultValue));
        }
        if (presence == FieldPresence.Required && defaultKind == QueryParameterDefaultKind.Value)
            throw new ArgumentException("A required parameter cannot declare a default value.", nameof(defaultValue));

        Id = id;
        Type = Guard.RequireNotNull(type);
        Presence = presence;
        DefaultKind = defaultKind;
        DefaultValue = defaultKind == QueryParameterDefaultKind.Value
            ? defaultValue ?? ObservationValue.Null
            : null;
    }

    /// <summary>Stable parameter identifier referenced by <see cref="ParameterExpr"/>.</summary>
    public QueryParameterId Id { get; init; }

    /// <summary>Semantic parameter type.</summary>
    public TypeRef Type { get; init; }

    /// <summary>Whether a runtime invocation must provide the parameter.</summary>
    public FieldPresence Presence { get; init; }

    /// <summary>
    /// Whether a persisted fallback is declared. Canonical writers always emit this discriminator to
    /// preserve the distinction between no fallback and an explicit null fallback. The portable v1
    /// reader also accepts its omission in legacy documents using the documented compatibility rule.
    /// </summary>
    public QueryParameterDefaultKind DefaultKind { get; init; }

    /// <summary>
    /// Invocation fallback when <see cref="DefaultKind"/> is <see cref="QueryParameterDefaultKind.Value"/>.
    /// <see cref="ObservationValue.Null"/> represents an explicit null fallback; CLR <see langword="null"/>
    /// represents no fallback when <see cref="DefaultKind"/> is <see cref="QueryParameterDefaultKind.None"/>.
    /// </summary>
    public ObservationValue? DefaultValue { get; init; }

    /// <summary>
    /// Effective expression value contract after omission and default application. Any non-undefined
    /// default makes the effective value required, and only an explicit null default makes it nullable.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="Presence"/> or <see cref="DefaultKind"/> is unsupported.
    /// </exception>
    [JsonIgnore]
    public ValueContract EffectiveValueContract
    {
        get
        {
            if (!Enum.IsDefined(Presence))
                throw new ArgumentOutOfRangeException(nameof(Presence), Presence, "Unsupported parameter presence.");

            return new(
                Type,
                presence: DefaultKind switch
                {
                    QueryParameterDefaultKind.None => Presence,
                    QueryParameterDefaultKind.Value => FieldPresence.Required,
                    _ => throw new ArgumentOutOfRangeException(
                        nameof(DefaultKind),
                        DefaultKind,
                        "Unsupported parameter default kind.")
                },
                nullability: DefaultKind == QueryParameterDefaultKind.Value
                    && (DefaultValue ?? ObservationValue.Null).Kind == ObservationValueKind.Null
                    ? FieldNullability.Nullable
                    : FieldNullability.NonNullable);
        }
    }
}

/// <summary>
/// Portable logical node table shared by relation and query definitions.
/// </summary>
[LoweringOutput]
public sealed record LogicalQueryDefinition
{
    /// <summary>Creates a logical query definition.</summary>
    /// <param name="nodes">Logical query nodes indexed by stable identity.</param>
    /// <param name="parameters">Parameters referenced by semantic expressions.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="nodes"/> is default or empty, or <paramref name="nodes"/> or
    /// <paramref name="parameters"/> contains a <see langword="null"/> entry.
    /// </exception>
    public LogicalQueryDefinition(
        ImmutableArray<LogicalQueryNode> nodes,
        ImmutableArray<QueryParameterDefinition> parameters = default)
    {
        if (!nodes.IsDefault && nodes.Any(static node => node is null))
            throw new ArgumentException("Logical query nodes cannot contain null entries.", nameof(nodes));
        if (!parameters.IsDefault && parameters.Any(static parameter => parameter is null))
            throw new ArgumentException("Logical query parameters cannot contain null entries.", nameof(parameters));

        Nodes = nodes.IsDefault
            ? []
            : [.. nodes.OrderBy(static node => node.Id.Value, StringComparer.Ordinal)];
        Parameters = parameters.IsDefault
            ? []
            : [.. parameters.OrderBy(static parameter => parameter.Id.Value, StringComparer.Ordinal)];

        if (Nodes.IsDefaultOrEmpty)
            throw new ArgumentException("Logical query requires at least one node.", nameof(nodes));
    }

    /// <summary>Logical query nodes indexed by stable identity rather than declaration order.</summary>
    public ImmutableArray<LogicalQueryNode> Nodes { get; init; }

    /// <summary>Parameters referenced by semantic expressions in the logical query.</summary>
    public ImmutableArray<QueryParameterDefinition> Parameters { get; init; }
}

/// <summary>
/// Base portable definition for a relation or query.
/// </summary>
/// <remarks>
/// <para>
/// Relations and queries share the same logical node graph because both describe how shaped
/// values are filtered, joined, traversed, projected, aggregated, ordered, and paged. This
/// common representation allows the same compiler analysis, capability matching, optimization,
/// diagnostics, and backend lowering strategies to interpret either definition.
/// </para>
/// <para>
/// A relation describes a reusable semantic correspondence rooted in an input value. It declares
/// which source binding is the root, the shape and cardinality of the related output, and any
/// invariants that the correspondence must satisfy. Relations are therefore suitable for DTO
/// mapping, enrichment, hydration, denormalization, lineage analysis, and determining which
/// derived values may be affected when an input changes.
/// </para>
/// <para>
/// A query describes an independently invoked request for data. It exposes one or more named
/// result branches over the logical graph (such as rows and aggregations). Queries are therefore
/// suitable for retrieval, search, reporting, and aggregation across one or more sources.
/// </para>
/// <para>
/// The distinction is semantic rather than physical: neither definition chooses a database,
/// source placement, join algorithm, batching strategy, or execution runtime. Those decisions
/// belong to compilers, planners, and adapters interpreting this portable definition.
/// </para>
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = RelationQueryWireNames.DefinitionDiscriminator)]
[JsonDerivedType(typeof(RelationDefinition), RelationQueryWireNames.RelationDefinition)]
[JsonDerivedType(typeof(QueryDefinition), RelationQueryWireNames.QueryDefinition)]
[LoweringOutput]
public abstract record RelationQueryDefinition : IImmutableExecutionDefinition
{
    /// <summary>Creates a relation/query definition.</summary>
    /// <param name="body">Portable logical query body.</param>
    /// <exception cref="ArgumentNullException"><paramref name="body"/> is <see langword="null"/>.</exception>
    protected RelationQueryDefinition(LogicalQueryDefinition body)
    {
        Body = Guard.RequireNotNull(body);
    }

    /// <summary>Shared logical query body.</summary>
    public LogicalQueryDefinition Body { get; init; }

    /// <summary>Projects qualified source, intermediate and result shape dependencies from canonical query nodes.</summary>
    /// <returns>Distinct shape identities in deterministic order; field expressions and external function contracts are not included.</returns>
    public ImmutableArray<QualifiedShapeId> GetShapeDependencies()
    {
        var shapes = new HashSet<QualifiedShapeId>();
        foreach (var node in Body.Nodes)
        {
            switch (node)
            {
                case SourceQueryNode source: shapes.Add(source.Shape); break;
                case ProjectQueryNode projection: shapes.Add(projection.ResultShape); break;
                case AggregateQueryNode aggregate: shapes.Add(aggregate.ResultShape); break;
                case ExpandCollectionQueryNode { ItemShape: { } item }: shapes.Add(item); break;
            }
        }
        if (Assembly is { } assembly) shapes.Add(assembly.Shape);
        if (this is RelationDefinition relation) shapes.Add(relation.Output.Shape);
        return [.. shapes.OrderBy(s => s.GraphId.Value, StringComparer.Ordinal).ThenBy(s => s.ShapeId.Value, StringComparer.Ordinal)];
    }

    /// <summary>Projects referenced relationship identities from canonical traversal nodes.</summary>
    /// <returns>Distinct identities; catalog resolution supplies endpoint and field dependencies.</returns>
    public ImmutableArray<RelationshipId> GetRelationshipDependencies() =>
        [.. Body.Nodes.OfType<TraverseRelationshipQueryNode>().Select(n => n.Relationship).Distinct().OrderBy(r => r.Value, StringComparer.Ordinal)];

    /// <summary>Optional terminal nested-result assembly over raw rows; for a rooted relation it is applied independently per root.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NestedQueryResultAssembly? Assembly { get; init; }
}

/// <summary>
/// Number of output rows a relation may emit for each root.
/// </summary>
public enum RelationOutputMode
{
    /// <summary>Exactly one output is expected for every root.</summary>
    OnePerRoot = 0,

    /// <summary>At most one output may be emitted for every root.</summary>
    ZeroOrOnePerRoot = 1,

    /// <summary>Any number of outputs may be emitted for every root.</summary>
    ManyPerRoot = 2,

    /// <summary>Outputs are computed over the complete input set rather than individual roots.</summary>
    Set = 3
}

/// <summary>
/// Declares the semantic output of a relation definition.
/// </summary>
public sealed record RelationOutputDefinition
{
    /// <summary>Creates a relation output definition.</summary>
    /// <param name="node">Logical node producing output rows.</param>
    /// <param name="shape">Semantic shape of every output row.</param>
    /// <param name="mode">Output cardinality relative to relation roots.</param>
    /// <param name="key">Optional expression defining stable output identity.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is unsupported.</exception>
    public RelationOutputDefinition(
        QueryNodeId node,
        QualifiedShapeId shape,
        RelationOutputMode mode,
        Expr? key = null)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported relation output mode.");

        Node = node;
        Shape = shape;
        Mode = mode;
        Key = key;
    }

    /// <summary>Logical node producing output rows.</summary>
    public QueryNodeId Node { get; init; }

    /// <summary>Semantic shape of every output row.</summary>
    public QualifiedShapeId Shape { get; init; }

    /// <summary>Output cardinality relative to relation roots.</summary>
    [JsonRequired]
    public RelationOutputMode Mode { get; init; }

    /// <summary>Optional expression defining stable output identity.</summary>
    public Expr? Key { get; init; }
}

/// <summary>
/// Canonical, portable relation definition.
/// </summary>
[PortableJsonValue(JsonTypeKind.Object)]
public sealed record RelationDefinition : RelationQueryDefinition
{
    /// <summary>Creates a canonical relation definition.</summary>
    /// <param name="id">Stable relation identifier.</param>
    /// <param name="name">Human-readable relation name.</param>
    /// <param name="body">Portable logical query body.</param>
    /// <param name="rootBinding">Source binding whose values define rooted execution.</param>
    /// <param name="output">Relation output semantics.</param>
    /// <param name="invariants">Invariants validated for relation outputs.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="id"/>, <paramref name="name"/>, <paramref name="body"/>, or
    /// <paramref name="output"/> is <see langword="null"/>.
    /// </exception>
    public RelationDefinition(
        RelationId id,
        RelationName name,
        LogicalQueryDefinition body,
        ValueBindingId rootBinding,
        RelationOutputDefinition output,
        ImmutableArray<InvariantDefinition> invariants = default)
        : base(body)
    {
        Id = Guard.RequireNotNull(id);
        Name = Guard.RequireNotNull(name);
        RootBinding = rootBinding;
        Output = Guard.RequireNotNull(output);
        Invariants = invariants.IsDefault ? [] : invariants;
    }

    /// <summary>Stable relation identifier.</summary>
    public RelationId Id { get; init; }

    /// <summary>Human-readable relation name.</summary>
    public RelationName Name { get; init; }

    /// <summary>Source binding whose values define rooted execution.</summary>
    public ValueBindingId RootBinding { get; init; }

    /// <summary>Relation output semantics.</summary>
    public RelationOutputDefinition Output { get; init; }

    /// <summary>Per-root cardinality after optional nested-result assembly.</summary>
    [JsonIgnore]
    public RelationOutputMode EffectiveOutputMode => Assembly is null ? Output.Mode : RelationOutputMode.ZeroOrOnePerRoot;

    /// <summary>Target shape after optional nested-result assembly.</summary>
    [JsonIgnore]
    public QualifiedShapeId ValueShape => Assembly?.Shape ?? Output.Shape;

    /// <summary>Invariants validated for relation outputs.</summary>
    public ImmutableArray<InvariantDefinition> Invariants { get; init; }
}

/// <summary>
/// Base named result emitted by a canonical query definition.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = RelationQueryWireNames.ResultDiscriminator)]
[JsonDerivedType(typeof(RowsQueryResultDefinition), RelationQueryWireNames.RowsResult)]
[JsonDerivedType(typeof(AggregationQueryResultDefinition), RelationQueryWireNames.AggregationResult)]
public abstract record QueryResultDefinition
{
    /// <summary>Creates a named query result definition.</summary>
    /// <param name="id">Stable result identifier.</param>
    /// <param name="input">Logical node whose rows form this result.</param>
    protected QueryResultDefinition(QueryResultId id, QueryNodeId input)
    {
        Id = id;
        Input = input;
    }

    /// <summary>Stable result identifier.</summary>
    public QueryResultId Id { get; init; }

    /// <summary>Logical node whose rows form this result.</summary>
    public QueryNodeId Input { get; init; }
}

/// <summary>
/// Named row result branch.
/// </summary>
public sealed record RowsQueryResultDefinition : QueryResultDefinition
{
    /// <summary>Creates a row result definition.</summary>
    /// <param name="id">Stable result identifier.</param>
    /// <param name="input">Logical node whose rows form this result.</param>
    public RowsQueryResultDefinition(QueryResultId id, QueryNodeId input)
        : base(id, input)
    {
    }
}

/// <summary>
/// Named aggregation result branch.
/// </summary>
public sealed record AggregationQueryResultDefinition : QueryResultDefinition
{
    /// <summary>Creates an aggregation result definition.</summary>
    /// <param name="id">Stable result identifier.</param>
    /// <param name="input">Aggregate node whose rows form this result.</param>
    public AggregationQueryResultDefinition(QueryResultId id, QueryNodeId input)
        : base(id, input)
    {
    }
}

/// <summary>
/// Canonical, portable query definition. Runtime values and source placement belong to invocation.
/// </summary>
public sealed record QueryDefinition : RelationQueryDefinition
{
    /// <summary>Creates a canonical query definition.</summary>
    /// <param name="id">Stable query identifier.</param>
    /// <param name="name">Human-readable query name.</param>
    /// <param name="body">Portable logical query body.</param>
    /// <param name="results">Named row and aggregation result branches.</param>
    /// <exception cref="ArgumentNullException"><paramref name="body"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="results"/> is default or empty.</exception>
    public QueryDefinition(
        QueryId id,
        QueryName name,
        LogicalQueryDefinition body,
        ImmutableArray<QueryResultDefinition> results)
        : base(body)
    {
        Id = id;
        Name = name;
        Results = results.IsDefault
            ? []
            : [.. results.OrderBy(static result => result.Id.Value, StringComparer.Ordinal)];

        if (Results.IsDefaultOrEmpty)
            throw new ArgumentException("Query definition requires at least one result.", nameof(results));
    }

    /// <summary>Stable query identifier.</summary>
    public QueryId Id { get; init; }

    /// <summary>Human-readable query name.</summary>
    public QueryName Name { get; init; }

    /// <summary>Named row and aggregation result branches.</summary>
    public ImmutableArray<QueryResultDefinition> Results { get; init; }
}
