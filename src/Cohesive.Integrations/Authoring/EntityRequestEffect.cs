using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Authoring;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.IR;

namespace Cohesive.Integrations.Authoring;

/// <summary>One field test in the portable entity request profile.</summary>
public enum EffectFieldTest
{
    /// <summary>The flag is set.</summary>
    True,
    /// <summary>The flag is clear.</summary>
    False,
    /// <summary>No reference is recorded.</summary>
    Empty,
    /// <summary>A reference is present.</summary>
    Nonempty,
    /// <summary>Exact text or serialized enumeration value.</summary>
    EqualsText
}

/// <summary>A necessary state check with its source admission node, when derived.</summary>
/// <param name="Field">Direct entity field.</param>
/// <param name="Test">Required value.</param>
/// <param name="Node">Guard identity, or null for an implicit receipt or obligation test.</param>
public sealed record EffectCondition(FieldPath Field, EffectFieldTest Test, ExecutionNodeId? Node)
{
    /// <summary>Expected stored value for an equality condition.</summary>
    public string? ExpectedText { get; internal init; }

    internal bool Matches(ObservationValue row)
    {
        if (!row.TryGetField(Field, out var value))
            throw new InvalidOperationException($"Missing effect field '{Field}'.");
        return Test switch
        {
            EffectFieldTest.True or EffectFieldTest.False when value.Kind == ObservationValueKind.Bool =>
                value.Bool == (Test == EffectFieldTest.True),
            EffectFieldTest.EqualsText when value.String is { } literal => literal == ExpectedText,
            EffectFieldTest.Empty or EffectFieldTest.Nonempty when value.String is { } text =>
                (text.Length == 0) == (Test == EffectFieldTest.Empty),
            _ => throw new InvalidOperationException($"Invalid effect field '{Field}' for {Test}.")
        };
    }
}

/// <summary>One direct assignment from entity state to the provider input.</summary>
/// <param name="Source">Entity field.</param>
/// <param name="Target">Request input field.</param>
public sealed record EffectInputField(FieldPath Source, FieldPath Target);

/// <summary>Observation of the local obligation. Provider history is independent evidence.</summary>
public enum EntityRequestStatus
{
    /// <summary>No obligation has been admitted.</summary>
    NotRequested,
    /// <summary>The local obligation awaits its prerequisites.</summary>
    Waiting,
    /// <summary>A keyed attempt is eligible, possibly after an unknown outcome.</summary>
    Ready,
    /// <summary>The local receipt has committed.</summary>
    Recorded
}

/// <summary>Portable inspection data. No client, polling policy or physical column names.</summary>
/// <param name="Request">Exact provider protocol.</param>
/// <param name="Completion">Exact receipt transition.</param>
/// <param name="Key">Durable provider identity.</param>
/// <param name="Input">Structural payload projection.</param>
/// <param name="Receipt">Retained reference on the entity.</param>
/// <param name="Reference">Reference in the response.</param>
/// <param name="Outstanding">Latched obligation flag, or null when row admission establishes the obligation.</param>
/// <param name="Conditions">Conjunction required for a new attempt.</param>
public sealed record EntityRequestDefinition(RequestContractReference Request, ExecutionDefinitionReference Completion,
    FieldPath Key, ImmutableArray<EffectInputField> Input, FieldPath Receipt, FieldPath Reference,
    FieldPath? Outstanding, ImmutableArray<EffectCondition> Conditions)
{
    /// <summary>Inspect a snapshot without contacting the provider or fabricating a receipt.</summary>
    /// <param name="row">Canonical entity observation.</param>
    /// <returns>Local status. A blocked attempt cannot settle an ambiguous provider outcome.</returns>
    /// <exception cref="InvalidOperationException">A required field is missing or malformed.</exception>
    public EntityRequestStatus Inspect(ObservationValue row)
    {
        if (Text(row, Receipt).Length != 0) return EntityRequestStatus.Recorded;
        var status = EntityRequestStatus.Ready;
        foreach (var condition in Conditions)
        {
            if (condition.Matches(row)) continue;
            if (condition.Field == Outstanding) return EntityRequestStatus.NotRequested;
            status = EntityRequestStatus.Waiting;
        }
        return status;
    }

    internal static string Text(ObservationValue row, FieldPath field) =>
        row.TryGetField(field, out var value) && value.String is { } text
            ? text : throw new InvalidOperationException($"Missing text at '{field}'.");

    internal ObservationValue Project(ObservationValue row) => Project(row, Input);

    internal static ObservationValue Project(ObservationValue row, ImmutableArray<EffectInputField> input) =>
        ObservationValue.FromFieldAssignments(input.Select(field => new KeyValuePair<FieldPath,ObservationValue>(
            field.Target, row.TryGetField(field.Source, out var value)
                ? value : throw new InvalidOperationException($"Missing input field '{field.Source}'."))));
}

/// <summary>Typed interpretation of a durable entity request and its receipt transition.</summary>
public sealed class EntityRequestEffect<TEntity,TInput,TReceipt,TOutcome> where TEntity : class
{
    internal EntityRequestEffect(DomainEntity<TEntity> entity, EntityRequestDefinition definition,
        Transition<TEntity,TReceipt,TOutcome> record)
    {
        Entity = entity;
        Definition = definition;
        Record = record;
    }

    /// <summary>Entity responsible for the obligation.</summary>
    public DomainEntity<TEntity> Entity { get; }
    /// <summary>Portable request, field dependencies and completion identity.</summary>
    public EntityRequestDefinition Definition { get; }
    /// <summary>The full transition must run on the current entity with the actual response.</summary>
    public Transition<TEntity,TReceipt,TOutcome> Record { get; }

    /// <summary>Project the input of an eligible attempt without invoking a provider.</summary>
    /// <param name="row">Canonical entity snapshot.</param>
    /// <returns>Stored key and mapped request payload.</returns>
    /// <exception cref="InvalidOperationException">The row is ineligible or malformed.</exception>
    public (string Key, TInput Input) Prepare(ObservationValue row)
    {
        if (Definition.Inspect(row) != EntityRequestStatus.Ready) throw new InvalidOperationException("The request is not eligible.");
        var key = EntityRequestDefinition.Text(row, Definition.Key);
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Missing durable request key.");
        return (key, Definition.Project(row).Deserialize<TInput>(bytesEncoding: ObservationBytesJsonEncoding.Base64String)!);
    }

    /// <summary>Extract the reference before recording a provider response.</summary>
    /// <param name="receipt">Confirmed response.</param>
    /// <returns>Reference to compare after the completion transition, or null for a missing value.</returns>
    public string? Reference(TReceipt receipt) =>
        ObservationValue.FromObject(receipt).TryGetField(Definition.Reference, out var value) ? value.String : null;

    /// <summary>Verify the exact identity and receipt before commit.</summary>
    /// <param name="state">Candidate state from the completion transition.</param>
    /// <param name="key">Identity sent to the provider.</param>
    /// <param name="reference">Confirmed reference.</param>
    /// <returns>True if the candidate retains both values.</returns>
    public bool Retains(TEntity state, string key, string reference) =>
        RetentionFailure(state, key, reference) is null;

    /// <summary>Check the candidate state without disclosing the provider key or receipt.</summary>
    public EffectRetentionFailure? RetentionFailure(TEntity state, string key, string reference)
    {
        var row = ObservationValue.FromObject(state);
        if (EntityRequestDefinition.Text(row, Definition.Key) != key) return EffectRetentionFailure.KeyMismatch;
        return EntityRequestDefinition.Text(row, Definition.Receipt) != reference ? EffectRetentionFailure.ReceiptMismatch : null;
    }
}

/// <summary>Reason a proposed completion cannot commit.</summary>
public enum EffectRetentionFailure
{
    /// <summary>The transition violated the effect's retained or consumed key policy.</summary>
    KeyMismatch,
    /// <summary>The committed reference would differ from the confirmed receipt.</summary>
    ReceiptMismatch,
    /// <summary>The decision would remain pending or its retained projection would differ.</summary>
    DecisionMismatch
}

/// <summary>Declare an entity-backed obligation independently of worker and transport.</summary>
public static class EntityEffects
{
    /// <summary>Derive delivery eligibility from state conditions in the receipt transition's Requires guards. Omit outstanding unless a separate stored Boolean flag records intent. Put predicates in Requires.</summary>
    /// <param name="entity">Owning entity.</param>
    /// <param name="request">Request with stable identity, reconciliation and retained outcomes.</param>
    /// <param name="key">Immutable provider key.</param>
    /// <param name="input">Record projection from direct entity fields.</param>
    /// <param name="record">Completion transition on this entity.</param>
    /// <param name="receipt">Entity text field, empty until the receipt commits.</param>
    /// <param name="reference">Provider reference on the typed result.</param>
    /// <param name="outstanding">Optional direct Boolean field for latched intent, such as row => row.Requested. Omit for guard-derived eligibility.</param>
    /// <returns>Inspectable definition and typed completion handle.</returns>
    /// <exception cref="ArgumentException">Fields or transition subject are incompatible.</exception>
    /// <exception cref="NotSupportedException">The request, projection or guard cannot be represented safely.</exception>
    public static EntityRequestEffect<TEntity,TInput,TReceipt,TOutcome> RequestEffect<TEntity,TInput,TReceipt,TOutcome>(
        this DomainEntity<TEntity> entity, RequestHandle<TInput,TReceipt> request,
        Expression<Func<TEntity,string>> key, Expression<Func<TEntity,TInput>> input,
        Transition<TEntity,TReceipt,TOutcome> record, Expression<Func<TEntity,string>> receipt,
        Expression<Func<TReceipt,string>> reference, Expression<Func<TEntity,bool>>? outstanding = null)
        where TEntity : class where TInput : notnull where TReceipt : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(record);
        var definition = record.Definition;
        if (!record.IsValid || definition.SubjectCreation != null ||
            definition.Observation != ValueContract.FromShape(entity.Definition.Shape))
            throw new ArgumentException("Completion must target the existing entity.", nameof(record));
        if (definition.MachineBinding != null)
            throw new NotSupportedException("Entity request eligibility does not cover machine edges.");

        var (author, fields) = Inputs(input);
        author.Clr.Shape<TReceipt>();
        var providerKey = Direct(key);
        var target = Direct(receipt);
        var response = Direct(reference);
        FieldPath? intent = null;
        if (outstanding is not null)
        {
            try
            {
                intent = Direct(outstanding);
            }
            catch (ArgumentException error)
            {
                throw new ArgumentException(
                    "Use a direct Boolean intent field such as row => row.Requested. " +
                    "For a predicate, put the state conditions in the completion transition's Requires guards " +
                    "and omit outstanding. Delivery derives eligibility from those guards.", nameof(outstanding), error);
            }
        }
        if (target == providerKey || fields.Any(f => f.Source == target))
            throw new ArgumentException("The receipt cannot supply its own key or input.", nameof(receipt));

        RequireScalar(entity, providerKey, ScalarTypeKind.String);
        RequireRetainedKey(record.Reference, definition.Body, providerKey);
        var conditions = Eligibility(entity, definition.StateConditionsForReceipt(target, response), target, intent);

        var contract = request.ForEntityEffect();
        return new(entity, new(contract, record.Reference, providerKey, fields, target, response, intent,
            conditions), record);

        FieldPath Direct<T,TValue>(Expression<Func<T,TValue>> selector)
        {
            var path = FieldPath.Capture(selector, author.Clr.ResolveMemberPath);
            return path.TryGetDirectFieldName(out _) ? path
                : throw new ArgumentException("Expected a direct field.", nameof(selector));
        }
    }

    static (ExpressionAuthoring Author, ImmutableArray<EffectInputField> Fields) Inputs<TEntity,TInput>(
        Expression<Func<TEntity,TInput>> input) where TEntity : notnull where TInput : notnull
    {
        var author = new ExpressionAuthoring();
        var source = author.Input<TEntity>("entity");
        author.Clr.Shape<TInput>();
        var projection = new ExpressionLowerer(author.Clr.ResolveMemberPath)
            .LowerProjection(input, [source], "request/input").RequireValue();
        var fields = projection.Assignments.Select(a => a.Value is FieldExpr field && field.Binding == source.Id
            && field.Path.TryGetDirectFieldName(out _) && a.Target.TryGetDirectFieldName(out _)
            ? new EffectInputField(field.Path, a.Target)
            : throw new NotSupportedException($"Request input '{a.Target}' requires a direct field.")).ToImmutableArray();

        return (author, fields);
    }

    /// <summary>Record either a successful receipt or a declared terminal refusal as a typed disposition.</summary>
    /// <remarks>Use direct mapped input fields. The transition must leave the guarded pending state.
    /// The retained projection must equal the full disposition, including any receipt, by value.</remarks>
    public static EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> DecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome>(
        this DomainEntity<TEntity> entity, RequestHandle<TInput,TResult> request,
        Expression<Func<TEntity,string>> key, Expression<Func<TEntity,TInput>> input,
        Transition<TEntity,TDisposition,TOutcome> record, Func<TEntity,TDisposition> retained)
        where TEntity : class where TInput : notnull where TResult : notnull where TDisposition : notnull
    {
        ArgumentNullException.ThrowIfNull(retained);
        return Decision(entity, request, key, input, record, (state, _, _) => retained(state), consumesKey: false);
    }

    /// <summary>Consume a pending key at completion and verify the decision using the original key and input.</summary>
    /// <remarks>The transition must leave the pending state and set the key to the empty string.
    /// Reconstruct the result from persisted state. Use the original request only for correlation fields.
    /// Give each newly admitted request a fresh key.</remarks>
    public static EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> DecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome>(
        this DomainEntity<TEntity> entity, RequestHandle<TInput,TResult> request,
        Expression<Func<TEntity,string>> key, Expression<Func<TEntity,TInput>> input,
        Transition<TEntity,TDisposition,TOutcome> record, Func<TEntity,string,TInput,TDisposition> consumed)
        where TEntity : class where TInput : notnull where TResult : notnull where TDisposition : notnull
    {
        ArgumentNullException.ThrowIfNull(consumed);
        return Decision(entity, request, key, input, record, consumed, consumesKey: true);
    }

    static EntityDecisionEffect<TEntity,TInput,TResult,TDisposition,TOutcome> Decision<TEntity,TInput,TResult,TDisposition,TOutcome>(
        DomainEntity<TEntity> entity, RequestHandle<TInput,TResult> request,
        Expression<Func<TEntity,string>> key, Expression<Func<TEntity,TInput>> input,
        Transition<TEntity,TDisposition,TOutcome> record, Func<TEntity,string,TInput,TDisposition> readback, bool consumesKey)
        where TEntity : class where TInput : notnull where TResult : notnull where TDisposition : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(record);
        var definition = record.Definition;
        if (!record.IsValid || definition.SubjectCreation != null || definition.MachineBinding != null ||
            definition.Observation != ValueContract.FromShape(entity.Definition.Shape))
            throw new ArgumentException("Completion must target the existing, non-machine entity.", nameof(record));
        var (author, fields) = Inputs(input);
        var identity = FieldPath.Capture(key, author.Clr.ResolveMemberPath);
        RequireScalar(entity, identity, ScalarTypeKind.String);
        if (!consumesKey) RequireRetainedKey(record.Reference, definition.Body, identity);
        var conditions = Eligibility(entity, definition.StateConditions());
        if (conditions.IsEmpty)
            throw new ArgumentException("Decision delivery requires a pending state guard.", nameof(record));
        return new(entity, request.ForEntityEffect(decision: true), identity, fields, conditions, record, readback, consumesKey);
    }

    // Reject fixed overwrites at registration, including branches. A computed value may
    // preserve the identity, so the transaction must still check the actual candidate.
    static void RequireRetainedKey(ExecutionDefinitionReference record, TransitionNode node, FieldPath key)
    {
        switch (node)
        {
            case SequenceTransitionNode sequence:
                foreach (var step in sequence.Steps) RequireRetainedKey(record, step, key);
                break;
            case ChoiceTransitionNode choice:
                foreach (var branch in choice.Cases) RequireRetainedKey(record, branch.Body, key);
                if (choice.Fallback != null) RequireRetainedKey(record, choice.Fallback.Body, key);
                break;
            case MatchTransitionNode match:
                foreach (var branch in match.Cases) RequireRetainedKey(record, branch.Body, key);
                if (match.Fallback != null) RequireRetainedKey(record, match.Fallback.Body, key);
                break;
            case UpdateTransitionNode update when update.Path == key &&
                update.Operation is RemoveTransitionPatch or SetTransitionPatch { Value: ConstantExpr or LiteralExpr }:
                throw new ArgumentException(
                    $"Completion '{record.DefinitionId.Value}' overwrites retained provider key '{key}' at '{node.Id}'. " +
                    "Preserve the key when recording the result. Clear it when starting the next operation.", nameof(record));
        }
    }

    static ImmutableArray<EffectCondition> Eligibility<TEntity>(DomainEntity<TEntity> entity,
        ImmutableArray<TransitionStateCondition> terms, FieldPath? receipt = null, FieldPath? outstanding = null)
        where TEntity : notnull
    {
        var conditions = new Dictionary<FieldPath, EffectCondition>();
        foreach (var term in terms) Add(Condition(term));
        if (receipt is { } target) Add(new(target, EffectFieldTest.Empty, null));
        if (outstanding is { } flag) Add(new(flag, EffectFieldTest.True, null));
        return [.. conditions.Values];

        void Add(EffectCondition condition)
        {
            var kind = condition.Test is EffectFieldTest.True or EffectFieldTest.False
                ? ScalarTypeKind.Bool : ScalarTypeKind.String;
            RequireScalar(entity, condition.Field, kind, condition.ExpectedText);
            if (conditions.TryAdd(condition.Field, condition)) return;
            var previous = conditions[condition.Field];
            if (previous.Test == condition.Test && previous.ExpectedText == condition.ExpectedText) return;
            // Equality to a non-empty label implies a redundant non-empty check.
            if (previous.Test == EffectFieldTest.EqualsText && condition.Test == EffectFieldTest.Nonempty) return;
            if (previous.Test == EffectFieldTest.Nonempty && condition.Test == EffectFieldTest.EqualsText)
            {
                conditions[condition.Field] = condition;
                return;
            }
            throw new ArgumentException($"Contradictory eligibility conditions on '{condition.Field}'.");
        }
    }

    static void RequireScalar<TEntity>(DomainEntity<TEntity> entity, FieldPath path, ScalarTypeKind kind, string? label = null) where TEntity : notnull
    {
        if (!path.TryGetDirectFieldName(out var name) || !entity.Definition.Fields.Any(f =>
            f.Name.Value == name &&
            f.Cardinality == FieldCardinality.Single && f.Nullability == FieldNullability.NonNullable &&
            (f.Type is ScalarTypeRef scalar && scalar.Kind == kind ||
             label != null && f.Type is EnumTypeRef enumeration && enumeration.Members.Contains(label))))
            throw new NotSupportedException(label == null
                ? $"Expected a direct, non-null {kind} field at '{path}'."
                : $"Expected a direct, non-null text field or a declared enum member at '{path}'.");
    }

    static EffectCondition Condition(TransitionStateCondition term)
    {
        var (id, predicate) = term;
        return predicate switch
        {
            FieldExpr flag => new(flag.Path, EffectFieldTest.True, id),
            UnaryExpr { Operator: UnaryOperator.Not, Operand: FieldExpr flag } => new(flag.Path, EffectFieldTest.False, id),
            BinaryExpr { Operator: BinaryOperator.Eq or BinaryOperator.Ne, Left: FieldExpr field } comparison
                when Boolean(comparison.Right) is { } value => Flag(field, comparison.Operator, value),
            BinaryExpr { Operator: BinaryOperator.Eq or BinaryOperator.Ne, Right: FieldExpr field } comparison
                when Boolean(comparison.Left) is { } value => Flag(field, comparison.Operator, value),
            BinaryExpr { Operator: BinaryOperator.Eq or BinaryOperator.Ne } b
                when b.Left is FieldExpr left && Empty(b.Right) => Text(left, b.Operator),
            BinaryExpr { Operator: BinaryOperator.Eq or BinaryOperator.Ne } b
                when b.Right is FieldExpr right && Empty(b.Left) => Text(right, b.Operator),
            BinaryExpr { Operator: BinaryOperator.Eq, Left: FieldExpr field } comparison
                when Literal(comparison.Right) is { Length: > 0 } text =>
                new(field.Path, EffectFieldTest.EqualsText, id) { ExpectedText = text },
            BinaryExpr { Operator: BinaryOperator.Eq, Right: FieldExpr field } comparison
                when Literal(comparison.Left) is { Length: > 0 } text =>
                new(field.Path, EffectFieldTest.EqualsText, id) { ExpectedText = text },
            _ => throw new NotSupportedException(
                $"Admission '{id}' requires a direct flag, an empty text comparison or equality to a text or enum label.")
        };

        EffectCondition Flag(FieldExpr field, BinaryOperator op, bool value) =>
            new(field.Path, (op == BinaryOperator.Eq) == value ? EffectFieldTest.True : EffectFieldTest.False, id);
        static bool? Boolean(Expr value) => value switch
        {
            ConstantExpr c when c.Value.TryGetBoolean(out var flag) => flag,
            LiteralExpr l when l.Value.TryGetBoolean(out var flag) => flag,
            _ => null
        };
        EffectCondition Text(FieldExpr field, BinaryOperator op) =>
            new(field.Path, op == BinaryOperator.Eq ? EffectFieldTest.Empty : EffectFieldTest.Nonempty, id);
        static string? Literal(Expr value) => value switch
        {
            ConstantExpr c => c.Value.String,
            LiteralExpr l => l.Value.String,
            _ => null
        };
        static bool Empty(Expr value) => value is ConstantExpr { Value.String: "" } or LiteralExpr { Value.String: "" };
    }
}
