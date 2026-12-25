using Cohesive.Authoring;
using Cohesive.Relations.Diagnostics;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Cohesive.Model;
using Cohesive.Relations.Acquisition;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.IR;
using Cohesive.Relations.Model;
using Cohesive.Relations.Physical;
using Cohesive.Relations.Realization;
using Cohesive.Relations.Serialization;

namespace Cohesive.Relations.Execution;

/// <summary>Configures supplied roots and complete in-memory source sets for one prepared relation.</summary>
/// <remarks>Use during evaluator creation. Each binding selects one input by role and exact CLR shape.</remarks>
public sealed class RelationQueryInMemorySources
{
    const string Convention = "cohesive.relations/in-memory-sources/v1";
    static readonly RelationQueryTargetCapabilityProfile Profile = new(
        new("cohesive.relations/in-memory-source"), new(Convention),
        [RelationQueryDocument.CurrentSchemaVersion],
        [RelationQueryCompilationProvenance.CurrentCompilerProfile],
        [
            new(new("predicate"), new PrimitiveRelationQueryCapability(RelationQueryPrimitiveCapabilityKind.BatchedPredicateLookup)),
            new(new("lookup"), new PrimitiveRelationQueryCapability(RelationQueryPrimitiveCapabilityKind.BatchedKeyLookup)),
            new(new("reference"), new PrimitiveRelationQueryCapability(RelationQueryPrimitiveCapabilityKind.RelationshipReferenceRead)),
            new(new("enumerate"), new PrimitiveRelationQueryCapability(RelationQueryPrimitiveCapabilityKind.CompleteSetEnumeration)),
            new(new("project"), new PrimitiveRelationQueryCapability(RelationQueryPrimitiveCapabilityKind.FieldProjection)),
            new(new("identity"), new PrimitiveRelationQueryCapability(RelationQueryPrimitiveCapabilityKind.ObservationIdentityRead))
        ]);

    static readonly ConditionalWeakTable<RelationQueryCompilationRequest, DefaultPlacement> DefaultPlacements = new();

    readonly CompiledRelationQueryPlan plan;
    readonly ImmutableDictionary<Type, QualifiedShapeId> sourceTypes;
    readonly int maximumRows;
    RelationQueryPlacementBuilder? placement;
    readonly Dictionary<RelationQueryInputId, BoundSource> sources = [];
    readonly HashSet<RelationQueryInputId> ownerScopedInputs = [];
    HashSet<RelationQueryInputId>? correlated;
    readonly bool prepareScalarReaders;
    bool explicitPlacement;
    string? rootIdentityField;
    internal GraphShapeId RootShape => GetGraphShape(new(plan.InputContract.Sources.Single(s => s.Role == RelationQuerySourceInputRole.RelationRoot), null));
    internal string DefaultRootIdentity => DefaultIdentityField(new(plan.InputContract.Sources.Single(), null));
    internal RootedChangeRoute ChangeRoute(QualifiedShapeId shape)
    {
        var matches = BindingInputs.Where(input => input.Shape == shape).Take(2).ToArray();
        if (matches.Length != 1)
            throw new ArgumentException($"Shape '{shape}' must select exactly one change input.", nameof(shape));
        var input = matches[0];
        var direction = input.Traversal?.Input.Direction;
        var key = direction == RelationshipTraversalDirection.Inverse
            ? input.Traversal!.Definition.SourceReference
            : FieldPath.FromField(DefaultIdentityField(input));
        return new(input.Id, shape, direction, key);
    }

    internal Func<T, string> PrepareChangeKey<T>(QualifiedShapeId shape, bool root, FieldPath? ownerPath)
        where T : class
    {
        var input = FindInput(shape, root, "row");
        if (ownerPath is not { } path)
        {
            var field = DefaultIdentityField(input);
            var identity = RootedInputAdmission<T>.PrepareKeyField(GetGraphShape(input), FieldPath.FromField(field));
            return row => RelationQueryEvaluationBuilder.RequireRootIdentity(identity(row), field);
        }

        // Only an alternate owner can fall outside the live projection. Read that
        // path from the full image after the live route has validated every row.
        Func<T, ObservationValue> read = input.Traversal?.Definition.SourceReference == path
            ? RootedInputAdmission<T>.PrepareKeyField(GetGraphShape(input), path)
            : row => ObservationValue.FromObject(row).TryGetField(path, out var value) ? value : default;
        return row =>
        {
            var owner = read(row);
            if (owner.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(owner.String))
                throw new ArgumentException($"An inverse change requires its owner key at '{path}'.", nameof(row));
            return owner.String;
        };
    }

    HashSet<string>? pageIdentities;
    internal bool CompactSnapshots { get; init; }

    static string Owner(ObservationValue value, FieldPath path)
    {
        if (!value.TryGetField(path, out var owner)
            || owner.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(owner.String))
            throw new ArgumentException($"An inverse change requires its owner key at '{path}'.", "row");
        return owner.String;
    }

    string Identity(ObservationValue value, MemoryInput input)
    {
        var field = DefaultIdentityField(input);
        value.TryGetProperty(field, out var key);
        return RelationQueryEvaluationBuilder.RequireRootIdentity(key, field);
    }

    internal (string Key, string Id, ObservationValue Value) AdmitTraversal<T>(RootedChangeRoute route, T row) where T : class
    {
        var input = FindInput(route.Shape, false, nameof(row));
        var value = RootedInputAdmission<T>.PrepareValue(GetGraphShape(input))(row);
        var id = Identity(value, input);
        return (route.Direction == RelationshipTraversalDirection.Inverse ? Owner(value, route.Key) : id, id, value);
    }

    // Preserve the ordinary placement and canonical fallback, including when no keys were fetched.
    internal void SetAdmittedTraversal(RelationQueryInputId input,
        ImmutableArray<(string Id, ObservationValue Value)> rows) => sources[input] = new(new AdmittedRows(rows), null);

    internal bool UsesDefaultPlacement => !explicitPlacement;
    internal ImmutableArray<(string Id, ObservationValue Value)> Snapshot(RelationQueryInputId input) => sources[input].EvidenceRows();
    internal AdmittedRows PageRows(RelationQueryInputId input) => sources[input].PageRows;
    internal OwnerScopedChildIndex? BoundChildren(RelationQueryInputId input) => sources[input].Children;
    internal IRelationRequirementGapPolicy? GapPolicy { get; private set; }

    internal RelationQueryInMemorySources(CompiledRelationQueryPlan plan,
        ImmutableDictionary<Type, QualifiedShapeId> sourceTypes, int maximumRows, bool prepareScalarReaders = false)
    {
        foreach (var traversal in plan.InputContract.Traversals)
        {
            if ((traversal.Input.Direction == RelationshipTraversalDirection.Forward
                 && traversal.Cardinality != RelationshipTraversalCardinality.AtMostOne)
                || traversal.Definition.TargetKey is not ObservationIdentityRelationshipTargetKey)
                throw new InvalidOperationException($"Traversal '{traversal.Input.Traversal}' requires explicit placement. In-memory lookup requires observation identity targets and at most one target per forward reference.");
        }
        this.plan = plan;
        this.sourceTypes = sourceTypes;
        this.maximumRows = maximumRows;
        this.prepareScalarReaders = prepareScalarReaders;
    }

    /// <summary>Sets the policy used by the interpreter when required or optional data is absent.</summary>
    /// <param name="policy">Policy retained for every evaluation. Defaults to the conventional policy if omitted.</param>
    /// <returns>This configuration builder.</returns>
    /// <exception cref="ArgumentNullException">The policy is null.</exception>
    /// <exception cref="InvalidOperationException">A policy has already been supplied.</exception>
    public RelationQueryInMemorySources WithRequirementGapPolicy(IRelationRequirementGapPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        if (GapPolicy is not null)
            throw new InvalidOperationException("The requirement gap policy is already configured.");
        GapPolicy = policy;
        return this;
    }

    /// <summary>Declares the identity field of the relation roots supplied on each invocation.</summary>
    /// <typeparam name="T">CLR root type.</typeparam>
    /// <param name="shape">Exact CLR shape used to author the root.</param>
    /// <param name="identity">Direct string property identifying each root.</param>
    /// <returns>This configuration builder.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">The shape or selector does not identify the compiled root contract.</exception>
    /// <exception cref="InvalidOperationException">The root is already declared or CLR metadata cannot resolve the selector.</exception>
    public RelationQueryInMemorySources Root<T>(ClrAuthoringShape<T> shape, Expression<Func<T, string>> identity)
        where T : notnull
    {
        if (rootIdentityField is not null)
            throw new InvalidOperationException("The supplied root is already configured.");
        ArgumentNullException.ThrowIfNull(shape);
        var input = FindInput(shape.Id, root: true, nameof(shape));
        var field = IdentityField(shape, identity);
        explicitPlacement = true;
        var builder = EnsurePlacement();
        ConfigurePlacement(builder.Place(input.Source!, DeclareSource(builder, input.Id), shape), field);
        rootIdentityField = field;
        return this;
    }

    /// <summary>Snapshots a complete acquired source set and validates its shape and identity keys.</summary>
    /// <typeparam name="T">CLR source row type.</typeparam>
    /// <param name="shape">Exact CLR shape selecting a single acquired input.</param>
    /// <param name="rows">Finite rows, enumerated once at configuration time.</param>
    /// <param name="identity">Direct string property containing unique, nonempty source identities.</param>
    /// <returns>This configuration builder.</returns>
    /// <exception cref="ArgumentNullException">A required argument or row is null.</exception>
    /// <exception cref="ArgumentException">The input is missing or ambiguous, rows violate their shape or identity contract,
    /// or the collection exceeds its configured row limit.</exception>
    /// <exception cref="InvalidOperationException">The input is already bound or CLR metadata cannot resolve the selector.</exception>
    /// <exception cref="NotSupportedException">A row cannot be represented as observation data.</exception>
    public RelationQueryInMemorySources Bind<T>(ClrAuthoringShape<T> shape, IEnumerable<T> rows,
        Expression<Func<T, string>> identity) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(rows);
        var input = FindInput(shape.Id, root: false, nameof(shape));
        return Bind(input, rows, IdentityField(shape, identity), shape);
    }

    /// <summary>Snapshots a complete collection for the acquired input authored with its exact CLR row type.</summary>
    /// <typeparam name="T">CLR source row type registered during authoring.</typeparam>
    /// <param name="rows">Finite rows with unique, nonempty identities, enumerated once at configuration time.</param>
    /// <returns>This configuration builder.</returns>
    /// <exception cref="ArgumentNullException">The collection or a row is null.</exception>
    /// <exception cref="ArgumentException">The row type does not select exactly one acquired input,
    /// the rows violate the input contract, or the collection exceeds its row limit.</exception>
    /// <exception cref="InvalidOperationException">The input is already bound or has no unambiguous default string identity.</exception>
    /// <exception cref="NotSupportedException">A row cannot be represented as observation data.</exception>
    /// <remarks>Uses the shape's sole string identity field, or its unambiguous string field named Id or id if no identity is declared.
    /// Use the explicit overload to choose another field.</remarks>
    public RelationQueryInMemorySources Bind<T>(IEnumerable<T> rows) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (!sourceTypes.TryGetValue(typeof(T), out var shape))
            throw new ArgumentException($"Row type '{typeof(T)}' is not a source type of this prepared relation.", nameof(rows));
        var input = FindInput(shape, root: false, nameof(rows));
        return Bind(input, rows, DefaultIdentityField(input));
    }

    /// <summary>Snapshots a direct read table using an integer or text key, or an ordered tuple of those types. Rejects duplicate keys.</summary>
    public RelationQueryInMemorySources BindRows<T, TKey>(ClrAuthoringShape<T> shape, IEnumerable<T> rows,
        Expression<Func<T, TKey>> key) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(shape);
        ArgumentNullException.ThrowIfNull(rows);
        var input = FindInput(shape.Id, root: false, nameof(shape));
        if (input.Source is null) throw new ArgumentException("BindRows requires a direct table source.", nameof(shape));
        var paths = shape.KeyFields(key);
        var selector = System.Text.Json.JsonSerializer.Serialize(paths.Select(p => p.ToString()));
        return Bind(input, rows, selector, shape, rowKey: value =>
            RelationRowIdentity.EncodeIdentity([.. paths.Select(path =>
                value.TryGetField(path, out var part) ? part : ObservationValue.Undefined)]));
    }

    /// <summary>Indexes inverse children by the declared reference and a child ID unique within each owner.</summary>
    /// <typeparam name="T">Exact authored child row type.</typeparam>
    /// <param name="rows">Finite snapshot with a single nonempty string owner reference per row.</param>
    /// <returns>This configuration builder.</returns>
    /// <exception cref="ArgumentNullException">The collection or a row is null.</exception>
    /// <exception cref="ArgumentException">The shape declares a global identity or does not select one inverse traversal, a key is invalid or repeated within an owner, or the row limit is exceeded.</exception>
    /// <exception cref="InvalidOperationException">The source is already bound or lacks a default string identity.</exception>
    public RelationQueryInMemorySources BindChildren<T>(IEnumerable<T> rows) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (!sourceTypes.TryGetValue(typeof(T), out var shape))
            throw new ArgumentException($"Unknown child type '{typeof(T)}'.", nameof(rows));
        var input = FindInput(shape, root: false, nameof(rows));
        if (input.Traversal?.Input.Direction != RelationshipTraversalDirection.Inverse)
            throw new ArgumentException("Owner-scoped identities require an inverse relationship.", nameof(rows));
        if (GetGraphShape(input).Graph.GetShape(input.Shape).Fields.Any(field => field.Role == FieldRole.Identity))
            throw new ArgumentException("Use Bind for a declared global observation identity.", nameof(rows));
        return Bind(input, rows, DefaultIdentityField(input), ownerScoped: true);
    }

    // The same target can match many children. Use the correlation key as the
    // occurrence identity while admitting the target row and its own Id unchanged.
    internal void BindMatches<T>(ChildMatch<T>[] matches) where T : class
    {
        var input = FindInput(sourceTypes[typeof(T)], false, nameof(matches));
        var index = 0;
        explicitPlacement = true;
        (correlated ??= []).Add(input.Id);
        Bind(input, matches.Select(m => m.Value!), "$joined-child", rowKey: _ => matches[index++].Id);
    }

    RelationQueryInMemorySources Bind<T>(MemoryInput input, IEnumerable<T> rows, string field,
        ClrAuthoringShape<T>? shape = null, bool ownerScoped = false, Func<ObservationValue, string>? rowKey = null) where T : notnull
    {
        if (sources.ContainsKey(input.Id))
            throw new InvalidOperationException($"Source '{input.Node}' is already configured.");
        var graphShape = GetGraphShape(input);
        var children = ownerScoped && prepareScalarReaders
            ? new OwnerScopedChildIndex(rows.TryGetNonEnumeratedCount(out var size) ? Math.Min(size, maximumRows) : 0)
            : null;
        // Page providers return arrays or lists. Size the owned snapshot once without
        // probing arbitrary enumerables or trusting a count beyond the execution limit.
        var count = rows switch { T[] array => array.Length, List<T> list => list.Count, _ => 0 };
        var capacity = count <= maximumRows ? count : 0;
        var admit = prepareScalarReaders ? RootedInputAdmission<T>.PrepareValue(graphShape, capacity, CompactSnapshots) : null;
        var layout = CompactSnapshots ? ObservationLayout.Create(graphShape) : null;
        var identityKey = rowKey is null ? new SnapshotKey(layout, field) : default;
        var inverse = input.Traversal is { Input.Direction: RelationshipTraversalDirection.Inverse } edge ? edge : null;
        var ownerKey = inverse is null ? default : SnapshotKey.ForPath(layout, inverse.Definition.SourceReference);
        var snapshot = new AdmittedRows.Builder(capacity,
            CompactSnapshots && !ownerScoped && rowKey is null ? field : null);
        // Providers can read concurrently, but each page admits their results
        // sequentially. Take the set out of circulation until validation succeeds.
        HashSet<string>? keys = null;
        if (children is null)
        {
            keys = pageIdentities ?? new HashSet<string>(capacity, StringComparer.Ordinal);
            pageIdentities = null;
            keys.EnsureCapacity(capacity);
        }
        foreach (var row in rows)
        {
            if ((children?.Count ?? snapshot.Count) == maximumRows)
                throw new ArgumentException($"Source '{input.Node}' exceeds its row limit of {maximumRows}.", nameof(rows));
            ArgumentNullException.ThrowIfNull(row);
            var value = admit is null ? Observation.Create(graphShape, ObservationValue.FromObject(row)).Value : admit(row);
            string id;
            if (rowKey is not null)
                id = rowKey(value);
            else if (!identityKey.TryRead(value, out var key) || key.Kind != ObservationValueKind.String
                || string.IsNullOrWhiteSpace(key.String))
                throw new ArgumentException($"Source '{input.Node}' requires unique, nonempty string identities.", nameof(rows));
            else id = key.String;
            if (inverse is not null)
            {
                if (!ownerKey.TryRead(value, inverse.Definition.SourceReference, out var owner)
                    || owner.Kind != ObservationValueKind.String || string.IsNullOrWhiteSpace(owner.String))
                    throw new ArgumentException($"Inverse source '{input.Node}' requires a scalar string reference.", nameof(rows));
                if (children is not null)
                {
                    if (!children.TryAdd(owner.String, id, value))
                        throw new ArgumentException($"Source '{input.Node}' has duplicate identities.", nameof(rows));
                    continue;
                }
                if (ownerScoped)
                    id = OwnerScopedChildIndex.EvidenceIdentity(owner.String, id);
            }
            if (!keys!.Add(id))
                throw new ArgumentException($"Source '{input.Node}' has duplicate identities.", nameof(rows));
            snapshot.Add(id, value);
        }
        if (CompactSnapshots && keys is not null)
        {
            keys.Clear();
            pageIdentities = keys;
        }
        explicitPlacement |= shape is not null;
        if (ownerScoped)
            ownerScopedInputs.Add(input.Id);
        if (shape is not null)
        {
            var builder = EnsurePlacement();
            var source = DeclareSource(builder, input.Id);
            if (rowKey is not null)
                builder.Place(input.Source!, source, shape).FieldsBySemanticPath().Identity(field);
            else
                ConfigurePlacement(input.Source is { } set
                    ? builder.Place(set, source, shape)
                    : builder.Place(input.Traversal!, source, shape), field);
        }
        else if (placement is not null)
            PlaceDefault(placement, input, field);
        sources.Add(input.Id, new(snapshot.Finish(), children));
        return this;
    }

    readonly record struct BoundSource(AdmittedRows Rows, OwnerScopedChildIndex? Children)
    {
        internal AdmittedRows PageRows => Children is null ? Rows : new(Children.EvidenceRows());
        internal ImmutableArray<(string Id, ObservationValue Value)> EvidenceRows() => PageRows.Materialize();
    }

    readonly record struct MemoryInput(RelationQuerySourceInputContract? Source, RelationQueryTraversalInputContract? Traversal)
    {
        public RelationQueryInputId Id => Source?.Input.Id ?? Traversal!.Input.Id;
        public QueryNodeId Node => Source?.Node ?? Traversal!.Input.Traversal;
        public QualifiedShapeId Shape => Source?.Shape ?? Traversal!.ResultShape;
        public ImmutableArray<RelationQueryFieldInputContract> Fields => Source?.Fields ?? Traversal!.Fields;
    }

    IEnumerable<MemoryInput> Inputs => plan.InputContract.Sources.Select(static s => new MemoryInput(s, null))
        .Concat(plan.InputContract.Traversals.Select(static t => new MemoryInput(null, t)));

    internal ImmutableArray<RelationQueryTraversalInputContract>? PageTraversals { get; init; }

    IEnumerable<MemoryInput> BindingInputs => PageTraversals is { } readers
        ? plan.InputContract.Sources.Select(static s => new MemoryInput(s, null))
            .Concat(readers.Select(static t => new MemoryInput(null, t)))
        : Inputs;

    internal void ScopePageRows(RelationQueryInputId id,
        ImmutableArray<(string Id, ObservationValue Value)> rows, Func<string, bool> requested) =>
        sources[id] = new(new AdmittedRows([.. rows.Where(row => requested(row.Id))]), null);

    MemoryInput FindInput(QualifiedShapeId shape, bool root, string parameterName)
    {
        var matches = BindingInputs.Where(input => input.Shape == shape
            && (input.Source?.Role == RelationQuerySourceInputRole.RelationRoot) == root).ToArray();
        if (matches.Length != 1)
            throw new ArgumentException($"Shape '{shape}' must select exactly one {(root ? "root" : "acquired")} input.", parameterName);
        return matches[0];
    }

    GraphShapeId GetGraphShape(MemoryInput input)
    {
        var graph = plan.Provenance.ShapeDocuments.Single(document => document.Graph.Id == input.Shape.GraphId).Graph;
        return new(graph, input.Shape.ShapeId);
    }

    internal void ValidatePageIdentity(QualifiedShapeId shape, Type type)
    {
        var input = FindInput(shape, false, nameof(shape));
        if (DefaultStringIdentity(GetGraphShape(input).Graph.GetShape(shape)) == null)
            throw new ArgumentException($"Traversal row {type.Name} requires a string Id or a declared string identity. A child collection key does not declare a row identity.");
    }

    string DefaultIdentityField(MemoryInput input)
    {
        var identity = DefaultStringIdentity(GetGraphShape(input).Graph.GetShape(input.Shape));
        if (identity is not null) return identity;
        var binding = input.Source?.Role == RelationQuerySourceInputRole.RelationRoot ? nameof(Root) : nameof(Bind);
        throw new InvalidOperationException($"Source '{input.Node}' has no unambiguous default string identity. Specify its identity using {binding}.");
    }

    internal static string? DefaultStringIdentity(Shape shape)
    {
        var declared = shape.Fields.Where(static field => field.Role == FieldRole.Identity).ToArray();
        var identity = declared.Length switch
        {
            0 when shape.TryGetField("Id", out var conventional) && !shape.TryGetField("id", out _) => conventional,
            0 when shape.TryGetField("id", out var serialized) && !shape.TryGetField("Id", out _) => serialized,
            1 => declared[0],
            _ => null
        };
        return identity is { Cardinality: FieldCardinality.Single, Type: ScalarTypeRef { Kind: ScalarTypeKind.String } }
            ? identity.Name.Value : null;
    }

    static string IdentityField<T>(ClrAuthoringShape<T> shape, Expression<Func<T, string>> identity) where T : notnull
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (!FieldPath.Capture(identity, shape.ResolveMemberPath).TryGetDirectFieldName(out var field))
            throw new ArgumentException("An in-memory identity selector must name a direct property.", nameof(identity));
        return field;
    }

    // Admission and identity validation always run. Only a cache miss or the
    // first explicit binding needs a builder. Include defaults bound before it.
    RelationQueryPlacementBuilder EnsurePlacement()
    {
        if (placement is not null) return placement;
        var builder = RelationQueryPlacement.For(plan);
        foreach (var input in Inputs)
            if (sources.ContainsKey(input.Id))
                PlaceDefault(builder, input, correlated?.Contains(input.Id) == true ? "$joined-child" : DefaultIdentityField(input));
        return placement = builder;
    }

    void PlaceDefault(RelationQueryPlacementBuilder builder, MemoryInput input, string field)
    {
        var source = DeclareSource(builder, input.Id);
        if (correlated?.Contains(input.Id) == true)
            builder.Place(input.Traversal!, source).FieldsBySemanticPath().Identity(field);
        else if (ownerScopedInputs.Contains(input.Id))
            builder.Place(input.Traversal!, source).FieldsBySemanticPath().Identity("$owner-child/" + field);
        else
            ConfigurePlacement(input.Source is { } set
                ? builder.Place(set, source)
                : builder.Place(input.Traversal!, source), field);
    }

    RelationQueryPlacementSourceHandle DeclareSource(RelationQueryPlacementBuilder builder, RelationQueryInputId id) =>
        builder.Source(id.Value, Profile,
            limits: new(maximumBatchSize: maximumRows, maximumBufferedRows: maximumRows,
                maximumFanOut: maximumRows, maximumConcurrency: 1));

    static void ConfigurePlacement(RelationQueryPlacementInputBuilder binding, string field) =>
        binding.FieldsBySemanticPath()
            .Identity(FieldPath.FromField(field), RelationQueryPlacementBuilder.FrameworkIdentitySourceSelector);

    internal RelationQueryRuntimeEvidence Snapshot(RelationQueryEvaluation invocation, CancellationToken cancellationToken)
    {
        if (sources.Count != plan.InputContract.Sources.Length)
            throw new InvalidOperationException("Bind each query source before evaluation.");
        var inputs = ImmutableArray.CreateBuilder<RelationQuerySourceEvidence>();
        var fields = ImmutableArray.CreateBuilder<RelationQueryFieldEvidence>();
        foreach (var source in plan.InputContract.Sources)
        {
            var rows = ImmutableArray.CreateBuilder<RelationQueryObservationOccurrence>();
            foreach (var (id, value) in Snapshot(source.Input.Id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = new RelationQueryObservationOccurrence(new($"local/{inputs.Count}/{rows.Count}"),
                    source.Binding, source.Shape, id);
                rows.Add(row);
                foreach (var field in source.Fields)
                {
                    value.TryGetField(field.Input.Field.Path, out var item);
                    fields.Add(item.Kind switch
                    {
                        ObservationValueKind.Undefined => new(field.Input.Id, row.Id, RelationQueryFieldEvidenceState.Missing),
                        ObservationValueKind.Null => new(field.Input.Id, row.Id, RelationQueryFieldEvidenceState.Null),
                        _ => new(field.Input.Id, row.Id, RelationQueryFieldEvidenceState.Value, item)
                    });
                }
            }
            inputs.Add(new(source.Input.Id, RelationQuerySourceEvidenceState.Provided, rows.ToImmutable()));
        }
        return new(invocation.Evaluation, plan, sources: inputs.ToImmutable(), fields: fields.ToImmutable(),
            parameters: invocation.Parameters, capabilities: [.. plan.RequirementGraph.Inputs
                .OfType<RelationQueryCapabilityInput>().Select(input =>
                    new RelationQueryCapabilityEvidence(input.Id, RelationQueryCapabilityEvidenceState.Available))]);
    }

    internal BoundEvaluator Build(RelationQueryCompilationRequest request) => PrepareEvaluation(request).Bind();

    internal PreparedEvaluation PrepareEvaluation(RelationQueryCompilationRequest request)
    {
        if (sources.Count != plan.InputContract.Sources.Length + plan.InputContract.Traversals.Length - 1)
            throw new InvalidOperationException("Bind each acquired source before creating the evaluator.");
        var field = rootIdentityField;
        if (field is null)
        {
            var root = Inputs.Single(input => input.Source?.Role == RelationQuerySourceInputRole.RelationRoot);
            field = DefaultIdentityField(root);
        }
        var prepared = explicitPlacement
            ? Prepare(request)
            : DefaultPlacements.GetValue(request, static _ => new()).Get(request, this);
        return new(this, request, field, prepared);
    }

    internal readonly struct PreparedEvaluation(RelationQueryInMemorySources sources,
        RelationQueryCompilationRequest request, string field, RelationQueryEvaluator.InMemoryPlan plan)
    {
        internal BoundEvaluator Bind() => sources.BindEvaluator(request, field, plan);
    }

    BoundEvaluator BindEvaluator(RelationQueryCompilationRequest request, string field,
        RelationQueryEvaluator.InMemoryPlan prepared)
    {
        var placed = prepared.Placement;
        var readers = placed.Bindings.Where(binding => sources.ContainsKey(binding.Input))
            .Select(binding =>
            {
                var source = placed.SourceInstances.Single(candidate => candidate.Id == binding.Source);
                var contract = Inputs.Single(input => input.Id == binding.Input);
                var fields = binding.RelationshipKeys.IsEmpty
                    ? RelationQuerySourceReadFields.CreateSemantic(contract.Fields, binding)
                    : RelationQuerySourceReadFields.CreateInverse(contract.Fields, binding, binding.RelationshipKeys.Single())
                        .Sort(RelationQuerySourceReadField.CompareCanonical);
                RelationQuerySourceReaderDescriptor descriptor = new(source.Id, source.ExecutionDomain,
                    source.TargetProfile, RelationQueryLogicalPartitionIdentity.WholeSource);
                var snapshot = sources[binding.Input];
                return prepareScalarReaders
                    ? (IRelationQuerySourceReader)new DeferredReader(descriptor, () => new MemoryReader(descriptor, binding, fields, snapshot.EvidenceRows()))
                    : new MemoryReader(descriptor, binding, fields, snapshot.EvidenceRows());
            }).ToArray();
        return new BoundEvaluator(request, field, prepared.Bind(readers, GapPolicy));
    }

    RelationQueryEvaluator.InMemoryPlan Prepare(RelationQueryCompilationRequest request)
    {
        var builder = EnsurePlacement();
        if (rootIdentityField is null)
        {
            var root = Inputs.Single(input => input.Source?.Role == RelationQuerySourceInputRole.RelationRoot);
            PlaceDefault(builder, root, DefaultIdentityField(root));
        }
        var policy = new RelationQueryPhysicalPlanningPolicy(
            new($"{Convention}/max-{maximumRows.ToString(CultureInfo.InvariantCulture)}"), Convention,
            maximumBatchSize: maximumRows, maximumBufferedRows: maximumRows, maximumLocalRows: maximumRows,
            maximumFanOut: maximumRows, maximumReferenceKeysPerObservation: maximumRows, maximumConcurrency: 1);
        return new(request, builder.Build().RequireValue().Placement, policy);
    }

    // The exact request fixes every default field and source. Only limits and owner-scoped
    // identities vary. Retain one variant so differing budgets cannot grow a request's cache.
    sealed class DefaultPlacement
    {
        RelationQueryEvaluator.InMemoryPlan? prepared;
        ImmutableHashSet<RelationQueryInputId> ownerScoped = [];

        internal RelationQueryEvaluator.InMemoryPlan Get(RelationQueryCompilationRequest request,
            RelationQueryInMemorySources sources)
        {
            lock (this)
            {
                if (prepared is null || prepared.MaximumRows != sources.maximumRows
                    || !ownerScoped.SetEquals(sources.ownerScopedInputs))
                {
                    prepared = sources.Prepare(request);
                    ownerScoped = [.. sources.ownerScopedInputs];
                }
                return prepared;
            }
        }
    }

    internal sealed class BoundEvaluator(RelationQueryCompilationRequest request, string rootIdentityField,
        RelationQueryEvaluator evaluator) : IRelationQueryEvaluator
    {
        internal string RequireRootIdentityField(RelationQueryCompilationRequest compilation, string parameterName)
        {
            if (!ReferenceEquals(request, compilation))
                throw new ArgumentException("The in-memory evaluator belongs to a different prepared request.", parameterName);
            return rootIdentityField;
        }

        public ValueTask<RelationQueryEvaluationOutcome> EvaluateAsync(RelationQueryEvaluation evaluation,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(evaluation);
            cancellationToken.ThrowIfCancellationRequested();
            var identityField = RequireRootIdentityField(evaluation.Compilation, nameof(evaluation));
            if (evaluation.SuppliedRoots is { } roots)
            {
                foreach (var root in roots.Observations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!root.Fields.TryGetValue(identityField, out var key)
                        || key.Kind != ObservationValueKind.String
                        || !string.Equals(key.String, root.Identity, StringComparison.Ordinal))
                        throw new ArgumentException("Supplied root identities must match the declared identity field.", nameof(evaluation));
                }
            }
            return evaluator.EvaluateAsync(evaluation, cancellationToken);
        }
    }

    // A mapped-only batch never needs the reader's canonical evidence projections.
    sealed class DeferredReader(RelationQuerySourceReaderDescriptor descriptor, Func<MemoryReader> create)
        : IRelationQuerySourceReader
    {
        readonly Lazy<MemoryReader> reader = new(create);
        public RelationQuerySourceReaderDescriptor Descriptor => descriptor;

        public ValueTask<RelationQuerySourceReadResult> ReadAsync(RelationQuerySourceReadRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return reader.Value.ReadAsync(request, cancellationToken);
        }
    }

    internal sealed class MemoryReader(RelationQuerySourceReaderDescriptor descriptor, RelationQuerySourcePlacementBinding binding,
        ImmutableArray<RelationQuerySourceReadField> fields, ImmutableArray<(string Id, ObservationValue Value)> rows)
        : IRelationQuerySourceReader
    {
        readonly RelationQuerySourceReadResult? result = binding.Acquisition == RelationQuerySourceAcquisitionKind.BoundedEnumeration
            ? Project(binding, fields, rows) : null;
        readonly Dictionary<string, RelationQuerySourceReadObservation>? index = binding.Acquisition == RelationQuerySourceAcquisitionKind.BoundedLookup && binding.RelationshipKeys.IsEmpty
            ? Project(binding, fields, rows).Observations.ToDictionary(row => row.Identity, StringComparer.Ordinal)
            : null;

        readonly ILookup<string, RelationQuerySourceReadObservation>? children = binding.RelationshipKeys.IsEmpty
            ? null
            : Project(binding, fields, rows).Observations.ToLookup(
                row => row.Fields.Single(f => f.Field.Purpose != RelationQuerySourceReadFieldPurpose.SemanticInput).Value!.Value.String!,
                StringComparer.Ordinal);

        public RelationQuerySourceReaderDescriptor Descriptor => descriptor;

        public ValueTask<RelationQuerySourceReadResult> ReadAsync(RelationQuerySourceReadRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Source != descriptor.Source || request.Shape != binding.Shape || request.PlacementBinding != binding.Id
                || !request.Fields.SequenceEqual(fields))
                throw new InvalidOperationException("An in-memory source requires its exact placement and field selection.");
            if (children is not null && request.Constraint is RelationQueryRelationshipKeyBatchLookup batch
                && batch.RelationshipReference == binding.RelationshipKeys[0].SemanticPath
                && batch.SourceSelector == binding.RelationshipKeys[0].SourceSelector)
            {
                var matches = ImmutableArray.CreateBuilder<RelationQuerySourceReadObservation>();
                foreach (var owner in batch.Keys)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var child in children[owner])
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (matches.Count == request.MaximumBufferedRows)
                            return ValueTask.FromResult(new RelationQuerySourceReadResult(RelationQuerySourceReadState.Inconclusive));
                        matches.Add(child);
                    }
                }
                return ValueTask.FromResult(new RelationQuerySourceReadResult(RelationQuerySourceReadState.Complete, matches.ToImmutable()));
            }
            if (index is not null && request.Constraint is RelationQueryIdentityBatchLookup lookup)
            {
                var found = ImmutableArray.CreateBuilder<RelationQuerySourceReadObservation>();
                foreach (var id in lookup.Identities)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!index.TryGetValue(id, out var row))
                        continue;
                    if (found.Count == request.MaximumBufferedRows)
                        return ValueTask.FromResult(new RelationQuerySourceReadResult(RelationQuerySourceReadState.Inconclusive));
                    found.Add(row);
                }
                return ValueTask.FromResult(new RelationQuerySourceReadResult(RelationQuerySourceReadState.Complete, found.ToImmutable()));
            }
            if (result is null || request.Constraint is not RelationQueryBoundedEnumeration enumeration)
                throw new InvalidOperationException("The requested read does not match the in-memory acquisition kind.");
            if (result.Observations.Length > enumeration.MaximumRows || result.Observations.Length > request.MaximumBufferedRows)
                return ValueTask.FromResult(new RelationQuerySourceReadResult(RelationQuerySourceReadState.Inconclusive));

            return ValueTask.FromResult(result);
        }

        static RelationQuerySourceReadResult Project(RelationQuerySourcePlacementBinding binding,
            ImmutableArray<RelationQuerySourceReadField> fields, ImmutableArray<(string Id, ObservationValue Value)> rows)
        {
            var observations = ImmutableArray.CreateBuilder<RelationQuerySourceReadObservation>(rows.Length);
            foreach (var row in rows)
            {
                var projected = ImmutableArray.CreateBuilder<RelationQuerySourceReadFieldResult>(fields.Length);
                foreach (var field in fields)
                    projected.Add(RelationQuerySourceReadFieldResult.Project(field, row.Value));
                observations.Add(new(row.Id, binding.Shape, projected.MoveToImmutable()));
            }
            return new(RelationQuerySourceReadState.Complete, observations.MoveToImmutable());
        }
    }
}
