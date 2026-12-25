using System.Text.Json;
using Cohesive.Model;
using Cohesive.Transitions.Authoring;
using Cohesive.Transitions.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>One live recipient set for an event. Its binding retains earlier sets until delivery drains.</summary>
/// <typeparam name="TEntity">Source entity.</typeparam>
/// <typeparam name="TFact">Payload shared by preview and committed delivery.</typeparam>
public sealed class WebhookPolicy<TEntity, TFact> where TEntity : notnull where TFact : notnull
{
    sealed record Target(string Name, string Destination, Expr? Filter);
    readonly EntityEvent<TEntity, TFact> fact;
    readonly EntityEventSubscription<TEntity, TFact>[] subscriptions;
    internal EntityEventSubscription<TEntity, TFact> Source { get; }
    internal string Snapshot { get; }

    /// <summary>Declare the complete desired set. An empty set retires all recipients.</summary>
    /// <param name="name">Stable policy identity, independent of recipient membership.</param>
    /// <param name="fact">Exact entity event shared by all versions.</param>
    /// <param name="targets">Unique recipient names with portable filters and non-secret HTTP destinations.</param>
    /// <exception cref="ArgumentException">Invalid identity, URL, event, duplicate name or explicit replay boundary.</exception>
    public WebhookPolicy(string name, EntityEvent<TEntity, TFact> fact,
        IEnumerable<(EntityEventSubscription<TEntity, TFact> Subscription, Uri Destination)> targets)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(targets);
        this.fact = fact;
        var routes = targets.ToArray();
        Source = new(name, fact) { Channel = routes.FirstOrDefault().Subscription?.Channel };
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (subscription, destination) in routes)
        {
            ArgumentNullException.ThrowIfNull(subscription);
            WebhookDelivery.ValidateDestination(destination);
            if (destination.Query.Length != 0)
                throw new ArgumentException("Retained webhook destinations must omit query strings.", nameof(targets));
            if (subscription.Channel != Source.Channel || subscription.EntityId != Source.EntityId || subscription.Contract != Source.Contract ||
                subscription.StartAfter is not null || !names.Add(subscription.Name))
                throw new ArgumentException("A policy needs distinct live recipients of the declared event.", nameof(targets));
        }
        Array.Sort(routes, (a, b) => StringComparer.Ordinal.Compare(a.Subscription.Name, b.Subscription.Name));
        subscriptions = routes.Select(pair => pair.Subscription).ToArray();
        Snapshot = JsonSerializer.Serialize(routes.Select(pair =>
            new Target(pair.Subscription.Name, pair.Destination.AbsoluteUri, pair.Subscription.Filter)));
    }

    /// <summary>Return matching names in ordinal order without binding or sending anything.</summary>
    /// <param name="proposal">Proposed event, or null when the transition emitted nothing.</param>
    /// <returns>Selected recipients for this version.</returns>
    public string[] Recipients(ProposedEntityEvent<TEntity, TFact>? proposal) =>
        subscriptions.Where(s => s.MatchesPreview(proposal)).Select(s => s.Name).ToArray();

    internal IEnumerable<WebhookDelivery<TEntity, TFact>> Restore<TBody>(string snapshot, Func<string, TFact, TBody> body)
    {
        var targets = JsonSerializer.Deserialize<Target[]>(snapshot)
            ?? throw new InvalidDataException("Missing webhook policy targets.");
        foreach (var target in targets)
        {
            var subscription = new EntityEventSubscription<TEntity, TFact>(target.Name, fact);
            if (target.Filter is not null) subscription = new(subscription, target.Filter);
            yield return subscription.ToWebhook(new Uri(target.Destination), body);
        }
    }
}
