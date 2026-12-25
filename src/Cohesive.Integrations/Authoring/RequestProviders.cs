using System.Collections.Frozen;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Stable provider and connection names chosen at admission. Contains no client or credentials.</summary>
public sealed record RequestDestination
{
    internal RequestDestination(string provider, string connection)
    {
        Provider = Validate(provider);
        Connection = Validate(connection);

        static string Validate(string name)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                throw new ArgumentException("Use a stable ASCII name with letters, digits, dots, underscores or hyphens.");
            return name;
        }
    }

    /// <summary>Stable provider identity, compared ordinally.</summary>
    public string Provider { get; }

    /// <summary>Versioned connection name identifying one provider account and key namespace.</summary>
    public string Connection { get; }

    /// <summary>Encode one local delivery identity for atomic retention alongside the immutable input.</summary>
    /// <param name="key">Original provider key. Only this suffix goes over the wire.</param>
    /// <returns>A versioned value for the entity's request key field.</returns>
    /// <exception cref="ArgumentException">The original key cannot be used for keyed delivery.</exception>
    public string Pin(string key)
    {
        IdempotentJsonRequestKey.Validate(key);
        return $"route1:{Provider}:{Connection}:{key}";
    }

    internal static (RequestDestination Destination, string Key) Unpin(string identity)
    {
        // The original provider key can itself contain colons.
        var parts = identity.Split(':', 4);
        if (parts.Length != 4 || parts[0] != "route1")
            throw new ArgumentException("Expected a pinned request destination.", nameof(identity));
        return (new(parts[1], parts[2]), parts[3]);
    }
}

/// <summary>Exact destination bindings for one recoverable request. Resolve defaults only on new admissions.</summary>
/// <typeparam name="TInput">Immutable provider input.</typeparam>
/// <typeparam name="TResult">Provider receipt.</typeparam>
/// <remarks>Keep each provider/connection pair bound to its original account for the entire recovery window.
/// A credential rotation can preserve the name. A different key namespace requires a new connection name.</remarks>
public sealed class RequestProviders<TInput,TResult>
{
    readonly FrozenDictionary<RequestDestination,IdempotentJsonRequest<TInput,TResult>> bindings;

    /// <summary>Validate and freeze the available provider connections.</summary>
    /// <param name="providers">Distinct stable provider/connection pairs with bindings for the same exact contract.</param>
    /// <exception cref="ArgumentException">Empty catalog, invalid name, duplicate destination or mixed contracts.</exception>
    public RequestProviders(params (string Provider, string Connection, IdempotentJsonRequest<TInput,TResult> Request)[] providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        if (providers.Length == 0) throw new ArgumentException("Supply at least one provider.", nameof(providers));
        ArgumentNullException.ThrowIfNull(providers[0].Request);
        Definition = providers[0].Request.Definition;
        var entries = new Dictionary<RequestDestination,IdempotentJsonRequest<TInput,TResult>>();
        foreach (var (provider, connection, request) in providers)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Definition != Definition)
                throw new ArgumentException("Provider bindings must implement the same request contract.", nameof(providers));
            if (!entries.TryAdd(new(provider, connection), request))
                throw new ArgumentException("Duplicate provider and connection.", nameof(providers));
        }
        bindings = entries.ToFrozenDictionary();
    }

    internal ProviderFallbackProcess FallbackProcess()
    {
        var first = bindings.Values.First();
        if (first.Refusal is null || bindings.Values.Any(binding => binding.Refusal != first.Refusal))
            throw new ArgumentException("Fallback requires the same declared refusal on every account.");
        return new(Definition, first.Protocol, first.Refusal);
    }

    internal bool SupportsDecisionLookup => bindings.Values.All(request => request.SupportsDecisionLookup);

    /// <summary>The exact contract shared by all bindings.</summary>
    public RequestContractReference Definition { get; }

    /// <summary>Select from trusted admission configuration. If multiple accounts exist, choose one explicitly.</summary>
    /// <param name="provider">Configured provider name.</param>
    /// <param name="connection">Exact connection name or null for the sole connection.</param>
    /// <returns>A destination that can pin new keys.</returns>
    /// <exception cref="ArgumentException">The selection is unknown or ambiguous.</exception>
    public RequestDestination Select(string provider, string? connection = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        RequestDestination? selected = null;
        foreach (var destination in bindings.Keys)
        {
            if (destination.Provider != provider || connection != null && destination.Connection != connection) continue;
            if (selected != null) throw new ArgumentException("Select an explicit provider connection.", nameof(connection));
            selected = destination;
        }
        return selected ?? throw new ArgumentException("Unknown provider or connection.", nameof(provider));
    }

    /// <summary>Freeze an ordered subset of this catalog for new admissions.</summary>
    /// <param name="permitted">Trusted account offers in default and fallback order. Empty denies all.</param>
    /// <returns>An offline selection policy that retains no clients.</returns>
    /// <exception cref="ArgumentException">Invalid services, duplicate accounts or unresolved destinations.</exception>
    public RequestProviderSelection Selection(IEnumerable<RequestProviderOffer> permitted) => new(permitted, Select);

    /// <summary>Recover the original exact binding before lookup or submission. Never consult current defaults.</summary>
    /// <param name="identity">Delivery identity produced by <see cref="RequestDestination.Pin"/>.</param>
    /// <param name="input">Original request payload.</param>
    /// <param name="cancellationToken">Attempt cancellation.</param>
    /// <returns>Existing or newly confirmed provider result.</returns>
    /// <exception cref="ArgumentException">The durable identity is malformed.</exception>
    /// <exception cref="InvalidOperationException">The exact binding is unavailable. No I/O is attempted.</exception>
    public Task<TResult> ExecuteAsync(string identity, TInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identity);
        var (destination, key) = RequestDestination.Unpin(identity);
        if (!bindings.TryGetValue(destination, out var request))
            throw new InvalidOperationException("The retained provider connection is unavailable.");
        return request.ExecuteAsync(key, input, cancellationToken);
    }
}
