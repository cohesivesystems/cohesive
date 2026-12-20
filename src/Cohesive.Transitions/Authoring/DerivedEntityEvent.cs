using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Linq.Expressions;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.IR;

namespace Cohesive.Transitions.Authoring;

/// <summary>Entity-owned business vocabulary. Each producer derives a contract for this exact revision.</summary>
/// <typeparam name="TEntity">Owning entity state.</typeparam>
public sealed class EntityEvent<TEntity> where TEntity : notnull
{
    internal EntityEvent(ShapeId entityId, ValueContract owner, ExecutionDefinitionId id, ExecutionRevisionId revision)
        => (EntityId, Owner, Id, Revision) = (entityId, owner, id, revision);

    internal ShapeId EntityId { get; }

    internal ValueContract Owner { get; }
    /// <summary>Stable identity of the business fact.</summary>
    public ExecutionDefinitionId Id { get; }
    /// <summary>Version shared by the payload and its evolution.</summary>
    public ExecutionRevisionId Revision { get; }
}

/// <summary>Canonical event and pure replay documents derived from a producing transition.</summary>
public sealed class DerivedEntityEvent
{
    internal DerivedEntityEvent(ShapeId entityId, ExecutionDefinitionDocument contract, ExecutionDefinitionDocument evolution)
        => (EntityId, Contract, Evolution) = (entityId, contract, evolution);

    /// <summary>Identity of the declaring entity.</summary>
    public ShapeId EntityId { get; }

    /// <summary>Domain event contract used by the command's emission.</summary>
    public ExecutionDefinitionDocument Contract { get; }
    /// <summary>Exact transition from prior state and payload to the new state.</summary>
    public ExecutionDefinitionDocument Evolution { get; }

    sealed record Archive(int Format, string Entity, JsonElement Contract, JsonElement Evolution, string Fingerprint);

    // Bind the owner and both independently fingerprinted documents as one release unit.
    // This detects accidental substitution. The release channel must still be trusted.
    static string Fingerprint(string entity, ExecutionDefinitionDocument contract, ExecutionDefinitionDocument evolution) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            "cohesive.entity-event/v1", entity, contract.Metadata.Fingerprint.Value, evolution.Metadata.Fingerprint.Value
        })));

    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    /// <summary>Export the portable event contract and reducer without the command or its CLR types.</summary>
    /// <returns>A versioned JSON archive for a trusted release artifact.</returns>
    public string ToJson()
    {
        static JsonElement Document(ExecutionDefinitionDocument document) =>
            JsonSerializer.Deserialize<JsonElement>(ExecutionDefinitionJsonSerializer.GetCanonicalBytes(document));
        return JsonSerializer.Serialize(new Archive(1, EntityId.Value, Document(Contract), Document(Evolution),
            Fingerprint(EntityId.Value, Contract, Evolution)), Options);
    }

    /// <summary>Restore an exact contract and straight-line reducer from a trusted release artifact.</summary>
    /// <param name="json">The archive produced by <see cref="ToJson"/>.</param>
    /// <returns>A definition suitable for historical registration without a command.</returns>
    /// <exception cref="JsonException">Invalid archive, fingerprint, contract or evolution.</exception>
    public static DerivedEntityEvent FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (JsonSerializer.Deserialize<Archive>(json, Options) is not
            { Format: 1, Contract.ValueKind: JsonValueKind.Object, Evolution.ValueKind: JsonValueKind.Object } archive ||
            string.IsNullOrWhiteSpace(archive.Entity))
            throw new JsonException("Expected a version 1 entity event archive.");
        var contractCheck = InteractionContractDocuments.TryDeserialize(archive.Contract.GetRawText(),
            out var contract, out var interaction);
        if (!contractCheck.IsValid || contract is null || interaction is not DomainEventContractDefinition fact)
            throw new JsonException("Expected a valid domain event contract: " +
                string.Join(", ", contractCheck.Diagnostics.Select(d => d.Message)));
        var check = TransitionDefinitionDocuments.TryDeserialize(archive.Evolution.GetRawText(),
            out var evolution, out var transition);
        if (!check.IsValid || evolution is null || transition is null)
            throw new JsonException("Invalid event evolution: " + string.Join(", ", check.Diagnostics.Select(d => d.Message)));

        var key = contract.Reference;
        if (evolution.Reference.DefinitionId.Value != key.DefinitionId.Value + "/evolve" ||
            evolution.Reference.RevisionId != key.RevisionId || fact.Payload.Revision.Value != key.RevisionId.Value ||
            fact.Payload.Contract.Type is not ObjectTypeRef || transition.Input != fact.Payload.Contract)
            throw new JsonException("The contract and evolution must agree on event identity, revision and payload.");

        if (archive.Fingerprint != Fingerprint(archive.Entity, contract, evolution))
            throw new JsonException("The entity and event documents do not match the archive fingerprint.");

        var steps = transition.Body.Steps;
        if (transition.MachineBinding is not null || transition.SubjectCreation is not null ||
            !transition.Preconditions.IsEmpty || !transition.Invariants.IsEmpty || steps.IsEmpty ||
            steps[^1] is not OutcomeTransitionNode { Disposition: TransitionOutcomeDisposition.Applied } done ||
            done.Value != Expr.Const(true) ||
            steps.Take(steps.Length - 1).Any(step => step is not (LetTransitionNode or UpdateTransitionNode)))
            throw new JsonException("Expected a pure derived event reducer with an applied outcome.");
        return new(new(archive.Entity), contract, evolution);
    }
}

/// <summary>Additional business context retained alongside the inferred replay inputs.</summary>
/// <typeparam name="TInput">Command input.</typeparam>
public sealed class EventPayloadBuilder<TInput>
{
    readonly Func<LambdaExpression, string> resolve;
    internal EventPayloadBuilder(Func<LambdaExpression, string> resolve) => this.resolve = resolve;
    internal HashSet<string> Fields { get; } = new(StringComparer.Ordinal);

    /// <summary>Retain one direct command member, once even if already required for replay.</summary>
    /// <typeparam name="TValue">Member type.</typeparam>
    /// <param name="member">Direct input field selector.</param>
    /// <returns>This payload builder.</returns>
    /// <exception cref="ArgumentException">The selector is not a direct member.</exception>
    public EventPayloadBuilder<TInput> Include<TValue>(Expression<Func<TInput, TValue>> member)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (member.Body is not MemberExpression field || field.Expression != member.Parameters[0])
            throw new ArgumentException("Include requires a direct command member.", nameof(member));
        Fields.Add(resolve(member));
        return this;
    }
}

/// <summary>Declare business facts and derive their payloads and replay semantics.</summary>
public static class EntityEventAuthoring
{
    /// <summary>Declare a versioned event for one entity.</summary>
    /// <param name="entity">Owning entity.</param>
    /// <param name="id">Stable event identity.</param>
    /// <param name="revision">Version of the payload and replay contract.</param>
    /// <typeparam name="TEntity">Entity state.</typeparam>
    /// <returns>A declaration reusable by compatible producers.</returns>
    /// <exception cref="ArgumentException">An identity is missing.</exception>
    public static EntityEvent<TEntity> Event<TEntity>(this DomainEntity<TEntity> entity,
        ExecutionDefinitionId id, ExecutionRevisionId revision) where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(id.Value);
        ArgumentException.ThrowIfNullOrWhiteSpace(revision.Value);
        return new(entity.Definition.Shape.Id, ValueContract.FromShape(entity.Definition.Shape), id, revision);
    }

    /// <summary>Declare an entity-scoped event at revision 1.</summary>
    /// <param name="entity">Owning entity.</param>
    /// <param name="name">Domain name appended to the entity's event namespace.</param>
    /// <typeparam name="TEntity">Entity state.</typeparam>
    /// <returns>A reusable event declaration.</returns>
    /// <exception cref="ArgumentException">The name is missing.</exception>
    public static EntityEvent<TEntity> Event<TEntity>(this DomainEntity<TEntity> entity, string name)
        where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return entity.Event(new($"{entity.Definition.Shape.Id.Value}/events/{name}"), new("1"));
    }
}

internal sealed record EventDeclaration(ShapeId EntityId, ExecutionDefinitionId Id, ExecutionRevisionId Revision,
    ImmutableHashSet<string> Includes, int Index, AuthoredTransitionSource Source, DeclaredPayload? Declared = null)
{
    internal (TransitionDefinition Command, DerivedEntityEvent Event) Derive(
        TransitionDefinition command, TransitionAuthoringMetadata metadata,
        Action<object, AuthoredTransitionSource> register)
    {
        var steps = command.Body.Steps;
        if (command.SubjectCreation is not null || command.MachineBinding is not null ||
            steps.LastOrDefault() is not OutcomeTransitionNode { Disposition: TransitionOutcomeDisposition.Applied } ||
            steps.SkipLast(1).Any(s => s is not (UpdateTransitionNode or LetTransitionNode or EmitTransitionNode)))
            throw new NotSupportedException("Derived events require straight-line updates to an existing, machine-free entity and a final applied outcome.");
        if (Index >= steps.Length || Id == metadata.DefinitionId)
            throw new ArgumentException("Emit before the terminal outcome and use a distinct event identity.");

        if (steps.OfType<EmitTransitionNode>().Any(e => e.Contract.DefinitionId == Id))
            throw new ArgumentException($"A derived event '{Id.Value}' must have one emission per command.");
        var substitution = Declared?.Bind(command);
        var (type, replay) = Slice(command, metadata, substitution);
        var payload = new ValueContract(type);
        var provenance = new ExecutionProvenance(new("cohesive.transitions.events/v1"), new(Id.Value), DocumentOrigin.Generated);
        var contract = Declared?.Document ?? InteractionContractDocuments.Create(Id, Revision,
            new DomainEventContractDefinition(new(payload, new(Revision.Value))), provenance);
        var validation = InteractionContractDocuments.Validate(contract);
        if (!validation.IsValid)
            throw new ArgumentException(string.Join(Environment.NewLine, validation.Diagnostics.Select(d => d.Message)));
        var expression = substitution?.Population ?? new CallExpr(ExprFunctionNames.Object,
            [.. type.Fields.SelectMany(f => new[] { Expr.Const(f.Name), Expr.Param(f.Name) })], payload.Type);
        var emit = new EmitTransitionNode(new("event/emit"), contract.Reference, expression);
        register(emit, Source);
        var body = new SequenceTransitionNode(command.Body.Id, steps.Insert(Index, emit));
        var updated = new TransitionDefinition(command.Input, command.Observation, command.Outcome,
            command.Preconditions, body, command.Invariants);

        var evolution = BuildEvolution(payload, command.Observation, replay, provenance);
        return (updated, new(EntityId, contract, evolution));
    }

    (ObjectTypeRef Type, List<TransitionNode> Updates) Slice(
        TransitionDefinition command, TransitionAuthoringMetadata metadata, EventSubstitution? substitution)
    {
        // Analyze the complete body so a declaration cannot omit assignments authored after Emit.
        var source = TransitionDefinitionDocuments.Create(metadata.DefinitionId, metadata.RevisionId, command, metadata.Provenance);
        var compilation = TransitionStaticCompiler.Compile(source);
        if (!compilation.IsSuccessful)
            throw new ArgumentException(string.Join(Environment.NewLine, compilation.Validation.Diagnostics.Select(d => d.Message)));
        var sites = compilation.Plan!.Analysis.ExpressionSites.ToLookup(s => s.Node);
        var fields = Declared is null ? Includes.ToBuilder() : null;
        // Retain one affected state path through each local for replay diagnostics.
        var locals = new Dictionary<ValueBindingId, FieldPath>();
        var replay = new List<TransitionNode>();
        // Backward slice through lexical locals. Exclude guards, outcomes, invariants and other emissions.
        foreach (var step in command.Body.Steps.Reverse())
        {
            FieldPath path;
            if (step is UpdateTransitionNode update)
            {
                if (substitution is not null && substitution.TryRestore(update, out var restored))
                {
                    // Do not retain the original assignment's command parameters or locals.
                    replay.Add(restored);
                    continue;
                }
                path = update.Path;
            }
            else if (step is not LetTransitionNode let || !locals.TryGetValue(let.Binding, out path))
                continue;
            if (substitution is not null)
            {
                replay.Add(substitution.Rewrite(step, path, locals));
                continue;
            }
            replay.Add(step);
            foreach (var site in sites[step.Id])
            {
                var analysis = site.Analysis;
                if (analysis.BindingUses.Any(b => b.Binding == TransitionBindingIds.Input) ||
                    analysis.Requirements.Fields.Any(f => f.Binding == TransitionBindingIds.Input))
                    throw new NotSupportedException("Select direct command fields for replay. Whole or nested input reads require an explicit event mapping.");
                fields?.UnionWith(analysis.Requirements.Parameters);
                foreach (var local in analysis.Requirements.Bindings)
                    locals.TryAdd(local, path);
                foreach (var field in analysis.Requirements.Fields)
                    if (field.Binding is { } binding)
                        locals.TryAdd(binding, path);
            }
        }
        replay.Reverse();
        if (fields is null)
            return (Declared!.Type, replay);
        var members = command.Input.Type is ObjectTypeRef input ? input.Fields : [];
        var selected = members.Where(f => fields.Contains(f.Name)).OrderBy(f => f.Name, StringComparer.Ordinal).ToImmutableArray();
        if (selected.Length != fields.Count)
            throw new ArgumentException("A selected event field is absent from the command schema.");
        return (new ObjectTypeRef(selected), replay);
    }

    ExecutionDefinitionDocument BuildEvolution(ValueContract payload, ValueContract observation,
        List<TransitionNode> replay, ExecutionProvenance provenance)
    {
        // Producer node IDs and result contracts must not change the identity of a replay rule.
        var nodes = replay.Select((step, i) =>
        {
            var id = new ExecutionNodeId(FormattableString.Invariant($"event/step/{i}"));
            return step switch
            {
                UpdateTransitionNode update => (TransitionNode)new UpdateTransitionNode(id, update.Path, update.Operation),
                LetTransitionNode local => new LetTransitionNode(id, local.Binding, local.Contract, local.Value),
                _ => throw new InvalidOperationException()
            };
        });
        var done = new OutcomeTransitionNode(new("event/done"), TransitionOutcomeDisposition.Applied, Expr.Const(true));
        var evolution = new TransitionDefinition(payload, observation, new(new ScalarTypeRef(ScalarTypeKind.Bool)),
            [], new(new("event/body"), [.. nodes, done]));
        var document = TransitionDefinitionDocuments.Create(new(Id.Value + "/evolve"), Revision, evolution, provenance);
        var result = TransitionStaticCompiler.Compile(document);
        if (!result.IsSuccessful)
            throw new ArgumentException(string.Join(Environment.NewLine, result.Validation.Diagnostics.Select(d => d.Message)));
        return document;
    }
}
