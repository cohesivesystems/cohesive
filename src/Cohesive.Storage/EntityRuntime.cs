using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Model;

namespace Cohesive.Storage;

/// <summary>Immutable, placement-independent conventions for one canonical entity.</summary>
public abstract class EntityRuntime
{
    private protected EntityRuntime(EntityDefinition definition, EntityAuditPolicy? auditPolicy, bool recoverable, EntityEventPolicy? events) =>
        (Definition, AuditPolicy, RequiresRecovery, Events) = (definition, auditPolicy, recoverable, events);

    /// <summary>Authoritative stream requirement, or null for ordinary storage.</summary>
    public EntityEventPolicy? Events { get; }

    /// <summary>Require private, transactionally retained replacements and offline projection repair.</summary>
    public bool RequiresRecovery { get; }

    /// <summary>The exact model authority used by this runtime.</summary>
    public EntityDefinition Definition { get; }

    /// <summary>Required committed history, or null when capture is disabled.</summary>
    public EntityAuditPolicy? AuditPolicy { get; }

    /// <summary>Begin configuring a runtime without modifying the underlying domain model.</summary>
    /// <typeparam name="T">Entity state.</typeparam>
    /// <param name="entity">Canonical domain entity.</param>
    /// <returns>An independent runtime with no conventions enabled.</returns>
    /// <exception cref="ArgumentNullException">The entity is null.</exception>
    public static EntityRuntime<T> For<T>(DomainEntity<T> entity) where T : notnull =>
        new(entity ?? throw new ArgumentNullException(nameof(entity)));
}

/// <summary>Typed conventions that follow the entity into its storage binding.</summary>
/// <typeparam name="T">Entity state.</typeparam>
public sealed class EntityRuntime<T> : EntityRuntime where T : notnull
{
    internal EntityRuntime(DomainEntity<T> entity, EntityAuditPolicy? policy = null, bool recoverable = false, EntityEventPolicy? events = null)
        : base(entity.Definition, policy, recoverable, events) => Entity = entity;

    /// <summary>Retain complete private state in commit order independently of any public audit fields.</summary>
    /// <remarks>Enroll existing subjects before serving writes. Protect retained data as strictly as current state.</remarks>
    /// <returns>An immutable runtime requiring a recovery-capable placement.</returns>
    public EntityRuntime<T> Recoverable() => Events is null
        ? new(Entity, AuditPolicy, recoverable: true)
        : throw new InvalidOperationException("Event authority already provides recovery.");

    /// <summary>Use a private ordered stream. Unmapped applied transitions retain their executed changes.</summary>
    public EntityRuntime<T> EventSourced() => !RequiresRecovery && Events is null
        ? new(Entity, AuditPolicy, events: new(Entity.Definition))
        : throw new InvalidOperationException("Select a single event or recovery convention.");

    /// <summary>Retain the command's derived event as its authoritative replay action.</summary>
    /// <typeparam name="TInput">Command input.</typeparam>
    /// <typeparam name="TOutcome">Command outcome.</typeparam>
    /// <param name="command">Producer with one derived event.</param>
    /// <returns>A runtime with the producer and exact generated reducer registered.</returns>
    /// <exception cref="InvalidOperationException">Event sourcing was not enabled.</exception>
    /// <exception cref="ArgumentException">The producer is missing, incompatible or already registered.</exception>
    public EntityRuntime<T> Record<TInput, TOutcome>(Transition<T, TInput, TOutcome> command) =>
        new(Entity, AuditPolicy, events: (Events ?? throw new InvalidOperationException("Select EventSourced first."))
            .Add(command));

    /// <summary>Keep a compiled event for historical reads and replay without registering a command.</summary>
    /// <param name="fact">A derived event, typically loaded from a trusted historical release.</param>
    /// <returns>A runtime with the exact historical reducer and no additional writer.</returns>
    /// <exception cref="ArgumentException">The revision conflicts or the entity schema is incompatible.</exception>
    /// <exception cref="InvalidOperationException">Event sourcing was not enabled.</exception>
    public EntityRuntime<T> Retain(DerivedEntityEvent fact) =>
        new(Entity, AuditPolicy, events: (Events ?? throw new InvalidOperationException("Select EventSourced first."))
            .Retain(fact));

    /// <summary>Register an old producer for replay and typed historical reads only. Writes through it are rejected.</summary>
    /// <typeparam name="TInput">Original command input.</typeparam>
    /// <typeparam name="TOutcome">Original command outcome.</typeparam>
    /// <param name="producer">Unchanged historical producer with its exact derived event.</param>
    /// <returns>A runtime with the historical reducer available.</returns>
    public EntityRuntime<T> Retain<TInput, TOutcome>(Transition<T, TInput, TOutcome> producer) =>
        new(Entity, AuditPolicy, events: (Events ?? throw new InvalidOperationException("Select EventSourced first."))
            .Add(producer, historical: true));

    /// <summary>Record a typed business fact from prior state and command input in place of the derived changes.
    /// The pure evolution must reproduce the entire committed result.</summary>
    public EntityRuntime<T> Record<TInput, TOutcome, TFact, TResult>(
        Transition<T, TInput, TOutcome> command, System.Linq.Expressions.Expression<Func<T, TInput, TFact>> select,
        Transition<T, TFact, TResult> evolution) =>
        new(Entity, AuditPolicy, events: (Events ?? throw new InvalidOperationException("Select EventSourced first."))
            .Add(Entity, command, select, evolution));

    /// <summary>Read facts for the exact declared event and registered evolution.</summary>
    /// <typeparam name="TFact">Declared payload.</typeparam>
    /// <param name="fact">Event registered through a derived producer on this runtime.</param>
    /// <returns>A typed event relation scoped to the exact reducer and schema.</returns>
    /// <exception cref="ArgumentException">The declaration is foreign or no producer matches this revision and fingerprint.</exception>
    public EntityEventRelation<T, TFact> EventsOf<TFact>(EntityEvent<T, TFact> fact) where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(fact);
        if (Events is null || fact.EntityId != Entity.Definition.Shape.Id)
            throw new ArgumentException("The event is not recorded on this entity.", nameof(fact));
        return new(Entity, Events.Resolve(fact.Contract.Document.Reference), Events);
    }

    /// <summary>Select one registered business event by its evolution, including its revision and fingerprint.</summary>
    public EntityEventRelation<T, TFact> EventsOf<TFact, TResult>(Transition<T, TFact, TResult> evolution)
        where TFact : notnull
    {
        ArgumentNullException.ThrowIfNull(evolution);
        if (Events is null || !Events.Reducers.Contains(evolution.Reference))
            throw new ArgumentException("The evolution is not recorded by this runtime.", nameof(evolution));
        return new(Entity, new(evolution.Reference, evolution.Definition.Input));
    }

    /// <summary>The entity used to resolve typed selectors.</summary>
    public DomainEntity<T> Entity { get; }

    /// <summary>Require transactional capture of selected fields when the runtime is bound.</summary>
    /// <param name="configure">Builds the visible fields and summary format once, before placement.</param>
    /// <returns>A new runtime requiring the configured writer coverage.</returns>
    /// <exception cref="ArgumentNullException">The recipe is null.</exception>
    /// <exception cref="ArgumentException">The recipe returns no fields or targets another entity.</exception>
    /// <exception cref="InvalidOperationException">An audit convention is already declared.</exception>
    public EntityRuntime<T> Audit(Func<EntityAudit<T>, EntityAudit<T>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (AuditPolicy is not null)
            throw new InvalidOperationException("Entity audit is already configured.");
        var selected = configure(EntityAudit.For(Entity));
        if (selected is null || !ReferenceEquals(selected.Entity.Definition, Definition))
            throw new ArgumentException("Audit must target the runtime entity.", nameof(configure));
        selected.Policy.ValidateDeclaration();
        return new(Entity, selected.Policy, RequiresRecovery, Events);
    }
}
