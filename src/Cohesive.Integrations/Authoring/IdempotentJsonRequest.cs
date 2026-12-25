using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Physical binding for a declared Request whose HTTP provider supports exact keyed replay.</summary>
/// <remarks>The caller durably binds one key to one immutable intent before invocation. Independent clients must use
/// disjoint key namespaces. When a lookup route is bound, each invocation looks up the original outcome before submitting a missing intent.
/// Transport failures and unexpected replies propagate. A later invocation can use the original key after a crash.
/// The host owns scheduling, retention of the local receipt and atomic advancement of application state.</remarks>
public sealed class IdempotentJsonRequest<TInput,TResult>
{
    internal System.Collections.Immutable.ImmutableArray<ExecutionDefinitionDocument> Protocol { get; init; }
    internal string? Refusal { get; init; }
    internal bool SupportsLookup => lookupPrefix != null;
    internal bool SupportsDecisionLookup => lookupPrefix != null && readFailure != null;

    readonly HttpClient client;
    readonly bool requiresInput;
    readonly string submissionPath;
    readonly string? lookupPrefix;
    readonly JsonSerializerOptions? json;
    readonly HttpStatusCode? terminalStatus;
    readonly Func<TInput,HttpResponseMessage,CancellationToken,Task<TResult>> readSuccess;
    readonly Func<HttpResponseMessage,CancellationToken,Task<TResult>>? readFailure;

    /// <summary>The exact semantic Request realized by this binding.</summary>
    public RequestContractReference Definition { get; }

    internal IdempotentJsonRequest(RequestContractReference definition, HttpClient client, string submissionPath,
        string? lookupPrefix, JsonSerializerOptions? json,
        Func<TInput,HttpResponseMessage,CancellationToken,Task<TResult>> readSuccess,
        HttpStatusCode? terminalStatus = null, Func<HttpResponseMessage,CancellationToken,Task<TResult>>? readFailure = null,
        bool requiresInput = false)
    {
        Definition = definition;
        this.client = client;
        this.requiresInput = requiresInput;
        this.submissionPath = ProviderJsonPath.RequireRelative(submissionPath);
        this.lookupPrefix = lookupPrefix is null ? null : ProviderJsonPath.RequireRelative(lookupPrefix).TrimEnd('/') + "/";
        this.json = json;
        this.readSuccess = readSuccess;
        this.terminalStatus = terminalStatus;
        this.readFailure = readFailure;
    }

    /// <summary>Reconcile a prior attempt by key without authorizing a submission, even on a lookup miss.</summary>
    /// <param name="key">Original provider identity.</param>
    /// <param name="cancellationToken">Cancels the lookup.</param>
    /// <returns>Whether the provider retained a terminal result, and that result when found.</returns>
    /// <exception cref="NotSupportedException">The binding requires the original input or only supports repeated submission.</exception>
    /// <exception cref="HttpRequestException">The lookup did not return a recognized disposition.</exception>
    public Task<(bool Found, TResult? Result)> LookupAsync(string key, CancellationToken cancellationToken = default)
    {
        if (requiresInput)
            throw new NotSupportedException("This receipt needs the original request. Use LookupForInputAsync.");
        return LookupForInputAsync(key, default!, cancellationToken);
    }

    /// <summary>Look up a retained receipt with its original immutable input. A miss never submits.</summary>
    public async Task<(bool Found, TResult? Result)> LookupForInputAsync(
        string key, TInput input, CancellationToken cancellationToken = default)
    {
        if (requiresInput) ArgumentNullException.ThrowIfNull(input);
        if (lookupPrefix is null) throw new NotSupportedException("This provider has no lookup route.");
        IdempotentJsonRequestKey.Validate(key);
        using var lookup = await client.GetAsync(lookupPrefix + Uri.EscapeDataString(key), cancellationToken);
        if (lookup.StatusCode == HttpStatusCode.OK)
            return (true, await readSuccess(input, lookup, cancellationToken));
        if (lookup.StatusCode == terminalStatus && readFailure is not null)
            return (true, await readFailure(lookup, cancellationToken));
        if (lookup.StatusCode == HttpStatusCode.NotFound) return (false, default);
        throw Unexpected("lookup", lookup.StatusCode);
    }

    /// <summary>Read an existing receipt or submit exactly one request with the supplied durable identity.</summary>
    /// <remarks>The provider must answer lookup with 200 or 404 and submission with 200 or 201. A 404 must
    /// mean this provider can safely accept the original key. Missing, null or malformed receipts cannot advance the caller.</remarks>
    public async Task<TResult> ExecuteAsync(string key, TInput input, CancellationToken cancellationToken = default)
    {
        if (lookupPrefix is null) IdempotentJsonRequestKey.Validate(key);
        else
        {
            var (found, result) = await LookupForInputAsync(key, input, cancellationToken);
            if (found) return result!;
        }
        using var send = new HttpRequestMessage(HttpMethod.Post,submissionPath) {Content=JsonContent.Create(input,options:json)};
        send.Headers.Add("Idempotency-Key",key);
        using var response = await client.SendAsync(send,cancellationToken);
        if (response.StatusCode == terminalStatus && readFailure is not null)
            return await readFailure(response,cancellationToken);
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
            throw Unexpected("submission",response.StatusCode);
        return await readSuccess(input,response,cancellationToken);
    }

    static HttpRequestException Unexpected(string operation,HttpStatusCode status) =>
        new($"Unexpected idempotent Request {operation} status {(int)status}.",null,status);
}

/// <summary>A provider's terminal business decision, returned after submission or receipt reconciliation.</summary>
public abstract record ProviderDecision<TResult,TFailure>
{
    private ProviderDecision() { }
    /// <summary>The provider accepted the request and returned its typed receipt.</summary>
    public sealed record Accepted(TResult Receipt) : ProviderDecision<TResult,TFailure>;
    /// <summary>The provider retained the declared unsuccessful outcome.</summary>
    public sealed record Rejected(TFailure Reason) : ProviderDecision<TResult,TFailure>;
}

internal static class ProviderJsonPath
{
    internal static string RequireRelative(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Uri.TryCreate(path, UriKind.Relative, out _) || path.StartsWith("//",StringComparison.Ordinal) ||
            path.Contains('\\') || path.IndexOfAny(['?','#']) >= 0)
            throw new ArgumentException("Declare a relative HTTP path without query or fragment.",nameof(path));
        return path;
    }
}

internal static class IdempotentJsonRequestKey
{
    internal static void Validate(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key is "." or ".." || key.Any(char.IsControl))
            throw new ArgumentException("The key must be a usable HTTP header value and lookup path segment.",nameof(key));
    }
}
