using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Cohesive.Model.Expressions;
using Cohesive.Model.Serialization;
using Cohesive.Model;

namespace Cohesive.Execution;

/// <summary>Stable diagnostic codes emitted by <see cref="PortableExecutionValidator"/>.</summary>
public static class PortableExecutionDiagnosticCodes
{
    /// <summary>An opaque runtime type entered a portable execution boundary.</summary>
    public const string OpaqueRuntimeType = "execution.portability.opaqueRuntimeType";

    /// <summary>A type node or type member is outside the recognized portable subset.</summary>
    public const string UnsupportedType = "execution.portability.unsupportedType";

    /// <summary>A named type could not be resolved from the supplied shape graph.</summary>
    public const string UnresolvedType = "execution.portability.unresolvedType";

    /// <summary>An expression node is outside the recognized portable subset.</summary>
    public const string UnsupportedExpression = "execution.portability.unsupportedExpression";

    /// <summary>A recognized semantic node contains malformed or unsupported state.</summary>
    public const string InvalidNode = "execution.portability.invalidNode";

    /// <summary>A value contract has neither a portable type nor a durable shape identity.</summary>
    public const string UntypedContract = "execution.portability.untypedContract";

    /// <summary>A graph-qualified shape could not be resolved from the supplied graph.</summary>
    public const string UnresolvedShape = "execution.portability.unresolvedShape";

    /// <summary>A missing or absent state violates a required-presence contract.</summary>
    public const string PresenceMismatch = "execution.portability.presenceMismatch";

    /// <summary>An explicit null state violates a non-nullable contract.</summary>
    public const string NullabilityMismatch = "execution.portability.nullabilityMismatch";

    /// <summary>A concrete observation is incompatible with its declared type or shape.</summary>
    public const string ConcreteTypeMismatch = "execution.portability.concreteTypeMismatch";

    /// <summary>An undefined observation appeared where an explicit portable value state is required.</summary>
    public const string UndefinedObservation = "execution.portability.undefinedObservation";

    /// <summary>A floating-point observation is NaN or infinite.</summary>
    public const string NonFiniteNumber = "execution.portability.nonFiniteNumber";

    /// <summary>An observation payload does not satisfy the invariant implied by its kind.</summary>
    public const string MalformedObservation = "execution.portability.malformedObservation";
}

/// <summary>
/// Validates canonical execution values and semantic nodes against the closed portable subset.
/// </summary>
/// <remarks>
/// Validation is deliberately fail-closed: an unrecognized subclass is an error even if it can be serialized by a
/// local runtime. Named types and qualified shapes require a matching <see cref="ShapeGraph"/> so validation never
/// treats unresolved semantics as compatible by assumption. Successful graph-independent checks of immutable inline
/// types may be reused by exact declaration identity. Successful structural evidence may be reused for immutable
/// observation storage; contract modifiers, type compatibility, names, and shapes remain checked for each invocation
/// and supplied graph. Newly decoded storage requires fresh structural validation.
/// Synchronous validation exclusively leases its working context. At most one cleared idle context is
/// retained per thread; graph, diagnostic and traversal references are released after each call.
/// </remarks>
public static class PortableExecutionValidator
{
    /// <summary>Validates a portable value, its contract, and every nested observation.</summary>
    /// <param name="value">Portable value to validate.</param>
    /// <param name="graph">Optional graph used to resolve named types and graph-qualified shapes.</param>
    /// <returns>Every portability diagnostic found in deterministic traversal order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public static DocumentValidationResult Validate(PortableValue value, ShapeGraph? graph = null)
    {
        return ValidateValue(value, graph, 0, out _);
    }

    // Collect CLR-JSON compatibility during the existing admission walk, never in a second traversal.
    internal static DocumentValidationResult ValidateForClrProjection(PortableValue value, int jsonDepthLimit,
        out bool requiresJsonRoundTrip) => ValidateValue(value, null, jsonDepthLimit, out requiresJsonRoundTrip);

    static DocumentValidationResult ValidateValue(PortableValue value, ShapeGraph? graph, int jsonDepthLimit,
        out bool requiresJsonRoundTrip)
    {
        ArgumentNullException.ThrowIfNull(value);
        using var context = ValidationContext.Rent(graph, jsonDepthLimit);
        context.ValidatePortableValue(value, context.Root);
        requiresJsonRoundTrip = context.RequiresJsonRoundTrip;
        return context.ToResult();
    }

    // A synchronous expression check need not retain a PortableValue. Enforce the same
    // concrete root invariant before entering the ordinary contract and observation walk.
    internal static DocumentValidationResult ValidateConcrete(ValueContract contract, ObservationValue value, ShapeGraph? graph)
    {
        ArgumentNullException.ThrowIfNull(contract);
        PortableValue.RequireConcreteRoot(value);
        using var context = ValidationContext.Rent(graph);
        context.ValidatePortableValue(contract, PortableValueState.Concrete, value, context.Root);
        return context.ToResult();
    }

    /// <summary>Validates a semantic value contract and every referenced portable type.</summary>
    /// <param name="contract">Value contract to validate.</param>
    /// <param name="graph">Optional graph used to resolve named types and graph-qualified shapes.</param>
    /// <returns>Every portability diagnostic found in deterministic traversal order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="contract"/> is <see langword="null"/>.</exception>
    public static DocumentValidationResult Validate(ValueContract contract, ShapeGraph? graph = null)
    {
        ArgumentNullException.ThrowIfNull(contract);
        using var context = ValidationContext.Rent(graph);
        context.ValidateContract(contract, location: context.Root);
        return context.ToResult();
    }

    /// <summary>Validates a type reference and all transitively referenced named type definitions.</summary>
    /// <param name="type">Type reference to validate.</param>
    /// <param name="graph">Optional graph used to resolve named types.</param>
    /// <returns>Every portability diagnostic found in deterministic traversal order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
    public static DocumentValidationResult Validate(TypeRef type, ShapeGraph? graph = null)
    {
        ArgumentNullException.ThrowIfNull(type);
        using var context = ValidationContext.Rent(graph);
        context.ValidateType(type, location: context.Root);
        return context.ToResult();
    }

    /// <summary>Validates an expression and every nested expression, type reference, and constant.</summary>
    /// <param name="expression">Expression to validate.</param>
    /// <param name="graph">Optional graph used to resolve named types.</param>
    /// <returns>Every portability diagnostic found in deterministic traversal order.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="expression"/> is <see langword="null"/>.</exception>
    public static DocumentValidationResult Validate(Expr expression, ShapeGraph? graph = null)
    {
        ArgumentNullException.ThrowIfNull(expression);
        using var context = ValidationContext.Rent(graph);
        context.ValidateExpression(expression, location: context.Root);
        return context.ToResult();
    }

    // Proofs belong to exact immutable framework TypeRef instances, not contracts or values.
    // Only graph-independent successes are published; invalid and contextual checks stay fresh.
    static readonly WeakPreparationCache<TypeRef, bool> PortableInlineTypes = new();
    static readonly WeakPreparationCache<object, ObservationStructure> ObservationStructures = new();

    // Small one-shot rows should not allocate cache entries. Count saturates at this boundary;
    // depth and normalization remain exact, including when an unchanged subtree is reparented.
    const int MinimumPreparedObservationNodes = 32;
    readonly record struct ObservationStructure(int ContainerDepth, bool RequiresNormalization, int Nodes)
    {
        internal ObservationStructure Include(ObservationStructure child) => new(
            Math.Max(ContainerDepth, child.ContainerDepth + 1),
            RequiresNormalization || child.RequiresNormalization,
            Math.Min(MinimumPreparedObservationNodes, Nodes + child.Nodes));
    }

    enum Compatibility
    {
        Compatible,
        Incompatible,
        Unresolved
    }

    internal sealed class ValidationContext : IDisposable
    {
        // Only cleared, idle owners are cached. Removing the owner before use makes nested validation
        // rent independently; no graph, diagnostic or semantic result is thread-local.
        [ThreadStatic] static ValidationContext? idle;
        ShapeGraph? graph;
        int jsonDepthLimit;
#if DEBUG
        long generation;
        bool leased;
#endif

        public static ValidationContext Rent(ShapeGraph? graph, int jsonDepthLimit = 0)
        {
            var context = idle ?? new ValidationContext();
            idle = null;
#if DEBUG
            context.generation = unchecked(context.generation + 1);
            context.leased = true;
#endif
            context.graph = graph;
            context.jsonDepthLimit = jsonDepthLimit;
            return context;
        }

        public bool RequiresJsonRoundTrip { get; private set; }
        const int MaximumValueCompatibilityDepth = 64;
        // Locations are synchronous traversal cursors and never escape this owner. Rent on first use;
        // every validation entry point disposes the owner, including exceptions and invalid input.
        Segment[]? segments;
        public Location Root => new(this, 0);

        public void Dispose()
        {
#if DEBUG
            leased = false;
#endif
            if (segments is { } owned)
            {
                segments = null;
                ArrayPool<Segment>.Shared.Return(owned, clearArray: true);
            }
            graph = null;
            jsonDepthLimit = 0;
            RequiresJsonRoundTrip = false;
            diagnostics = null;
            activeTypeDefinitions = null;
            namedTypeReferences = 0;
            // A nested validation may have returned another owner first. Keep at most one per thread.
            idle ??= this;
        }

        void SetSegment(int depth, Segment value)
        {
            if (segments is null) segments = ArrayPool<Segment>.Shared.Rent(8);
            if (depth == segments.Length)
            {
                var expanded = ArrayPool<Segment>.Shared.Rent(checked(depth * 2));
                segments.CopyTo(expanded, 0);
                ArrayPool<Segment>.Shared.Return(segments, clearArray: true);
                segments = expanded;
            }
            segments[depth] = value;
        }

        List<DocumentValidationDiagnostic>? diagnostics;
        HashSet<TypeId>? activeTypeDefinitions;
        int namedTypeReferences;

        int DiagnosticCount => diagnostics?.Count ?? 0;

        public DocumentValidationResult ToResult() =>
            diagnostics is null ? DocumentValidationResult.Valid : DocumentValidationResult.FromDiagnostics(diagnostics);

        public void ValidatePortableValue(PortableValue value, Location location) =>
            ValidatePortableValue(value.Contract, value.State, value.Value, location);

        public void ValidatePortableValue(ValueContract contract, PortableValueState state,
            ObservationValue? payload, Location location)
        {
            ValidateContract(contract, Child(location, "contract"));
            if (!Enum.IsDefined(state))
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    $"Portable value state '{(int)state}' is not recognized.",
                    Child(location, "state"));
                return;
            }

            if (contract.Constraints is { } constraints
                && state is PortableValueState.Concrete or PortableValueState.Null or PortableValueState.Missing or PortableValueState.Absent
                && !ConstraintSemantics.IsSatisfied(payload ?? (state == PortableValueState.Null ? ObservationValue.Null : default), constraints, objectType: contract.Type as ObjectTypeRef))
                Error("constraint.violation", "The value violates its portable constraints.", Child(location, "value"));

            switch (state)
            {
                case PortableValueState.Missing:
                case PortableValueState.Absent:
                    if (contract.Presence == FieldPresence.Required)
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.PresenceMismatch,
                            $"State '{state}' does not satisfy a required-presence contract.",
                            Child(location, "state"));
                    }
                    break;
                case PortableValueState.Null:
                    if (contract.Nullability == FieldNullability.NonNullable)
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.NullabilityMismatch,
                            "An explicit null does not satisfy a non-nullable contract.",
                            Child(location, "state"));
                    }
                    break;
                case PortableValueState.Unknown:
                case PortableValueState.Failed:
                    break;
                case PortableValueState.Concrete:
                    if (payload is not { } observation)
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "A concrete portable value has no observation payload.",
                            Child(location, "value"));
                        return;
                    }

                    ValidateObservation(observation, Child(location, "value"));
                    ValidateConcreteContract(contract, observation, location);
                    break;
            }
        }

        public void ValidateContract(ValueContract contract, Location location)
        {
            if (!Enum.IsDefined(contract.Cardinality))
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    $"Value cardinality '{(int)contract.Cardinality}' is not recognized.",
                    Child(location, "cardinality"));
            }
            if (!Enum.IsDefined(contract.Presence))
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    $"Value presence '{(int)contract.Presence}' is not recognized.",
                    Child(location, "presence"));
            }
            if (!Enum.IsDefined(contract.Nullability))
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    $"Value nullability '{(int)contract.Nullability}' is not recognized.",
                    Child(location, "nullability"));
            }

            if (contract.Constraints is { } constraints) ValidateConstraints(constraints, Child(location, "constraints"));

            if (contract.Type is { } type)
                ValidateType(type, Child(location, "type"));

            if (contract.Shape is { } shapeId)
            {
                if (graph is null || !graph.TryGetShape(shapeId, out var shape))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.UnresolvedShape,
                        $"Qualified shape '{shapeId}' cannot be resolved from the supplied graph.",
                        Child(location, "shape"));
                }
                else
                {
                    ValidateShape(shape, Child(location, "shape"));
                }
            }

            if (contract.Type is null && contract.Shape is null)
            {
                Error(
                    PortableExecutionDiagnosticCodes.UntypedContract,
                    "A portable value contract requires a type or durable graph-qualified shape.",
                    location);
            }
        }

        public void ValidateType(TypeRef? type, Location location)
        {
            if (type is null)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A portable type reference cannot be null.",
                    location);
                return;
            }

            var reusable = type is ObjectTypeRef or ArrayTypeRef or EnumTypeRef;
            if (reusable && PortableInlineTypes.TryGet(type, out _)) return;
            var diagnosticStart = DiagnosticCount;
            var namedStart = namedTypeReferences;

            switch (type)
            {
                case OpaqueRuntimeTypeRef opaque:
                    Error(
                        PortableExecutionDiagnosticCodes.OpaqueRuntimeType,
                        $"Opaque runtime type '{opaque.RuntimeType}' is not portable execution state.",
                        location);
                    break;
                case ScalarTypeRef scalar:
                    if (!Enum.IsDefined(scalar.Kind) || !Enum.IsDefined(scalar.Format))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.UnsupportedType,
                            $"Scalar type '{scalar.Kind}' with format '{scalar.Format}' is not recognized.",
                            location);
                    }
                    break;
                case EnumTypeRef enumType:
                    ValidateInlineEnum(enumType, location);
                    break;
                case EntityReferenceTypeRef entityReference:
                    if (string.IsNullOrWhiteSpace(entityReference.Entity.Value))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "An entity reference requires a stable entity name.",
                            Child(location, "entity"));
                    }
                    break;
                case ArrayTypeRef array:
                    ValidateType(array.ElementType, Child(location, "elementType"));
                    break;
                case ObjectTypeRef objectType:
                    ValidateInlineObject(objectType, location);
                    break;
                case QuantityTypeRef quantity:
                    if (string.IsNullOrWhiteSpace(quantity.Quantity) || !Enum.IsDefined(quantity.BaseKind))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.UnsupportedType,
                            "A quantity type requires a name and recognized scalar base kind.",
                            location);
                    }
                    break;
                case JsonTypeRef json:
                    if (!Enum.IsDefined(json.Kind))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.UnsupportedType,
                            $"JSON type kind '{(int)json.Kind}' is not recognized.",
                            Child(location, "kind"));
                    }
                    break;
                case NamedTypeRef named:
                    ValidateNamedType(named, location);
                    break;
                default:
                    Error(
                        PortableExecutionDiagnosticCodes.UnsupportedType,
                        $"Type node '{type.GetType().FullName}' is not in the closed portable type union.",
                        location);
                    break;
            }

            if (reusable && DiagnosticCount == diagnosticStart && namedTypeReferences == namedStart)
                PortableInlineTypes.Get(type, static _ => true);
        }

        public void ValidateExpression(Expr? expression, Location location)
        {
            if (expression is null)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A portable expression node cannot be null.",
                    location);
                return;
            }

            switch (expression)
            {
                case BindingExpr bindingExpression:
                    if (string.IsNullOrWhiteSpace(bindingExpression.Binding.Value))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "A binding expression requires a stable identifier.",
                            Child(location, "binding"));
                    }
                    break;
                case FieldExpr field:
                    ValidatePath(field.Path, Child(location, "path"));
                    if (field.Binding is { } binding && string.IsNullOrWhiteSpace(binding.Value))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "A field binding requires a stable identifier.",
                            Child(location, "binding"));
                    }
                    break;
                case CurrentItemExpr:
                    break;
                case ParameterExpr parameter:
                    if (string.IsNullOrWhiteSpace(parameter.Parameter))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "A parameter expression requires a name.",
                            Child(location, "parameter"));
                    }
                    break;
                case ConstantExpr constant:
                    ValidateObservation(constant.Value, Child(location, "value"));
                    break;
                case UnaryExpr unary:
                    if (!Enum.IsDefined(unary.Operator))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            $"Unary operator '{(int)unary.Operator}' is not recognized.",
                            Child(location, "operator"));
                    }
                    ValidateExpression(unary.Operand, Child(location, "operand"));
                    break;
                case BinaryExpr binary:
                    if (!Enum.IsDefined(binary.Operator))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            $"Binary operator '{(int)binary.Operator}' is not recognized.",
                            Child(location, "operator"));
                    }
                    ValidateExpression(binary.Left, Child(location, "left"));
                    ValidateExpression(binary.Right, Child(location, "right"));
                    break;
                case ConditionalExpr conditional:
                    ValidateExpression(conditional.Test, Child(location, "test"));
                    ValidateExpression(conditional.IfTrue, Child(location, "ifTrue"));
                    ValidateExpression(conditional.IfFalse, Child(location, "ifFalse"));
                    ValidateType(conditional.ReturnType, Child(location, "returnType"));
                    break;
                case CallExpr call:
                    if (string.IsNullOrWhiteSpace(call.Function))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "A function expression requires a stable function identifier.",
                            Child(location, "function"));
                    }
                    if (call.Arguments.IsDefault)
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "A function argument collection must be initialized.",
                            Child(location, "arguments"));
                    }
                    else
                    {
                        for (var index = 0; index < call.Arguments.Length; index++)
                            ValidateExpression(call.Arguments[index], Index(Child(location, "arguments"), index));
                    }
                    ValidateType(call.ReturnType, Child(location, "returnType"));
                    break;
                case FieldRefExpr fieldReference:
                    ValidatePath(fieldReference.Path, Child(location, "path"));
                    ValidateType(fieldReference.Type, Child(location, "type"));
                    break;
                case LiteralExpr literal:
                    ValidateType(literal.Type, Child(location, "type"));
                    ValidateObservation(literal.Value, Child(location, "value"));
                    if (MatchType(literal.Type, literal.Value, MaximumValueCompatibilityDepth)
                        != Compatibility.Compatible)
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.ConcreteTypeMismatch,
                            "The literal observation is incompatible with its declared type.",
                            Child(location, "value"));
                    }
                    break;
                case AggregateExpr aggregate:
                    if (!Enum.IsDefined(aggregate.Operator))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            $"Aggregate operator '{(int)aggregate.Operator}' is not recognized.",
                            Child(location, "operator"));
                    }
                    ValidateExpression(aggregate.Source, Child(location, "source"));
                    ValidateType(aggregate.ReturnType, Child(location, "returnType"));
                    if (aggregate.GroupBy.IsDefault)
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.InvalidNode,
                            "An aggregate grouping collection must be initialized.",
                            Child(location, "groupBy"));
                    }
                    else
                    {
                        for (var index = 0; index < aggregate.GroupBy.Length; index++)
                            ValidateExpression(aggregate.GroupBy[index], Index(Child(location, "groupBy"), index));
                    }
                    break;
                default:
                    Error(
                        PortableExecutionDiagnosticCodes.UnsupportedExpression,
                        $"Expression node '{expression.GetType().FullName}' is not in the closed portable expression union.",
                        location);
                    break;
            }
        }

        void ValidateConcreteContract(ValueContract contract, ObservationValue value, Location location)
        {
            if (contract.GetEffectiveType() is { } effectiveType
                && MatchType(effectiveType, value, MaximumValueCompatibilityDepth)
                    != Compatibility.Compatible)
            {
                Error(
                    PortableExecutionDiagnosticCodes.ConcreteTypeMismatch,
                    "The concrete observation is incompatible with the value contract's effective type.",
                    Child(location, "value"));
            }

            if (contract.Shape is not { } shapeId)
                return;
            if (graph is null || !graph.TryGetShape(shapeId, out var shape))
                return;
            var shapeCompatibility = contract.Cardinality == FieldCardinality.Many
                ? MatchShapeArray(shape, value)
                : MatchShape(shape, value, MaximumValueCompatibilityDepth);
            if (shapeCompatibility != Compatibility.Compatible)
            {
                Error(
                    PortableExecutionDiagnosticCodes.ConcreteTypeMismatch,
                    $"The concrete observation is incompatible with shape '{shapeId}'.",
                    Child(location, "value"));
            }
        }

        Compatibility MatchShapeArray(Shape shape, ObservationValue value)
        {
            if (value.Kind != ObservationValueKind.Array || value.Array.IsDefault)
                return Compatibility.Incompatible;

            var result = Compatibility.Compatible;
            foreach (var item in value.Array)
            {
                result = Combine(
                    result,
                    MatchShape(shape, item, MaximumValueCompatibilityDepth - 1));
            }
            return result;
        }

        void ValidateInlineEnum(EnumTypeRef enumType, Location location)
        {
            if (string.IsNullOrWhiteSpace(enumType.Name) || enumType.Members.IsDefaultOrEmpty)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "An inline enum requires a name and at least one member.",
                    location);
                return;
            }

            HashSet<string> members = new(StringComparer.Ordinal);
            for (var index = 0; index < enumType.Members.Length; index++)
            {
                var member = enumType.Members[index];
                if (string.IsNullOrWhiteSpace(member) || !members.Add(member))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "Inline enum members must be non-empty and unique using ordinal comparison.",
                        Index(Child(location, "members"), index));
                }
            }
        }

        void ValidateInlineObject(ObjectTypeRef objectType, Location location)
        {
            HashSet<string> fieldNames = new(StringComparer.Ordinal);
            for (var index = 0; index < objectType.Fields.Length; index++)
            {
                var fieldLocation = Index(Child(location, "fields"), index);
                var field = objectType.Fields[index];
                if (field is null)
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "An inline object field cannot be null.",
                        fieldLocation);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(field.Name) || !fieldNames.Add(field.Name))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "Inline object field names must be non-empty and unique using ordinal comparison.",
                        Child(fieldLocation, "name"));
                }
                ValidateFieldMetadata(
                    field.Cardinality,
                    field.Presence,
                    field.Nullability,
                    fieldLocation);
                ValidateType(field.Type, Child(fieldLocation, "type"));
            }
        }

        void ValidateNamedType(NamedTypeRef named, Location location)
        {
            // Even a successfully resolved name makes every enclosing type graph-dependent.
            namedTypeReferences++;
            if (string.IsNullOrWhiteSpace(named.TypeId.Value))
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A named type reference requires a stable type identifier.",
                    Child(location, "typeId"));
                return;
            }

            if (graph is null || !graph.TryGetType(named.TypeId, out var definition))
            {
                Error(
                    PortableExecutionDiagnosticCodes.UnresolvedType,
                    $"Named type '{named.TypeId.Value}' cannot be resolved from the supplied graph.",
                    location);
                return;
            }

            ValidateTypeDefinition(definition, location);
        }

        void ValidateTypeDefinition(TypeDefinition definition, Location location)
        {
            if (!(activeTypeDefinitions ??= []).Add(definition.Id))
                return;

            try
            {
                if (string.IsNullOrWhiteSpace(definition.Id.Value) || string.IsNullOrWhiteSpace(definition.Name))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "A named type definition requires stable identity and name.",
                        location);
                }

                switch (definition)
                {
                    case TypeDefinition.Structural structural:
                        ValidateStructuralType(structural, location);
                        break;
                    case TypeDefinition.Enum enumType:
                        ValidateNamedEnum(enumType, location);
                        break;
                    case TypeDefinition.Union union:
                        ValidateUnion(union, location);
                        break;
                    default:
                        Error(
                            PortableExecutionDiagnosticCodes.UnsupportedType,
                            $"Named type definition '{definition.GetType().FullName}' is not recognized.",
                            location);
                        break;
                }
            }
            finally
            {
                activeTypeDefinitions!.Remove(definition.Id);
            }
        }

        void ValidateStructuralType(TypeDefinition.Structural structural, Location location)
        {
            if (structural.Fields.IsDefault)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A structural type's field collection must be initialized.",
                    Child(location, "fields"));
                return;
            }

            HashSet<string> fieldNames = new(StringComparer.Ordinal);
            for (var index = 0; index < structural.Fields.Length; index++)
            {
                var fieldLocation = Index(Child(location, "fields"), index);
                var field = structural.Fields[index];
                if (field is null)
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "A structural field cannot be null.",
                        fieldLocation);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(field.Name.Value) || !fieldNames.Add(field.Name.Value))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "Structural field names must be non-empty and unique using ordinal comparison.",
                        Child(fieldLocation, "name"));
                }
                ValidateFieldMetadata(field.Cardinality, field.Presence, field.Nullability, fieldLocation);
                ValidateType(field.Type, Child(fieldLocation, "type"));
                ValidateConstraints(field.Constraints, Child(fieldLocation, "constraints"));
            }

            ValidateConstraints(structural.Constraints, Child(location, "constraints"));
        }

        void ValidateNamedEnum(TypeDefinition.Enum enumType, Location location)
        {
            if (!Enum.IsDefined(enumType.Underlying) || enumType.Values.IsDefaultOrEmpty)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A named enum requires a recognized primitive representation and at least one value.",
                    location);
                return;
            }

            HashSet<string> names = new(StringComparer.Ordinal);
            for (var index = 0; index < enumType.Values.Length; index++)
            {
                var value = enumType.Values[index];
                if (value is null || string.IsNullOrWhiteSpace(value.Name) || !names.Add(value.Name))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "Named enum values must have non-empty, unique names.",
                        Index(Child(location, "values"), index));
                }
            }
        }

        void ValidateUnion(TypeDefinition.Union union, Location location)
        {
            if (union.Discriminator is null
                || string.IsNullOrWhiteSpace(union.Discriminator.FieldName)
                || !Enum.IsDefined(union.Discriminator.Type))
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A union requires a named discriminator with a recognized primitive type.",
                    Child(location, "discriminator"));
            }
            if (union.Cases.IsDefaultOrEmpty)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A union requires at least one initialized case.",
                    Child(location, "cases"));
                return;
            }

            HashSet<string> names = new(StringComparer.Ordinal);
            HashSet<string> discriminators = new(StringComparer.Ordinal);
            for (var index = 0; index < union.Cases.Length; index++)
            {
                var caseLocation = Index(Child(location, "cases"), index);
                var unionCase = union.Cases[index];
                if (unionCase is null)
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "A union case cannot be null.",
                        caseLocation);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(unionCase.Name) || !names.Add(unionCase.Name))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "Union case names must be non-empty and unique.",
                        Child(caseLocation, "name"));
                }
                if (string.IsNullOrWhiteSpace(unionCase.DiscriminatorValue)
                    || !discriminators.Add(unionCase.DiscriminatorValue))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "Union discriminator values must be non-empty and unique.",
                        Child(caseLocation, "discriminatorValue"));
                }
                ValidateType(unionCase.Type, Child(caseLocation, "type"));
            }
        }

        void ValidateShape(Shape shape, Location location)
        {
            if (shape.Fields.IsDefault)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A shape's field collection must be initialized.",
                    Child(location, "fields"));
                return;
            }

            HashSet<string> names = new(StringComparer.Ordinal);
            for (var index = 0; index < shape.Fields.Length; index++)
            {
                var fieldLocation = Index(Child(location, "fields"), index);
                var field = shape.Fields[index];
                if (field is null)
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "A shape field cannot be null.",
                        fieldLocation);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(field.Name.Value) || !names.Add(field.Name.Value))
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "Shape field names must be non-empty and unique.",
                        Child(fieldLocation, "name"));
                }
                ValidateFieldMetadata(field.Cardinality, field.Presence, field.Nullability, fieldLocation);
                ValidateType(field.Type, Child(fieldLocation, "type"));
                if (field.Compute is { } compute)
                    ValidateExpression(compute.Expression, Child(Child(fieldLocation, "compute"), "expression"));
                ValidateConstraints(field.Constraints, Child(fieldLocation, "constraints"));
            }

            ValidateConstraints(shape.Constraints, Child(location, "constraints"));
        }

        void ValidateConstraints(ImmutableArray<ShapeConstraint> constraints, Location location)
        {
            if (constraints.IsDefault)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A semantic constraint collection must be initialized.",
                    location);
                return;
            }

            for (var index = 0; index < constraints.Length; index++)
                ValidateConstraint(constraints[index], Index(location, index));
        }

        void ValidateConstraint(ShapeConstraint? constraint, Location location)
        {
            if (constraint is null)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A semantic constraint cannot be null.",
                    location);
                return;
            }

            FieldPath? field = constraint switch
            {
                RequiredConstraint required => required.Field,
                MinLengthConstraint minimumLength => minimumLength.Field,
                MaxLengthConstraint maximumLength => maximumLength.Field,
                RangeConstraint range => range.Field,
                RegexConstraint regex => regex.Field,
                AllowedValuesConstraint allowed => allowed.Field,
                OccurrenceConstraint occurrence => occurrence.Field,
                _ => null
            };
            if (field is { } path)
                ValidatePath(path, Child(location, "field"));

            switch (constraint)
            {
                case RequiredConstraint:
                    break;
                case MinLengthConstraint minimumLength when minimumLength.Value < 0:
                    InvalidConstraint("Minimum length cannot be negative.", location);
                    break;
                case MinLengthConstraint:
                    break;
                case MaxLengthConstraint maximumLength when maximumLength.Value < 0:
                    InvalidConstraint("Maximum length cannot be negative.", location);
                    break;
                case MaxLengthConstraint:
                    break;
                case RangeConstraint range when range.Minimum is null && range.Maximum is null:
                    InvalidConstraint("A range requires at least one bound.", location);
                    break;
                case RangeConstraint range when range.Minimum > range.Maximum:
                    InvalidConstraint("A range's minimum cannot exceed its maximum.", location);
                    break;
                case RangeConstraint:
                    break;
                case RegexConstraint regex when string.IsNullOrWhiteSpace(regex.Pattern):
                    InvalidConstraint("A regex constraint requires a pattern.", location);
                    break;
                case RegexConstraint:
                    break;
                case AllowedValuesConstraint allowed when allowed.Values.IsDefaultOrEmpty:
                    InvalidConstraint("An allowed-values constraint requires initialized values.", location);
                    break;
                case AllowedValuesConstraint allowed when allowed.Values.Any(string.IsNullOrWhiteSpace):
                    InvalidConstraint("Allowed values must be non-empty strings.", location);
                    break;
                case AllowedValuesConstraint:
                    break;
                case OccurrenceConstraint occurrence when occurrence.Minimum is null && occurrence.Maximum is null:
                    InvalidConstraint("An occurrence constraint requires at least one bound.", location);
                    break;
                case OccurrenceConstraint occurrence when occurrence.Minimum < 0 || occurrence.Maximum < 0:
                    InvalidConstraint("Occurrence bounds cannot be negative.", location);
                    break;
                case OccurrenceConstraint occurrence when occurrence.Minimum > occurrence.Maximum:
                    InvalidConstraint("An occurrence minimum cannot exceed its maximum.", location);
                    break;
                case OccurrenceConstraint:
                    break;
                default:
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        $"Constraint node '{constraint.GetType().FullName}' is not in the closed portable constraint union.",
                        location);
                    break;
            }
        }

        void InvalidConstraint(string message, Location location) =>
            Error(PortableExecutionDiagnosticCodes.InvalidNode, message, location);

        void ValidateFieldMetadata(
            FieldCardinality cardinality,
            FieldPresence presence,
            FieldNullability nullability,
            Location location)
        {
            if (!Enum.IsDefined(cardinality) || !Enum.IsDefined(presence) || !Enum.IsDefined(nullability))
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "Field cardinality, presence, or nullability is not recognized.",
                    location);
            }
        }

        void ValidatePath(FieldPath path, Location location)
        {
            if (path.Segments.IsDefaultOrEmpty)
            {
                Error(
                    PortableExecutionDiagnosticCodes.InvalidNode,
                    "A field path requires at least one initialized segment.",
                    location);
                return;
            }

            for (var index = 0; index < path.Segments.Length; index++)
            {
                var segment = path.Segments[index];
                if (!Enum.IsDefined(segment.Kind)
                    || segment.Kind == SegmentKind.Field && string.IsNullOrWhiteSpace(segment.Segment)
                    || segment.Kind == SegmentKind.Element && segment.Segment is not null)
                {
                    Error(
                        PortableExecutionDiagnosticCodes.InvalidNode,
                        "A field path contains a malformed or unrecognized segment.",
                        Index(location, index));
                }
            }
        }

        ObservationStructure ValidateObservation(ObservationValue value, Location location, int depth = 0)
        {
            var owner = value.CompositeStorage;
            if (owner is not null && ObservationStructures.TryGet(owner, out var prepared))
            {
                ApplyJsonRequirements(prepared, depth);
                return prepared;
            }
            var start = DiagnosticCount;
            var structure = new ObservationStructure(-1,
                value.Kind == ObservationValueKind.Bytes
                || value.Kind == ObservationValueKind.String && RequiresJsonNormalization(value.String), 1);
            switch (value.Kind)
            {
                case ObservationValueKind.Undefined:
                    Error(
                        PortableExecutionDiagnosticCodes.UndefinedObservation,
                        "Undefined cannot represent a portable value; use an explicit Missing, Absent, or Unknown state.",
                        location);
                    break;
                case ObservationValueKind.Null:
                case ObservationValueKind.Int64:
                case ObservationValueKind.Decimal:
                case ObservationValueKind.Bool:
                case ObservationValueKind.Bytes:
                    break;
                case ObservationValueKind.Double:
                    if (!double.IsFinite(value.Double))
                    {
                        Error(
                            PortableExecutionDiagnosticCodes.NonFiniteNumber,
                            "Portable doubles must be finite.",
                            location);
                    }
                    break;
                case ObservationValueKind.String:
                    if (value.String is null)
                        MalformedObservation(value.Kind, location);
                    break;
                case ObservationValueKind.DateTimeOffset:
                    if (!value.TryGetDateTimeOffset(out _))
                        MalformedObservation(value.Kind, location);
                    break;
                case ObservationValueKind.DateOnly:
                    if (!value.TryGetDateOnly(out _))
                        MalformedObservation(value.Kind, location);
                    break;
                case ObservationValueKind.TimeOnly:
                    if (!value.TryGetTimeOnly(out _))
                        MalformedObservation(value.Kind, location);
                    break;
                case ObservationValueKind.TimeSpan:
                    if (!value.TryGetTimeSpan(out _))
                        MalformedObservation(value.Kind, location);
                    break;
                case ObservationValueKind.Object:
                    if (value.Fields is null)
                    {
                        MalformedObservation(value.Kind, location);
                        break;
                    }
                    var visitor = new ObservationFieldValidator(this, location, depth + 1);
                    ObservationFieldTraversal.Visit(value.Fields, ref visitor);
                    structure = visitor.Structure;
                    break;
                case ObservationValueKind.Array:
                    if (value.Array.IsDefault)
                    {
                        MalformedObservation(value.Kind, location);
                        break;
                    }
                    structure = new(0, false, 1);
                    for (var index = 0; index < value.Array.Length; index++)
                        structure = structure.Include(ValidateObservation(value.Array[index], Index(location, index), depth + 1));
                    break;
                default:
                    Error(
                        PortableExecutionDiagnosticCodes.MalformedObservation,
                        $"Observation kind '{(int)value.Kind}' is not recognized.",
                        location);
                    break;
            }
            ApplyJsonRequirements(structure, depth);
            if (owner is not null && structure.Nodes >= MinimumPreparedObservationNodes && DiagnosticCount == start)
                ObservationStructures.Publish(owner, structure);
            return structure;
        }

        void ApplyJsonRequirements(ObservationStructure structure, int depth)
        {
            if (jsonDepthLimit > 0 && (structure.RequiresNormalization
                || structure.ContainerDepth >= 0 && structure.ContainerDepth >= jsonDepthLimit - depth))
                RequiresJsonRoundTrip = true;
        }


        struct ObservationFieldValidator(ValidationContext context, Location location, int depth) : IObservationFieldVisitor
        {
            internal ObservationStructure Structure;
            public void Visit<TEnumerator>(TEnumerator fields, bool canonical)
                where TEnumerator : IEnumerator<KeyValuePair<string, ObservationValue>>
                => Structure = context.ValidateObservationFields(fields, location, canonical, depth);
        }

        ObservationStructure ValidateObservationFields<TEnumerator>(TEnumerator fields, Location location, bool canonical, int depth)
            where TEnumerator : IEnumerator<KeyValuePair<string, ObservationValue>>
        {
            List<(string Name, int Start, int Count)>? failures = null;
            var structure = new ObservationStructure(0, false, 1);
            try
            {
                while (fields.MoveNext())
                {
                    var field = fields.Current;
                    var start = DiagnosticCount;
                    structure = structure.Include(ValidateObservationField(field, location, depth));
                    if (!canonical && DiagnosticCount != start)
                        (failures ??= []).Add((field.Key, start, DiagnosticCount - start));
                }
                if (failures is { Count: > 1 })
                    OrderObservationFailures(failures);
            }
            finally { fields.Dispose(); }
            return structure;
        }

        void OrderObservationFailures(List<(string Name, int Start, int Count)> failures)
        {
            // Order only diagnostic groups, never revisit invalid subtrees. Each group's nested
            // diagnostics already have depth-first ordering and rendered, independent locations.
            var start = failures[0].Start;
            var count = DiagnosticCount - start;
            failures.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));
            var ordered = ArrayPool<DocumentValidationDiagnostic>.Shared.Rent(count);
            try
            {
                var next = 0;
                foreach (var group in failures)
                    for (var index = 0; index < group.Count; index++)
                        ordered[next++] = diagnostics![group.Start + index];
                for (var index = 0; index < count; index++)
                    diagnostics![start + index] = ordered[index];
            }
            finally
            {
                ordered.AsSpan(0, count).Clear();
                ArrayPool<DocumentValidationDiagnostic>.Shared.Return(ordered);
            }
        }

        ObservationStructure ValidateObservationField(KeyValuePair<string, ObservationValue> field, Location location, int depth)
        {
            if (string.IsNullOrWhiteSpace(field.Key))
                Error(
                    PortableExecutionDiagnosticCodes.MalformedObservation,
                    "Object observation property names must be non-empty.",
                    location);
            var structure = ValidateObservation(field.Value, Child(location, field.Key), depth);
            return RequiresJsonNormalization(field.Key) ? structure with { RequiresNormalization = true } : structure;
        }

        static bool RequiresJsonNormalization(string? text)
        {
            if (text is null) return false;
            var source = text.AsSpan();
            for (var index = 0; index < source.Length; index++)
            {
                if (char.IsHighSurrogate(source[index]))
                {
                    if (++index >= source.Length || !char.IsLowSurrogate(source[index])) return true;
                }
                else if (char.IsLowSurrogate(source[index])) return true;
            }
            return false;
        }

        void MalformedObservation(ObservationValueKind kind, Location location) =>
            Error(
                PortableExecutionDiagnosticCodes.MalformedObservation,
                $"Observation kind '{kind}' does not contain a valid payload.",
                location);

        Compatibility MatchType(TypeRef? type, ObservationValue value, int remainingDepth)
        {
            if (remainingDepth < 0)
                return Compatibility.Unresolved;
            if (type is null || value.Kind is ObservationValueKind.Undefined or ObservationValueKind.Null)
                return Compatibility.Incompatible;
            if (type is ScalarTypeRef or EnumTypeRef or EntityReferenceTypeRef or QuantityTypeRef or JsonTypeRef)
                return FromLocalCompatibility(ValueContractSemantics.Evaluate(type, value));
            if (type is ArrayTypeRef array)
                return MatchArrayLocallyOrResolve(array, value, remainingDepth);
            if (type is ObjectTypeRef objectType)
                return MatchObjectLocallyOrResolve(objectType, value, remainingDepth);
            if (type is NamedTypeRef named)
                return MatchNamed(named, value, remainingDepth);
            if (type is OpaqueRuntimeTypeRef)
                return Compatibility.Unresolved;

            return Compatibility.Incompatible;
        }

        Compatibility MatchArrayLocallyOrResolve(
            ArrayTypeRef type,
            ObservationValue value,
            int remainingDepth)
        {
            var local = ValueContractSemantics.Evaluate(type, value);
            return local == ValueConstantCompatibility.Unknown
                ? MatchArray(type, value, remainingDepth)
                : FromLocalCompatibility(local);
        }

        Compatibility MatchObjectLocallyOrResolve(
            ObjectTypeRef type,
            ObservationValue value,
            int remainingDepth)
        {
            var local = ValueContractSemantics.Evaluate(type, value);
            return local == ValueConstantCompatibility.Unknown
                ? MatchObject(type, value, remainingDepth)
                : FromLocalCompatibility(local);
        }

        Compatibility MatchArray(ArrayTypeRef type, ObservationValue value, int remainingDepth)
        {
            if (value.Kind != ObservationValueKind.Array || value.Array.IsDefault)
                return Compatibility.Incompatible;

            var result = Compatibility.Compatible;
            foreach (var item in value.Array)
                result = Combine(result, MatchType(type.ElementType, item, remainingDepth - 1));
            return result;
        }

        Compatibility MatchObject(ObjectTypeRef type, ObservationValue value, int remainingDepth)
        {
            if (value.Kind != ObservationValueKind.Object || value.Fields is null)
                return Compatibility.Incompatible;

            var result = Compatibility.Compatible;
            foreach (var field in type.Fields)
            {
                if (field is null || string.IsNullOrWhiteSpace(field.Name) || field.Type is null)
                    return Compatibility.Unresolved;
                if (!value.Fields.TryGetValue(field.Name, out var fieldValue))
                {
                    if (field.Presence == FieldPresence.Required)
                        return Compatibility.Incompatible;
                    continue;
                }
                result = Combine(
                    result,
                    MatchField(
                        field.Type,
                        field.Cardinality,
                        field.Nullability,
                        fieldValue,
                        remainingDepth - 1));
            }
            return result;
        }

        Compatibility MatchNamed(NamedTypeRef named, ObservationValue value, int remainingDepth)
        {
            if (graph is null || !graph.TryGetType(named.TypeId, out var definition))
                return Compatibility.Unresolved;
            if (remainingDepth < 0)
                return Compatibility.Unresolved;

            return definition switch
            {
                TypeDefinition.Structural structural => MatchStructural(
                    structural,
                    value,
                    remainingDepth),
                TypeDefinition.Enum enumType => MatchNamedEnum(enumType, value),
                TypeDefinition.Union union => MatchUnion(union, value, remainingDepth),
                _ => Compatibility.Incompatible
            };
        }

        Compatibility MatchStructural(
            TypeDefinition.Structural structural,
            ObservationValue value,
            int remainingDepth)
        {
            if (value.Kind != ObservationValueKind.Object || value.Fields is null)
                return Compatibility.Incompatible;

            if (!ConstraintSemantics.IsSatisfied(value, structural.Constraints, structural: structural)) return Compatibility.Incompatible;
            var result = Compatibility.Compatible;
            foreach (var field in structural.Fields)
            {
                if (field is null || field.Type is null)
                    return Compatibility.Unresolved;
                var present = ConstraintSemantics.TryGetField(value.Fields, field.Name.Value, out var fieldValue);
                if (!ConstraintSemantics.IsSatisfied(fieldValue, field.Constraints, objectType: field.Type as ObjectTypeRef)) return Compatibility.Incompatible;
                if (!present)
                {
                    if (field.Presence == FieldPresence.Required)
                        return Compatibility.Incompatible;
                    continue;
                }
                result = Combine(
                    result,
                    MatchField(
                        field.Type,
                        field.Cardinality,
                        field.Nullability,
                        fieldValue,
                        remainingDepth - 1));
            }
            return result;
        }

        Compatibility MatchNamedEnum(TypeDefinition.Enum type, ObservationValue value)
        {
            foreach (var enumValue in type.Values)
            {
                if (enumValue is not null
                    && PrimitiveTypeSemantics.MatchesLiteral(type.Underlying, enumValue.SerializedValue, value))
                {
                    return Compatibility.Compatible;
                }
            }
            return Compatibility.Incompatible;
        }

        Compatibility MatchUnion(TypeDefinition.Union type, ObservationValue value, int remainingDepth)
        {
            if (value.Kind != ObservationValueKind.Object
                || value.Fields is null
                || type.Discriminator is null
                || !value.Fields.TryGetValue(type.Discriminator.FieldName, out var discriminator))
            {
                return Compatibility.Incompatible;
            }

            foreach (var unionCase in type.Cases)
            {
                if (unionCase is not null
                    && PrimitiveTypeSemantics.MatchesLiteral(type.Discriminator.Type, unionCase.DiscriminatorValue, discriminator))
                {
                    return MatchType(unionCase.Type, value, remainingDepth - 1);
                }
            }
            return Compatibility.Incompatible;
        }

        Compatibility MatchShape(Shape shape, ObservationValue value, int remainingDepth)
        {
            if (value.Kind != ObservationValueKind.Object || value.Fields is null)
                return Compatibility.Incompatible;

            if (!ConstraintSemantics.IsSatisfied(value, shape.Constraints, shape: shape)) return Compatibility.Incompatible;
            var result = Compatibility.Compatible;
            foreach (var field in shape.Fields)
            {
                if (field is null || field.Type is null)
                    return Compatibility.Unresolved;
                var present = value.Fields.TryGetValue(field.Name.Value, out var fieldValue);
                if (!ConstraintSemantics.IsSatisfied(fieldValue, field.Constraints, objectType: field.Type as ObjectTypeRef)) return Compatibility.Incompatible;
                if (!present)
                {
                    if (field.Presence == FieldPresence.Required)
                        return Compatibility.Incompatible;
                    continue;
                }
                result = Combine(
                    result,
                    MatchField(
                        field.Type,
                        field.Cardinality,
                        field.Nullability,
                        fieldValue,
                        remainingDepth - 1));
            }
            return result;
        }

        Compatibility MatchField(
            TypeRef type,
            FieldCardinality cardinality,
            FieldNullability nullability,
            ObservationValue value,
            int remainingDepth)
        {
            if (value.Kind == ObservationValueKind.Null)
                return FromBoolean(nullability == FieldNullability.Nullable);
            if (value.Kind == ObservationValueKind.Undefined)
                return Compatibility.Incompatible;
            return cardinality == FieldCardinality.Many
                ? MatchArray(new ArrayTypeRef(type), value, remainingDepth)
                : MatchType(type, value, remainingDepth);
        }

        static Compatibility Combine(Compatibility left, Compatibility right)
        {
            if (left == Compatibility.Incompatible || right == Compatibility.Incompatible)
                return Compatibility.Incompatible;
            if (left == Compatibility.Unresolved || right == Compatibility.Unresolved)
                return Compatibility.Unresolved;
            return Compatibility.Compatible;
        }

        static Compatibility FromBoolean(bool value) =>
            value ? Compatibility.Compatible : Compatibility.Incompatible;

        static Compatibility FromLocalCompatibility(ValueConstantCompatibility value) => value switch
        {
            ValueConstantCompatibility.Compatible => Compatibility.Compatible,
            ValueConstantCompatibility.Incompatible => Compatibility.Incompatible,
            _ => Compatibility.Unresolved
        };

        void Error(string code, string message, Location location) =>
            (diagnostics ??= []).Add(new(code, DiagnosticSeverity.Error, message, location.ToString()));

        static Location Child(Location location, string segment) => location.Append(new(segment, 0));
        static Location Index(Location location, int index) => location.Append(new(null, index));

        public readonly record struct Segment(string? Name, int Index);

        // Locations are traversal-scoped cursors, never retained. A child overwrites only its depth;
        // ancestors remain intact. Error eagerly snapshots a pointer before traversal continues.
        public readonly struct Location(ValidationContext owner, int depth)
        {
#if DEBUG
            readonly long generation = owner.generation;
            internal bool IsCurrentLease => owner.leased && generation == owner.generation;
            readonly Segment[] expectedPrefix = depth == 0 ? [] : owner.segments!.AsSpan(0, depth).ToArray();
#endif
            [Conditional("DEBUG")]
            void AssertCurrent()
            {
#if DEBUG
                Debug.Assert(IsCurrentLease,
                    "A validation location was used after its owner's lease ended or the owner was rented again.");
                if (!IsCurrentLease) return; // Do not inspect a returned or another lease's segment buffer.
                for (var index = 0; index < depth; index++)
                    Debug.Assert(owner.segments![index] == expectedPrefix[index],
                        "A validation location was reused after a sibling overwrote its cursor. Build and consume child locations in traversal order.");
#endif
            }

            public Location Append(Segment segment)
            {
                AssertCurrent();
                owner.SetSegment(depth, segment);
                return new(owner, depth + 1);
            }

            public override string ToString()
            {
                AssertCurrent();
                if (depth == 0)
                    return "/";
                var builder = new StringBuilder();
                for (var index = 0; index < depth; index++)
                {
                    builder.Append('/');
                    var segment = owner.segments![index];
                    if (segment.Name is null)
                        builder.Append(segment.Index.ToString(CultureInfo.InvariantCulture));
                    else
                        foreach (var character in segment.Name)
                        {
                            if (character == '~') builder.Append("~0");
                            else if (character == '/') builder.Append("~1");
                            else builder.Append(character);
                        }
                }
                return builder.ToString();
            }
        }
    }
}
