using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Common provider contract for receipt-driven JSON operations in a Process.</summary>
/// <typeparam name="TInput">Provider request.</typeparam>
/// <typeparam name="TResponse">Provider wire response.</typeparam>
/// <typeparam name="TReceipt">Successful typed receipt or explicit refusal.</typeparam>
public sealed class DurableJsonRequests<TInput, TResponse, TReceipt>
{
    readonly HttpClient client;
    readonly string lookupPrefix;
    readonly Func<TInput, TResponse, TReceipt> receipt;
    readonly Func<TReceipt, bool> refused;
    readonly TimeSpan? lease;
    readonly Func<string, RequestHandle<TInput, TReceipt>> declare;
    readonly List<(RequestHandle<TInput, TReceipt> Handle, string Path, Func<TReceipt, bool> Accepted)> operations = [];
    DurableProcessRequests? bound;

    internal DurableJsonRequests(HttpClient client, string lookupPrefix, Func<TInput, TResponse, TReceipt> receipt,
        Func<TReceipt, bool> refused, TimeSpan retainFor, TimeSpan? lease,
        Func<string, RequestHandle<TInput, TReceipt>> declare)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(refused);
        if (client.BaseAddress is null) throw new ArgumentException("Supply the provider base address.", nameof(client));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retainFor, TimeSpan.Zero);
        if (lease <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(lease));
        this.client = client;
        this.lookupPrefix = ProviderJsonPath.RequireRelative(lookupPrefix);
        this.receipt = receipt;
        this.refused = refused;
        this.lease = lease;
        this.declare = declare;
    }

    /// <summary>Declare a recoverable operation. Refusal takes precedence over acceptance.
    /// A response matching neither is ambiguous and cannot trigger compensation.</summary>
    /// <param name="name">Stable local operation identity and provider key suffix.</param>
    /// <param name="accepted">Recognize a positive receipt on either submission or lookup.</param>
    /// <param name="path">Relative submission path, defaulting to the operation name.</param>
    /// <returns>The native request protocol for use with scope.Effect.</returns>
    /// <exception cref="ArgumentException">Invalid name, predicate or route.</exception>
    /// <exception cref="InvalidOperationException">The model is already bound.</exception>
    public RequestProtocol<TInput, RequestProtocolOutcome<TReceipt>> Operation(
        string name, Func<TReceipt, bool> accepted, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(accepted);
        IdempotentJsonRequestKey.Validate(name);
        var route = ProviderJsonPath.RequireRelative(path ?? name);
        var handle = declare(name);
        operations.Add((handle, route, accepted));
        return handle.Protocol();
    }

    /// <summary>Freeze the integration after all operations have been declared.</summary>
    /// <returns>Shared Process request bindings and adapters for this group.</returns>
    /// <exception cref="InvalidOperationException">No operation was declared or its contract is invalid.</exception>
    public DurableProcessRequests Bind()
    {
        if (bound is not null) return bound;
        if (operations.Count == 0) throw new InvalidOperationException("Declare a durable operation before binding.");
        var requests = new DurableProcessRequests();
        foreach (var (handle, path, accepted) in operations)
        {
            bool IsRefusal(TReceipt result)
            {
                if (refused(result)) return true;
                if (accepted(result)) return false;
                throw new InvalidDataException($"Unrecognized receipt for '{handle.Name}'.");
            }
            var transport = handle.BindIdempotentJson(client, path, lookupPrefix, receipt);
            requests.Bind(handle, transport, IsRefusal, lease);
        }
        _ = requests.Bindings;
        return bound = requests;
    }
}
