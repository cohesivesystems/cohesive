using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Cohesive.Model.Serialization;

namespace Cohesive.Transitions.Model;

/// <summary>
/// Semantic entity definition backed by a canonical entity shape.
/// </summary>
public sealed record EntityDefinition
{
    static readonly ConditionalWeakTable<EntityDefinition, StateValidationPlan> StateValidationPlanByEntityDefinition = [];
    readonly Lazy<GraphShapeId> stateShape;

    /// <summary>
    /// Creates a semantic entity definition.
    /// </summary>
    /// <param name="name">Stable logical entity type name.</param>
    /// <param name="fields">Fields used when <paramref name="shape"/> is not supplied.</param>
    /// <param name="invariants">Entity-level invariants.</param>
    /// <param name="shape">Optional explicit entity shape whose identifier and metadata are preserved.</param>
    /// <param name="shapeGraph">
    /// Optional exact graph-qualified snapshot used to resolve named state types. Omit for genuinely inline shapes.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is default, the resolved shape is not an entity shape, has no fields,
    /// carries an entity-type annotation that contradicts <paramref name="name"/>.
    /// </exception>
    [JsonConstructor]
    public EntityDefinition(
        EntityTypeName name,
        ImmutableArray<FieldDefinition> fields,
        ImmutableArray<InvariantDefinition> invariants = default,
        Shape? shape = null,
        EntityShapeGraphBinding? shapeGraph = null
        )
    {
        if (string.IsNullOrWhiteSpace(name.Value))
            throw new ArgumentException("An entity type name is required.", nameof(name));

        Name = name;
        var resolvedShape = shape ?? CreateDefaultShape(name, fields.IsDefault ? [] : fields);
        if (!resolvedShape.HasRole(ShapeRoles.Entity))
            throw new ArgumentException(message: $"Entity '{name.Value}' must reference a shape with role '{ShapeRoles.Entity}'.", paramName: nameof(shape));
        if (resolvedShape.Fields.IsDefaultOrEmpty)
            throw new ArgumentException(
                message: $"Entity '{name}' must declare at least one field.",
                paramName: shape is null ? nameof(fields) : nameof(shape));
        try
        {
            Shape = resolvedShape.WithEntityType(name);
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException(exception.Message, nameof(shape), exception);
        }
        Invariants = invariants.IsDefault ? [] : invariants;
        ShapeGraph = shapeGraph;
        stateShape = new(() => ResolveStateShape(Shape, ShapeGraph), isThreadSafe: true);
    }

    /// <summary>
    /// Creates a semantic entity definition from an explicit shape.
    /// </summary>
    /// <param name="name">Stable logical entity type name.</param>
    /// <param name="shape">Explicit entity shape whose identifier and metadata are preserved.</param>
    /// <param name="invariants">Entity-level invariants.</param>
    /// <exception cref="ArgumentNullException"><paramref name="shape"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> is default, or <paramref name="shape"/> is not an entity shape, has no
    /// fields, or carries an entity-type annotation that contradicts <paramref name="name"/>.
    /// </exception>
    public EntityDefinition(
        EntityTypeName name,
        Shape shape,
        ImmutableArray<InvariantDefinition> invariants = default
        )
        : this(
            name: name,
            fields: Guard.RequireNotNull(shape).Fields,
            invariants: invariants,
            shape: shape,
            shapeGraph: null)
    {
    }

    /// <summary>Creates a graph-backed entity definition from one exact canonical root-shape snapshot.</summary>
    /// <param name="name">Stable logical entity type name.</param>
    /// <param name="shapeGraph">Exact graph-qualified root and immutable graph document.</param>
    /// <param name="invariants">Entity-level invariants.</param>
    /// <exception cref="ArgumentNullException"><paramref name="shapeGraph"/> is <see langword="null"/>.</exception>
    /// <exception cref="KeyNotFoundException">The referenced root shape is absent from the supplied graph.</exception>
    /// <exception cref="ArgumentException">The graph revision or entity shape is invalid or inconsistent.</exception>
    public EntityDefinition(
        EntityTypeName name,
        EntityShapeGraphBinding shapeGraph,
        ImmutableArray<InvariantDefinition> invariants = default)
        : this(
            name: name,
            resolvedShape: ResolveShape(name, shapeGraph),
            shapeGraph: shapeGraph,
            invariants: invariants)
    {
    }

    EntityDefinition(
        EntityTypeName name,
        Shape resolvedShape,
        EntityShapeGraphBinding shapeGraph,
        ImmutableArray<InvariantDefinition> invariants)
        : this(
            name: name,
            fields: resolvedShape.Fields,
            invariants: invariants,
            shape: resolvedShape,
            shapeGraph: shapeGraph)
    {
    }

    /// <summary>
    /// Logical entity name.
    /// </summary>
    public EntityTypeName Name { get; init; }
    
    /// <summary>
    /// Canonical entity shape.
    /// </summary>
    public Shape Shape { get; init; }

    /// <summary>
    /// Exact graph-qualified snapshot used to resolve named entity-state types, or null for an inline declaration.
    /// </summary>
    public EntityShapeGraphBinding? ShapeGraph { get; init; }

    /// <summary>
    /// Exact graph-qualified shape governing runtime entity-state observations.
    /// </summary>
    /// <remarks>
    /// Graph-backed definitions retain their declared graph revision. Genuinely inline definitions use a
    /// content-derived graph identity so different shape semantics cannot collapse to the same local shape id.
    /// </remarks>
    [JsonIgnore]
    public GraphShapeId StateShape => stateShape.Value;

    /// <summary>
    /// Owned field definitions.
    /// </summary>
    public ImmutableArray<FieldDefinition> Fields => Shape.Fields;

    /// <summary>
    /// Entity-level annotations carried by the backing shape.
    /// </summary>
    public ImmutableDictionary<AnnotationKey, AnnotationValue> Annotations => Shape.Annotations;

    /// <summary>
    /// Entity-level invariants.
    /// </summary>
    public ImmutableArray<InvariantDefinition> Invariants { get; init; }

    /// <summary>Sole lifecycle authority persisted in the entity shape, or null for an unbound entity.</summary>
    [JsonIgnore]
    public Cohesive.Transitions.Machines.EntityMachineBinding? Machine =>
        Cohesive.Transitions.Machines.EntityMachineBinding.Read(Shape);

    /// <summary>Validates this entity's inline or graph-backed state-schema linkage.</summary>
    /// <returns>Structured deterministic shape-graph diagnostics.</returns>
    public DocumentValidationResult ValidateShapeGraph() => EntityShapeGraphValidator.Validate(this);
    
    /// <summary>
    /// Creates an immutable state snapshot for this entity definition after validating field names and types.
    /// </summary>
    /// <param name="entityId">The stable identity of the entity instance.</param>
    /// <param name="values">The field values keyed by canonical field name.</param>
    /// <param name="version">The entity-state version.</param>
    /// <returns>A validated immutable entity-state snapshot.</returns>
    /// <exception cref="ArgumentException"><paramref name="entityId"/> is empty or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is <see langword="null"/>.</exception>
    /// <exception cref="SemanticRuleViolationException">Thrown when the supplied values do not satisfy this entity schema.</exception>
    public EntityState CreateState(string entityId, IReadOnlyDictionary<string, ObservationValue> values, long version = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(values);
        var observed = ObservationValue.FromObject(values);
        var stateValues = observed.Fields ?? throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' must be an object value.");
        var normalizedValues = NormalizeStateValues(stateValues);
        ValidateStateValues(normalizedValues);
        return new(BuildSnapshot(new(entityId), normalizedValues, version));
    }

    internal EntityState CreateState(string entityId, IReadOnlyDictionary<string, ObservationValue> values, long version, EntityStateLineage lineage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(lineage);
        var observed = ObservationValue.FromObject(values);
        var stateValues = observed.Fields ?? throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' must be an object value.");
        var normalizedValues = NormalizeStateValues(stateValues);
        ValidateStateValues(normalizedValues);
        return new(BuildSnapshot(new(entityId), normalizedValues, version), lineage);
    }

    /// <summary>
    /// Creates a state snapshot with an ephemeral generated entity id.
    /// </summary>
    /// <param name="values">The field values keyed by canonical field name.</param>
    /// <param name="version">The entity-state version.</param>
    /// <returns>A validated immutable entity-state snapshot with a generated identity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> is <see langword="null"/>.</exception>
    /// <exception cref="SemanticRuleViolationException">The supplied values do not satisfy this entity schema.</exception>
    public EntityState CreateState(IReadOnlyDictionary<string, ObservationValue> values, long version = 0) =>
        CreateState(entityId: Guid.NewGuid().ToString("N"), values, version);
    
    /// <summary>
    /// Creates an immutable state snapshot from an object expression after validating it against this entity schema.
    /// </summary>
    /// <param name="entityId">The stable identity of the entity instance.</param>
    /// <param name="stateObject">The object whose properties supply field values.</param>
    /// <param name="version">The entity-state version.</param>
    /// <returns>A validated immutable entity-state snapshot.</returns>
    /// <exception cref="ArgumentException"><paramref name="entityId"/> is empty or consists only of white-space characters.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="stateObject"/> is <see langword="null"/>.</exception>
    /// <exception cref="SemanticRuleViolationException">Thrown when the supplied values do not satisfy this entity schema.</exception>
    public EntityState CreateState(string entityId, object stateObject, long version = 0) =>
        new(CreateSnapshot(entityId, stateObject, version));

    /// <summary>Projects and validates object state for storage without starting an entity transition lineage.</summary>
    /// <param name="entityId">Stable identity of the entity instance.</param>
    /// <param name="stateObject">Object whose properties supply the state fields.</param>
    /// <param name="version">Non-negative state version.</param>
    /// <returns>The same immutable snapshot exposed by <see cref="CreateState(string, object, long)"/>.</returns>
    /// <exception cref="ArgumentException">The identity is blank.</exception>
    /// <exception cref="ArgumentNullException">The object is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The version is negative.</exception>
    /// <exception cref="SemanticRuleViolationException">The supplied state violates the entity schema.</exception>
    public EntityObservationSnapshot CreateSnapshot(string entityId, object stateObject, long version = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        ArgumentNullException.ThrowIfNull(stateObject);
        var plan = StateValidationPlanByEntityDefinition.GetValue(this, static definition => StateValidationPlan.Build(definition));
        if (plan.ProjectionFor(stateObject.GetType()) is { } projection)
            return ProjectSnapshot(entityId, stateObject, version, projection);

        var observed = ObservationValue.FromObject(stateObject);
        if (observed.Kind != ObservationValueKind.Object || observed.Fields is null)
            throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' must serialize to a JSON object.");
        var normalizedValues = NormalizeStateValues(observed.Fields, plan);
        ValidateStateValues(normalizedValues);
        return BuildSnapshot(new(entityId), normalizedValues, version);
    }

    EntityObservationSnapshot ProjectSnapshot(string entityId, object source, long version, StateProjection projection)
    {
        // The compiled projection writes every slot once (including explicit nulls).
        // Read getters in CLR order, then validate in the original sorted map order.
        var layout = projection.Admission.Layout;
        var slots = new ObservationValue[layout.Count];
        projection.Project(source, slots, 0);
        foreach (var ordinal in layout.CanonicalJsonOrdinals)
            EnsureFieldValueMatchesType(layout.GetFieldDefinition(ordinal), slots[ordinal]);

        Observation observation;
        try
        {
            // Transfer the fresh array to the snapshot. No caller retains a mutable alias.
            observation = projection.Admission.Admit(ImmutableCollectionsMarshal.AsImmutableArray(slots));
        }
        catch (ArgumentException exception)
        {
            throw InvalidObservation(exception);
        }
        return new(new(entityId), version, observation);
    }

    /// <summary>
    /// Creates a state snapshot with an ephemeral generated entity id.
    /// </summary>
    /// <param name="stateObject">The object whose properties supply field values.</param>
    /// <param name="version">The entity-state version.</param>
    /// <returns>A validated immutable entity-state snapshot with a generated identity.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="stateObject"/> is <see langword="null"/>.</exception>
    /// <exception cref="SemanticRuleViolationException">The supplied values do not satisfy this entity schema.</exception>
    public EntityState CreateState(object stateObject, long version = 0) =>
        CreateState(entityId: Guid.NewGuid().ToString("N"), stateObject: stateObject, version: version);

    /// <summary>
    /// Creates an entity state from an identity-bearing snapshot after validating its shape and field values.
    /// </summary>
    /// <param name="snapshot">The canonical entity snapshot to validate and wrap.</param>
    /// <returns>An immutable entity state backed by <paramref name="snapshot"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="snapshot"/> is <see langword="null"/>.</exception>
    /// <exception cref="SemanticRuleViolationException">
    /// The observation shape, fields, or values do not satisfy this entity definition.
    /// </exception>
    /// <exception cref="EntityShapeGraphValidationException">
    /// This entity definition does not have a valid inline or graph-backed state schema.
    /// </exception>
    public EntityState CreateState(EntityObservationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateObservation(snapshot.Observation);
        return new(snapshot);
    }

    /// <summary>
    /// Validates a complete observation against this entity definition without constructing another state wrapper.
    /// </summary>
    /// <param name="observation">The complete canonical observation to validate without mutation.</param>
    /// <exception cref="ArgumentNullException"><paramref name="observation"/> is <see langword="null"/>.</exception>
    /// <exception cref="SemanticRuleViolationException">
    /// The observation shape, fields, or values do not satisfy this entity definition.
    /// </exception>
    /// <exception cref="EntityShapeGraphValidationException">
    /// This entity definition does not have a valid inline or graph-backed state schema.
    /// </exception>
    public void ValidateObservation(Observation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);

        if (observation.ShapeId != StateShape.QualifiedId)
            throw new SemanticRuleViolationException($"Observation shape '{observation.ShapeId}' does not match entity '{Name.Value}' shape '{StateShape.QualifiedId}'.");

        var validationPlan = StateValidationPlanByEntityDefinition.GetValue(
            key: this,
            createValueCallback: static definition => StateValidationPlan.Build(definition));
        ValidateObservationStateValues(observation, validationPlan);
    }

    /// <summary>
    /// Validates an existing state against the complete portable entity definition, including field contracts,
    /// computed fields, declarative constraints, entity invariants, and unique machine classification.
    /// </summary>
    /// <param name="state">Entity state to validate without mutation.</param>
    /// <exception cref="ArgumentNullException"><paramref name="state"/> is <see langword="null"/>.</exception>
    /// <exception cref="SemanticRuleViolationException">
    /// The state violates its shape, field, computed-field, constraint, invariant, or machine classification semantics.
    /// </exception>
    public void ValidateState(EntityState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ValidateObservation(state.Observation);
        var validated = CreateState(state.Snapshot);
        new EntityStateInterpreter(this).ValidateState(state.EntityId.Value, validated);
    }

    void ValidateStateValues(IReadOnlyDictionary<string, ObservationValue> values)
    {
        var validationPlan = StateValidationPlanByEntityDefinition.GetValue(
            key: this,
            createValueCallback: static definition => StateValidationPlan.Build(definition)
            );

        foreach (var (fieldName, value) in values)
        {
            if (!validationPlan.FieldByName.TryGetValue(fieldName, out var field))
                throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' contains unknown field '{fieldName}'.");

            EnsureFieldValueMatchesType(field, value);
        }

        foreach (var requiredField in validationPlan.RequiredFields)
        {
            if (requiredField.Mutability == FieldMutability.Computed)
                continue;

            if (!values.TryGetValue(requiredField.Name.Value, out var value)
                || value.Kind == ObservationValueKind.Undefined)
            {
                throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' is missing required field '{requiredField.Name.Value}'.");
            }
        }
    }

    void ValidateObservationStateValues(Observation observation, StateValidationPlan validationPlan)
    {
        ArgumentNullException.ThrowIfNull(observation);
        ArgumentNullException.ThrowIfNull(validationPlan);

        // Preserve the supplied layout's iteration order, including sparse fields.
        // The receiving definition remains authoritative even for matching shape IDs.
        if (observation.Fields is IOrdinalObservationStorage storage)
        {
            for (var i = storage.NextPresentOrdinal(-1); i >= 0; i = storage.NextPresentOrdinal(i))
            {
                storage.TryGetField(i, out var value);
                ValidateField(storage.Layout.FieldIdentities[i], value);
            }
        }
        else
        {
            foreach (var (name, value) in observation.Fields)
                ValidateField(name, value);
        }

        void ValidateField(string fieldName, ObservationValue value)
        {
            if (!validationPlan.FieldByName.TryGetValue(fieldName, out var field))
                throw new SemanticRuleViolationException($"Observation for entity type '{Name.Value}' contains unknown field '{fieldName}'.");

            EnsureFieldValueMatchesType(field, value);
        }

        foreach (var requiredField in validationPlan.RequiredFields)
        {
            if (requiredField.Mutability is FieldMutability.Computed)
                continue;

            if (!observation.TryGetField(requiredField, out var value) || value.Kind == ObservationValueKind.Undefined)
                throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' is missing required field '{requiredField.Name.Value}'.");
        }
    }

    void EnsureFieldValueMatchesType(FieldDefinition field, ObservationValue value)
    {
        if (value.Kind == ObservationValueKind.Undefined)
        {
            if (field.Presence == FieldPresence.Required)
                throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' is missing required field '{field.Name.Value}'.");
            return;
        }
        if (value.Kind == ObservationValueKind.Null)
        {
            if (field.Nullability == FieldNullability.NonNullable)
                throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' contains null for non-nullable field '{field.Name.Value}'.");
            return;
        }

        if (field.Cardinality == FieldCardinality.Single)
        {
            EnsureValueMatchesType(field, value);
            return;
        }

        if (value.Kind != ObservationValueKind.Array)
            throw new SemanticRuleViolationException($"State for entity type '{Name.Value}' contains a non-array value for collection field '{field.Name.Value}'.");

        foreach (var item in value.EnumerateArray())
            EnsureValueMatchesType(field, item, element: true);
    }

    void EnsureValueMatchesType(FieldDefinition field, ObservationValue value, bool element = false)
    {
        if (JsonTypeSemantics.MatchesType(field.Type, value, ShapeGraph?.Document.Graph))
            return;

        var context = $"state field '{field.Name.Value}'" + (element ? " element" : "");
        throw new SemanticRuleViolationException($"{context} on entity type '{Name.Value}' does not satisfy expected type '{JsonTypeSemantics.DescribeType(field.Type)}'.");
    }

    // Callers transfer a freshly normalized dictionary; computed-field normalization returns either that
    // dictionary or a new one, so the observation can own the result without another snapshot copy.
    EntityObservationSnapshot BuildSnapshot(EntityId entityId, Dictionary<string, ObservationValue> valuesByName, long version)
    {
        Observation observation;
        try
        {
            var completeValues = new EntityStateInterpreter(this).NormalizeStateValues(
                entityId.Value,
                valuesByName);
            observation = Observation.Create(
                StateShape,
                completeValues is Dictionary<string, ObservationValue> owned
                    ? ObservationValue.FromOwnedObject(owned)
                    : ObservationValue.FromObject(completeValues));
        }
        catch (ArgumentException exception)
        {
            throw InvalidObservation(exception);
        }

        return new(entityId, version, observation);
    }

    SemanticRuleViolationException InvalidObservation(ArgumentException exception) =>
        new($"State for entity type '{Name.Value}' does not satisfy qualified shape '{StateShape.QualifiedId}': {exception.Message}");

    static GraphShapeId ResolveStateShape(Shape shape, EntityShapeGraphBinding? binding)
    {
        if (binding is not null)
            return new(binding.Document.Graph, binding.Shape.ShapeId);

        var options = StrictDocumentJson.CreateOptions();
        var canonicalShape = StrictDocumentJson.GetCanonicalBytes(shape, options);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(canonicalShape));
        ShapeGraph graph = new(
            new($"cohesive.transitions/inline-entity-shape/sha256/{fingerprint}"),
            [shape]);
        return new(graph, shape.Id);
    }

    sealed record StateProjection(Observation.CompleteProjectionAdmission Admission, ObservationValue.ScalarProjection Project);

    sealed class StateValidationPlan(
        EntityDefinition definition,
        Dictionary<string, FieldDefinition> fieldByName,
        ImmutableArray<FieldDefinition> requiredFields
        )
    {
        public Dictionary<string, FieldDefinition> FieldByName { get; } = fieldByName;

        public ImmutableArray<FieldDefinition> RequiredFields { get; } = requiredFields;

        // The definition owns the layout. A runtime type can map differently under
        // another definition, and collectible types must not stay alive through it.
        readonly WeakPreparationCache<Type, StateProjection?> projections = new();

        public StateProjection? ProjectionFor(Type type) =>
            projections.TryGet(type, out var cached) ? cached : projections.Get(type, PrepareProjection);

        StateProjection? PrepareProjection(Type type)
        {
            if (!type.IsClass || definition.Fields.Any(static f => f.Mutability == FieldMutability.Computed))
                return null;

            var layout = ObservationLayout.Create(definition.StateShape);
            return ObservationValue.CompileCompleteScalarProjection(type, layout) is { } project
                ? new(new(layout), project) : null;
        }

        public static StateValidationPlan Build(EntityDefinition definition)
        {
            var shapeGraphValidation = definition.ValidateShapeGraph();
            if (!shapeGraphValidation.IsValid)
                throw new EntityShapeGraphValidationException(shapeGraphValidation.Diagnostics);

            Dictionary<string, FieldDefinition> fieldByName = new(definition.Fields.Length, StringComparer.Ordinal);
            List<FieldDefinition> requiredFields = [];
            foreach (var field in definition.Fields)
            {
                fieldByName[field.Name.Value] = field;
                if (field.Presence == FieldPresence.Required)
                    requiredFields.Add(field);
            }

            return new(definition, fieldByName, [.. requiredFields]);
        }
    }

    Dictionary<string, ObservationValue> NormalizeStateValues(
        IReadOnlyDictionary<string, ObservationValue> values,
        StateValidationPlan? validationPlan = null,
        string source = "State"
        )
    {
        validationPlan ??= StateValidationPlanByEntityDefinition.GetValue(key: this, createValueCallback: static definition => StateValidationPlan.Build(definition));

        Dictionary<string, ObservationValue> normalized = new(StringComparer.Ordinal);
        foreach (var (fieldName, value) in values)
        {
            if (!validationPlan.FieldByName.TryGetValue(fieldName, out var field))
                throw new SemanticRuleViolationException($"{source} for entity type '{Name.Value}' contains unknown field '{fieldName}'.");

            if (!normalized.TryAdd(field.Name.Value, value))
                throw new SemanticRuleViolationException($"{source} for entity type '{Name.Value}' contains multiple aliases for field '{field.Name.Value}'.");
        }

        return normalized;
    }

	static Shape CreateDefaultShape(EntityTypeName name, ImmutableArray<FieldDefinition> fields) => new(
	    id: new($"shape.entity.{name.Value}"),
	    role: ShapeRoles.Entity,
	    fields: fields
	);

    static Shape ResolveShape(EntityTypeName name, EntityShapeGraphBinding shapeGraph)
    {
        ArgumentNullException.ThrowIfNull(shapeGraph);
        if (shapeGraph.Shape.GraphId != shapeGraph.Document.Graph.Id)
        {
            throw new ArgumentException(
                $"Entity shape graph revision '{shapeGraph.Shape.GraphId.Value}' does not match supplied snapshot '{shapeGraph.Document.Graph.Id.Value}'.",
                nameof(shapeGraph));
        }

        var source = shapeGraph.Document.Graph.GetShape(shapeGraph.Shape.ShapeId);
        return new Shape(
                id: source.Id,
                fields: source.Fields,
                constraints: source.Constraints,
                annotations: source.Annotations,
                role: ShapeRoles.Entity)
            .WithEntityType(name);
    }
}
