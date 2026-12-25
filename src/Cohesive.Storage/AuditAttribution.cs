namespace Cohesive.Storage;

/// <summary>Trusted public identity of one action, shared by every participating entity.</summary>
public sealed record AuditAttribution
{
    /// <summary>Build an attribution after authentication, independently of any command payload.</summary>
    /// <param name="actor">Stable, public operator or service identity.</param>
    /// <param name="source">Trusted origin of the action.</param>
    /// <param name="operation">Public operation name.</param>
    /// <param name="changeId">Nonempty, host-generated correlation ID. Reuse across one action's writes.</param>
    /// <exception cref="ArgumentException">A component is blank or the change ID is empty.</exception>
    public AuditAttribution(string actor, string source, string operation, Guid changeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        if (changeId == Guid.Empty) throw new ArgumentException("A change ID is required.", nameof(changeId));
        (Actor, Source, Operation, ChangeId) = (actor, source, operation, changeId);
    }

    /// <summary>Public operator or service identity.</summary>
    public string Actor { get; }
    /// <summary>Authenticated channel.</summary>
    public string Source { get; }
    /// <summary>Root command performed by this actor.</summary>
    public string Operation { get; }
    /// <summary>Opaque correlation key, independent of storage and tracing.</summary>
    public Guid ChangeId { get; }
}

/// <summary>Authorized activity projection, separate from the public field-only timeline.</summary>
/// <param name="Summary">Summary of the committed visible change.</param>
/// <param name="Attribution">Original action or null for a change without retained attribution.</param>
public sealed record AuditActivity(string Summary, AuditAttribution? Attribution);

/// <summary>One committed snapshot and the trusted action accompanying it.</summary>
/// <param name="Values">Visible scalars in policy order.</param>
/// <param name="Attribution">Optional metadata belonging to this snapshot only.</param>
public readonly record struct AuditSnapshot(System.Text.Json.JsonElement Values, AuditAttribution? Attribution);

/// <summary>Carry trusted action metadata through explicit operation contexts.</summary>
public static class AuditAttributionExtensions
{
    const string Key = "Cohesive.Storage.AuditAttribution";

    /// <summary>Attach a trusted action. Enrich once after authenticating the actor and resolving the command.</summary>
    /// <param name="context">Original immutable context.</param>
    /// <param name="action">Attribution shared by all writes for this command.</param>
    /// <returns>Context carrying the action.</returns>
    /// <exception cref="ArgumentNullException">The action or context is missing.</exception>
    /// <exception cref="InvalidOperationException">A different action was already attached.</exception>
    public static OperationContext WithAuditAttribution(this OperationContext context, AuditAttribution action)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(action);
        if (context.GetAuditAttribution() is { } existing && existing != action)
            throw new InvalidOperationException("An action cannot be reattributed.");
        return context.WithItem(Key, action);
    }

    /// <summary>Read the action supplied by the host without guessing an absent identity.</summary>
    /// <param name="context">Operation context.</param>
    /// <returns>Retained action or null.</returns>
    public static AuditAttribution? GetAuditAttribution(this OperationContext context) =>
        context.TryGetItem<AuditAttribution>(Key, out var action) ? action : null;

    /// <summary>Read the activity of an authorized subject. The host controls access to identity data.</summary>
    /// <param name="reader">Bound audit reader.</param>
    /// <param name="partitionKey">Trusted partition.</param>
    /// <param name="id">Subject ID.</param>
    /// <param name="maximumSnapshots">Upper bound including the opening state.</param>
    /// <param name="cancellationToken">Cancels the underlying history read.</param>
    /// <returns>Ordered changes with original attribution or null for a missing subject.</returns>
    /// <exception cref="InvalidOperationException">Attribution is disabled or the reader rejects the timeline.</exception>
    public static async Task<AuditActivity[]?> ReadActivityAsync(this IEntityAuditReader reader, string partitionKey,
        string id, int maximumSnapshots = 1000, CancellationToken cancellationToken = default)
    {
        if (!reader.Policy.IncludeAttribution)
            throw new InvalidOperationException("Enable attribution on the audit convention.");
        var timeline = await reader.ReadAsync(partitionKey, id, maximumSnapshots, cancellationToken).ConfigureAwait(false);
        return timeline?.Changes.Select(change => new AuditActivity(change.Summary, change.Attribution)).ToArray();
    }
}
