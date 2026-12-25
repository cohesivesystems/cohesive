using Cohesive.Authoring;
using System.Collections.Immutable;
using RelationId = Cohesive.Relations.Model.RelationId;
using System.Linq.Expressions;
using System.Reflection;
using Cohesive.Model.Expressions;
using Cohesive.Model.Serialization;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Execution;
using Cohesive.Relations.IR;
using Cohesive.Relations.Serialization;

namespace Cohesive.Relations.Authoring;

public sealed partial class RelationQueryExpressionAuthoring
{
    /// <summary>Starts a portable single-parent nested-result declaration; no CLR assembly callback is needed.</summary>
    /// <typeparam name="TResult">Nested result POCO.</typeparam>
    /// <returns>A registration-local builder; not safe for concurrent mutation.</returns>
    public NestedQueryResultSource<TResult> SingleOrDefault<TResult>() where TResult : class => new(this);

    /// <summary>Starts a flat projection whose rows are maintained together by the selected root identity.</summary>
    public NestedQueryResultSource<TRow> RowsByRoot<TRow>() where TRow : class => new(this);

    internal ClrAuthoringShape<T> ResultShape<T>() where T : notnull
    {
        var shape = Clr.Shape<T>(ShapeRoles.ValueObject, result: true);
        TrackShape(shape);
        return shape;
    }

    internal Expr ResultValue<A, B, V>(RelationQueryNodeHandle<LogicalQueryNode> node,
        RelationQueryExpressionValueBinding<A> first, RelationQueryExpressionValueBinding<B> second,
        Expression<Func<A, B, V>> value) where A : notnull where B : notnull
    {
        return ResultValue(node, [first, second], value);
    }

    internal Expr ResultValue(RelationQueryNodeHandle<LogicalQueryNode> node,
        IReadOnlyList<RelationQueryExpressionValueBinding> bindings, LambdaExpression value)
    {
        RequireBindingsVisible(node, bindings, nameof(bindings));
        // Outer joins make even a required field nullable. Preserve the entire
        // null-only fallback chain, including its original grouping.
        Expr Lower(Expression body) =>
            body is BinaryExpression { NodeType: ExpressionType.Coalesce, Conversion: null } fallback
                ? Expr.Coalesce(Lower(fallback.Left), Lower(fallback.Right))
                : lowerer.LowerValue(Expression.Lambda(body, value.Parameters),
                    bindings, "nested-result/field").RequireValue().Value;
        return Lower(value.Body);
    }

    internal Expr ResultValue<T>(RelationQueryNodeHandle<LogicalQueryNode> node,
        RelationQueryExpressionValueBinding<T> binding, LambdaExpression value) where T : notnull
    {
        RequireBindingVisible(node, binding, nameof(binding));
        return lowerer.LowerValue(value, [binding], "nested-result/field").RequireValue().Value;
    }
}

/// <summary>Source-selection stage: only From is available before a joined branch is chosen.</summary>
/// <typeparam name="TResult">Nested result type.</typeparam>
public sealed class NestedQueryResultSource<TResult> where TResult : class
{
    readonly RelationQueryExpressionAuthoring author;
    internal NestedQueryResultSource(RelationQueryExpressionAuthoring author) => this.author = author;

    /// <summary>Selects the complete rowset before declaring its parent key mapping.</summary>
    /// <typeparam name="TFocus">Rowset focus.</typeparam><param name="rows">Complete joined branch.</param>
    /// <returns>A key-selection stage, with no result fields available until the key is declared.</returns>
    /// <exception cref="ArgumentNullException">Rows are null.</exception>
    public NestedQueryResultRows<TResult> From<TFocus>(RelationQueryExpressionBoundNode<TFocus> rows) where TFocus : notnull
    {
        ArgumentNullException.ThrowIfNull(rows);
        return new(author, rows.StructuralNode);
    }

    /// <summary>Selects the joined branch and parent identity, enabling result mappings.</summary>
    /// <typeparam name="TFocus">Joined branch focus.</typeparam>
    /// <typeparam name="TParent">Parent value type.</typeparam>
    /// <param name="rows">Complete joined branch.</param>
    /// <param name="parent">Visible parent node or explicit binding.</param>
    /// <param name="key">Required ordinal string identity.</param>
    /// <returns>A fresh mapping stage; this source-selection stage retains no mutable result state.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The parent is foreign/not visible or the selector is invalid.</exception>
    public NestedQueryResultBuilder<TResult> From<TFocus, TParent>(RelationQueryExpressionBoundNode<TFocus> rows,
        IRelationQueryBinding<TParent> parent, Expression<Func<TParent, string>> key)
        where TFocus : notnull where TParent : notnull
    {
        ArgumentNullException.ThrowIfNull(rows);
        var result = new NestedQueryResultBuilder<TResult>(author);
        result.Initialize(rows.StructuralNode, parent, key);
        return result;
    }
}

/// <summary>Maps a parent grouping key and its result property together.</summary>
/// <typeparam name="TResult">Parent result type.</typeparam>
public sealed class NestedQueryResultRows<TResult> where TResult : class
{
    readonly RelationQueryExpressionAuthoring author;
    readonly RelationQueryNodeHandle<LogicalQueryNode> rows;
    internal NestedQueryResultRows(RelationQueryExpressionAuthoring author, RelationQueryNodeHandle<LogicalQueryNode> rows)
    { this.author = author; this.rows = rows; }

    /// <summary>Declares the grouping identity and its destination using one projection slot.</summary>
    /// <typeparam name="TParent">Source entity type.</typeparam>
    /// <param name="source">Visible parent node or binding.</param>
    /// <param name="key">Required ordinal string grouping identity.</param>
    /// <param name="target">Direct result property receiving that identity.</param>
    /// <returns>A fresh scalar and collection mapping builder.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">Source is foreign/not visible, or a selector is invalid.</exception>
    public NestedQueryResultBuilder<TResult> Key<TParent>(IRelationQueryBinding<TParent> source,
        Expression<Func<TParent, string>> key, Expression<Func<TResult, string>> target) where TParent : notnull
    {
        var result = new NestedQueryResultBuilder<TResult>(author);
        result.Initialize(rows, source, key);
        return result.Identity(target);
    }
}

/// <summary>Declares scalar parent fields and distinct ordered child collections, deriving raw projection slots.</summary>
/// <typeparam name="TResult">Nested result POCO; deserialized only after shared canonical assembly.</typeparam>
public sealed partial class NestedQueryResultBuilder<TResult> where TResult : class
{
    readonly RelationQueryExpressionAuthoring author;
    readonly ClrAuthoringShape<TResult> shape;
    internal ImmutableArray<RootedOperation> Operations { get; init; } = [];
    readonly List<FieldDefinition> slots = [];
    readonly List<RelationQueryProjectionAssignment> assignments = [];
    readonly List<QueryResultFieldMapping> fields = [];
    readonly List<QueryResultCollectionAssembly> collections = [];
    RelationQueryNodeHandle<LogicalQueryNode>? input;
    FieldPath identity;
    Expression<Func<TResult, string>>? identitySelector;
    RelationQueryBindingHandle root;
    bool built;

    internal NestedQueryResultBuilder(RelationQueryExpressionAuthoring author)
    {
        this.author = author;
        shape = author.ResultShape<TResult>();
    }

    internal void Initialize<TParent>(RelationQueryNodeHandle<LogicalQueryNode> rows,
        IRelationQueryBinding<TParent> parent, Expression<Func<TParent, string>> key)
        where TParent : notnull
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(key);
        input = rows;
        root = parent.Binding.Structural;
        identity = AddSlot(parent, key);
    }

    /// <summary>Maps the already selected parent identity into its public result property without a second projection slot.</summary>
    /// <param name="target">Direct string property receiving the identity selected by From.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException">Target is null.</exception>
    /// <exception cref="ArgumentException">Target is not a direct result property.</exception>
    /// <exception cref="InvalidOperationException">This builder is complete.</exception>
    public NestedQueryResultBuilder<TResult> Identity(Expression<Func<TResult, string>> target)
    {
        RequireMutable();
        identitySelector = target;
        fields.Add(new(identity, Target(shape, target)));
        return this;
    }

    /// <summary>Maps one parent field once; native projection and assembly both derive from this declaration.</summary>
    /// <typeparam name="TSource">Visible source type.</typeparam>
    /// <typeparam name="TValue">Scalar field type.</typeparam>
    /// <param name="target">Direct result property.</param>
    /// <param name="source">Visible source node or binding.</param>
    /// <param name="value">Canonical source expression.</param>
    /// <returns>This builder.</returns>
    public NestedQueryResultBuilder<TResult> Field<TSource, TValue>(Expression<Func<TResult, TValue>> target,
        IRelationQueryBinding<TSource> source, Expression<Func<TSource, TValue>> value) where TSource : notnull
    {
        var path = Target(shape, target);
        fields.Add(new(AddSlot(source, value), path));
        return this;
    }

    /// <summary>Map a scalar expression over two visible bindings, including null fallback.</summary>
    public NestedQueryResultBuilder<TResult> Field<A, B, V>(Expression<Func<TResult, V>> target,
        IRelationQueryBinding<A> first, IRelationQueryBinding<B> second, Expression<Func<A, B, V>> value)
        where A : notnull where B : notnull
    {
        var path = Target(shape, target);
        fields.Add(new(AddSlot(first, second, value), path));
        return this;
    }

    internal void MapField<TSource>(PropertyInfo target, IRelationQueryBinding<TSource> source, LambdaExpression value)
        where TSource : notnull =>
        fields.Add(new(AddSlot(source, value), shape.ResolveMemberPath([target])));

    /// <summary>Declares distinct child objects ordered by ordinal identity; absent identities produce an empty collection.</summary>
    /// <typeparam name="TChild">Child result POCO.</typeparam>
    /// <typeparam name="TSource">Source owning the child identity.</typeparam>
    /// <param name="target">Direct collection result property.</param>
    /// <param name="source">Visible child node or binding.</param>
    /// <param name="key">Child identity; missing/null denotes an absent outer-joined child.</param>
    /// <param name="configure">Scalar child mappings.</param>
    /// <returns>This builder.</returns>
    public NestedQueryResultBuilder<TResult> Collection<TChild, TSource>(Expression<Func<TResult, IReadOnlyList<TChild>>> target,
        IRelationQueryBinding<TSource> source, Expression<Func<TSource, string>> key,
        Action<NestedQueryChildBuilder<TResult, TChild>> configure) where TChild : class where TSource : notnull
    {
        ArgumentNullException.ThrowIfNull(configure);
        var path = Target(shape, target);
        var childKey = AddSlot(source, key);
        var child = new NestedQueryChildBuilder<TResult, TChild>(this, author.ResultShape<TChild>(), childKey);
        configure(child);
        collections.Add(new(path, childKey, child.Complete()) { OrderBy = child.OrderField });
        return this;
    }

    /// <summary>Maps child grouping identity and its result property together, then declares remaining fields.</summary>
    /// <typeparam name="TChild">Child result type.</typeparam><typeparam name="TSource">Child source type.</typeparam>
    /// <param name="target">Direct collection property.</param><param name="source">Visible child node or binding.</param>
    /// <param name="key">Child grouping key; absent keys produce no child.</param>
    /// <param name="identity">Direct child property receiving the key, without another projection slot.</param>
    /// <param name="configure">Remaining child fields.</param><returns>This builder.</returns>
    /// <exception cref="ArgumentNullException">A selector or callback is null.</exception>
    /// <exception cref="ArgumentException">A selector or source is invalid.</exception>
    /// <exception cref="InvalidOperationException">This builder is complete.</exception>
    public NestedQueryResultBuilder<TResult> Collection<TChild, TSource>(Expression<Func<TResult, IReadOnlyList<TChild>>> target,
        IRelationQueryBinding<TSource> source, Expression<Func<TSource, string>> key,
        Expression<Func<TChild, string>> identity, Action<NestedQueryChildBuilder<TResult, TChild>> configure)
        where TChild : class where TSource : notnull
    {
        ArgumentNullException.ThrowIfNull(configure);
        _ = Target(author.ResultShape<TChild>(), identity);
        return Collection(target, source, key, child => { child.Identity(identity); configure(child); });
    }

    /// <summary>Freezes the canonical raw query and its portable assembly metadata into one typed declaration.</summary>
    /// <typeparam name="TInput">Single invocation parameter type.</typeparam>
    /// <param name="id">Stable query identity.</param>
    /// <param name="name">Query name.</param>
    /// <param name="parameter">The branch's single invocation parameter.</param>
    /// <returns>A typed query returning null for no parent.</returns>
    /// <exception cref="ArgumentException">The parameter is foreign/additional, or assembly mappings conflict.</exception>
    /// <exception cref="InvalidOperationException">The builder is complete.</exception>
    public RelationQuery<TInput, TResult?> Build<TInput>(QueryId id, QueryName name, RelationQueryExpressionParameter<TInput> parameter)
    {
        RequireMutable();
        ArgumentNullException.ThrowIfNull(parameter);
        if (!ReferenceEquals(parameter.Owner, author)) throw new ArgumentException("Foreign query parameter.", nameof(parameter));
        var (graph, projected, rows, assembly) = PrepareRows(id.Value);
        var definition = author.Structural.BuildQuery(id, name, [rows]).Definition with { Assembly = assembly };
        if (definition.Body.Parameters.Length != 1 || definition.Body.Parameters[0].Id != parameter.Id)
            throw new ArgumentException("Nested typed query requires exactly the supplied invocation parameter.", nameof(parameter));
        var request = new RelationQueryCompilationRequest(RelationQueryDocument.FromDefinition(definition),
            [.. author.ShapeDocuments, ShapeGraphDocument.FromGraph(graph)], author.CreateRelationshipCatalogDocument());
        var materialize = ObservationMaterializer.PrepareJsonValue<TResult>();
        built = true;
        return new(request, parameter.Id, values =>
        {
            var result = NestedQueryResultAssembler.Assemble(assembly, values);
            if (result.Kind == ObservationValueKind.Null) return null;
            if (!ObservationValidator.TryValidateAgainstShape(result, shape.Document.Graph.GetShape(shape.Id.ShapeId), out _, shape.Document.Graph))
                throw new InvalidOperationException("Nested result violates its declared output shape.");
            return materialize(result);
        }, sourceTypes: author.SnapshotQueryTypes(), nestedResultGraph: shape.Document.Graph);
    }

    /// <summary>Declares one parameter-free rooted relation, retaining the same portable nested-result mappings.</summary>
    /// <param name="id">Stable relation identity; its name defaults to this identity.</param>
    /// <returns>A typed relation from which keyed live reads and materialization hydration can be derived.</returns>
    /// <exception cref="ArgumentException">The key is not a direct root field, differs from the inferred page identity, or the declaration contains parameters.</exception>
    /// <exception cref="InvalidOperationException">This builder is complete.</exception>
    public RootedRelation<TResult> BuildRelation(RelationId id)
    {
        RequireMutable();
        var (graph, projected, _, assembly) = PrepareRows(id.Value);
        var definition = author.Structural.BuildRelation(id, new(id.Value), root, projected.Node,
            new(graph.Id, graph.Shapes[0].Id), RelationOutputMode.ManyPerRoot).Definition with { Assembly = assembly };
        var request = new RelationQueryCompilationRequest(RelationQueryDocument.FromDefinition(definition),
            [.. author.ShapeDocuments, ShapeGraphDocument.FromGraph(graph)], author.CreateRelationshipCatalogDocument());
        var validation = RelationQueryDefinitionValidator.Validate(definition);
        if (!validation.IsValid)
            throw new ArgumentException(string.Join("; ", validation.Diagnostics.Select(diagnostic =>
                $"{diagnostic.Code} at {diagnostic.Location}: {diagnostic.Message}")), nameof(id));
        var compilation = RelationQueryEvaluator.CompileRequest(request);
        if (!compilation.IsSuccessful)
            throw new ArgumentException(string.Join("; ", compilation.Diagnostics.Select(diagnostic =>
                $"{diagnostic.Code} at {diagnostic.Location}: {diagnostic.Message}")), nameof(id));
        // Check the shared identity convention without requiring in-memory placement for keyed reads.
        var plan = compilation.Plan!;
        var rootShape = plan.InputContract.Sources.Single(s => s.Role == RelationQuerySourceInputRole.RelationRoot).Shape;
        var graphSnapshot = plan.Provenance.ShapeDocuments.Single(d => d.Graph.Id == rootShape.GraphId).Graph;
        var projection = (ProjectQueryNode)definition.Body.Nodes.Single(n => n.Id == definition.Output.Node);
        if (RelationQueryInMemorySources.DefaultStringIdentity(graphSnapshot.GetShape(rootShape)) is { } pageIdentity
            && (RootedRelation<TResult>.RootKey(definition, projection) is not FieldExpr key
                || key.Path != FieldPath.FromField(pageIdentity)))
            throw new ArgumentException($"The root projection must use the page identity '{pageIdentity}'.", nameof(id));
        built = true;
        return new(compilation, author.SnapshotSourceTypes(plan)) { Operations = Operations };
    }

    /// <summary>Build a flat, parameter-free projection with a single declared root key.
    /// SQL publication and change-impact compilation use exactly the same nodes and scalar assignments.</summary>
    public RootedRowProjection<TResult> BuildRows(RelationId id)
    {
        RequireMutable();
        if (identitySelector is null || collections.Count != 0)
            throw new InvalidOperationException("Flat rows require one mapped root identity and scalar fields.");
        var mappedTargets = fields.Select(field => field.Target).ToHashSet();
        if (mappedTargets.Count != fields.Count || !mappedTargets.SetEquals(shape.Document.Graph.GetShape(shape.Id).Fields
            .Select(field => FieldPath.FromField(field.Name.Value))))
            throw new ArgumentException("Each flat output field must be mapped exactly once.");
        var mappings = fields.ToDictionary(field => field.Source, field => field.Target);
        var projected = author.Structural.Project(input!.Value, shape.Id,
            [.. assignments.Select(slot => new RelationQueryProjectionAssignment(mappings[slot.Target], slot.Value))]);
        var definition = author.Structural.BuildRelation(id, new(id.Value), root, projected.Node,
            shape.Id, RelationOutputMode.ManyPerRoot).Definition;
        if (definition.Body.Parameters.Length != 0)
            throw new ArgumentException("A persisted rooted projection must be parameter-free.", nameof(id));
        var rows = author.Structural.Rows(projected.Node);
        var query = new QueryDefinition(new(id.Value), new(id.Value), definition.Body,
            [new RowsQueryResultDefinition(rows.Id, projected.Node.Id)]);
        // Impact planning consumes a set of root identities; a flat target may publish multiple rows per identity.
        var rootShape = new QualifiedShapeId(new GraphId(id.Value + "/impact-root/v1"), new ShapeId("Root"));
        var rootGraph = new ShapeGraph(rootShape.GraphId, [new Shape(rootShape.ShapeId,
            [new FieldDefinition(new("id"), new ScalarTypeRef(ScalarTypeKind.String))])]);
        var keyPath = mappings[identity];
        definition = definition with { Assembly = new(rows.Id, rootShape, keyPath, [new(keyPath, FieldPath.FromField("id"))], []) };
        RelationQueryCompilationRequest Request(RelationQueryDefinition item) => new(
            RelationQueryDocument.FromDefinition(item), [.. author.ShapeDocuments, ShapeGraphDocument.FromGraph(rootGraph)],
            author.CreateRelationshipCatalogDocument());
        built = true;
        return new(Request(definition), Request(query), identitySelector, mappings[identity]);
    }

    (ShapeGraph Graph, RelationQueryBoundNodeHandle<ProjectQueryNode> Projected, RelationQueryResultHandle<RowsQueryResultDefinition> Rows, NestedQueryResultAssembly Assembly) PrepareRows(string id)
    {
        var rowShape = new QualifiedShapeId(new GraphId(id + "/result-slots/v1"), new ShapeId("Row"));
        // Named enum slots retain their declaration in the standalone row graph.
        var slotTypes = slots.Select(slot => slot.Type).OfType<NamedTypeRef>().Select(type => type.TypeId).ToHashSet();
        var graph = new ShapeGraph(rowShape.GraphId, [new Shape(rowShape.ShapeId, [.. slots])],
            [.. shape.Document.Graph.NamedTypes.Where(type => slotTypes.Contains(type.Id))]);
        var projected = author.Structural.Project(input!.Value, rowShape, [.. assignments]);
        var rows = author.Structural.Rows(projected.Node);
        var assembly = new NestedQueryResultAssembly(rows.Id, shape.Id, identity, [.. fields], [.. collections]);
        assembly.Validate(graph.Shapes[0], shape.Document.Graph);
        return (graph, projected, rows, assembly);
    }

    internal FieldPath AddSlot<TSource>(IRelationQueryBinding<TSource> source,
        LambdaExpression value) where TSource : notnull
    {
        RequireMutable();
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(value);
        return AddSlot(value.ReturnType, author.ResultValue(input!.Value, source.Binding, value));
    }

    internal FieldPath AddSlot<A, B, V>(IRelationQueryBinding<A> first,
        IRelationQueryBinding<B> second, Expression<Func<A, B, V>> value) where A : notnull where B : notnull
    {
        RequireMutable();
        ArgumentNullException.ThrowIfNull(value);
        return AddSlot<V>(author.ResultValue(input!.Value, first.Binding, second.Binding, value));
    }

    FieldPath AddSlot<TValue>(Expr expression) => AddSlot(typeof(TValue), expression);

    FieldPath AddSlot(Type type, Expr expression)
    {
        var name = "slot_" + slots.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var path = FieldPath.FromField(name);
        slots.Add(new(new(name), author.Clr.GetTypeRef(type), presence: FieldPresence.Optional, nullability: FieldNullability.Nullable));
        assignments.Add(new(path, expression));
        return path;
    }

    internal static FieldPath Target<T, TValue>(ClrAuthoringShape<T> shape, Expression<Func<T, TValue>> target) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.Body is not MemberExpression { Member: PropertyInfo property, Expression: ParameterExpression parameter }
            || parameter != target.Parameters[0]) throw new ArgumentException("A direct result property is required.", nameof(target));
        return shape.ResolveMemberPath([property]);
    }

    void RequireMutable()
    {
        if (built || input is null) throw new InvalidOperationException("Select the nested result source before mapping, and build only once.");
    }
}

/// <summary>Child scalar mappings owned by the enclosing nested query declaration.</summary>
/// <typeparam name="TResult">Parent result type.</typeparam>
/// <typeparam name="TChild">Child result type.</typeparam>
public sealed class NestedQueryChildBuilder<TResult, TChild> where TResult : class where TChild : class
{
    readonly NestedQueryResultBuilder<TResult> owner;
    readonly ClrAuthoringShape<TChild> shape;
    readonly FieldPath identity;
    readonly List<QueryResultFieldMapping> fields = [];
    bool completed;
    internal ImmutableArray<QueryResultFieldMapping> Complete()
    {
        completed = true;
        return fields.ToImmutableArray();
    }
    internal NestedQueryChildBuilder(NestedQueryResultBuilder<TResult> owner, ClrAuthoringShape<TChild> shape, FieldPath identity)
    { this.owner = owner; this.shape = shape; this.identity = identity; }

    internal FieldPath? OrderField { get; private set; }

    /// <summary>Sort by a mapped Int32 field ascending, breaking ties by ordinal child identity.</summary>
    public NestedQueryChildBuilder<TResult, TChild> OrderBy(Expression<Func<TChild, int>> key) => SetOrder(key);

    /// <summary>Sort by a mapped Int64 field ascending, breaking ties by ordinal child identity.</summary>
    public NestedQueryChildBuilder<TResult, TChild> OrderBy(Expression<Func<TChild, long>> key) => SetOrder(key);

    NestedQueryChildBuilder<TResult, TChild> SetOrder<TKey>(Expression<Func<TChild, TKey>> key)
    {
        if (completed || OrderField is not null)
            throw new InvalidOperationException("Specify child order once during collection configuration.");
        OrderField = NestedQueryResultBuilder<TResult>.Target(shape, key);
        return this;
    }

    /// <summary>Maps the collection's selected identity without repeating its expression or projection slot.</summary>
    /// <param name="target">Direct string child property receiving the collection identity.</param>
    /// <returns>This child builder.</returns>
    /// <exception cref="ArgumentNullException">Target is null.</exception>
    /// <exception cref="ArgumentException">Target is not a direct child property.</exception>
    /// <exception cref="InvalidOperationException">Child configuration is complete.</exception>
    public NestedQueryChildBuilder<TResult, TChild> Identity(Expression<Func<TChild, string>> target)
    {
        if (completed) throw new InvalidOperationException("Child mappings are already complete.");
        fields.Add(new(identity, NestedQueryResultBuilder<TResult>.Target(shape, target)));
        return this;
    }

    /// <summary>Map a child field over two visible bindings, including null fallback.</summary>
    public NestedQueryChildBuilder<TResult, TChild> Field<A, B, V>(Expression<Func<TChild, V>> target,
        IRelationQueryBinding<A> first, IRelationQueryBinding<B> second, Expression<Func<A, B, V>> value)
        where A : notnull where B : notnull
    {
        if (completed) throw new InvalidOperationException("Child mappings are already complete.");
        var path = NestedQueryResultBuilder<TResult>.Target(shape, target);
        fields.Add(new(owner.AddSlot(first, second, value), path));
        return this;
    }

    internal void MapField<TSource>(PropertyInfo target, IRelationQueryBinding<TSource> source, LambdaExpression value)
        where TSource : notnull =>
        fields.Add(new(owner.AddSlot(source, value), shape.ResolveMemberPath([target])));

    /// <summary>Maps a child field from a visible source expression.</summary>
    /// <typeparam name="TSource">Visible source type.</typeparam>
    /// <typeparam name="TValue">Scalar field type.</typeparam>
    /// <param name="target">Direct child property.</param>
    /// <param name="source">Visible source node or binding.</param>
    /// <param name="value">Canonical value expression.</param>
    /// <returns>This child builder.</returns>
    public NestedQueryChildBuilder<TResult, TChild> Field<TSource, TValue>(Expression<Func<TChild, TValue>> target,
        IRelationQueryBinding<TSource> source, Expression<Func<TSource, TValue>> value) where TSource : notnull
    {
        if (completed) throw new InvalidOperationException("Child mappings are already complete.");
        var path = NestedQueryResultBuilder<TResult>.Target(shape, target);
        fields.Add(new(owner.AddSlot(source, value), path));
        return this;
    }
}
