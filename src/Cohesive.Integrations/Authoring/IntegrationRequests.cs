using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Named authoring policy lowered into native Request response obligations.</summary>
/// <remarks>The bounded profile uses unsupported timeout/cancellation, observed late results,
/// rejected stale results and escalation for unresolved outcomes. Retention declares a response
/// obligation; the runtime must qualify how evidence is durably retained.</remarks>
public sealed class IntegrationRecovery
{
    internal IntegrationAuthoringContext Owner { get; }
    bool stableIdentity;
    bool reconcile;
    bool reuse;
    TimeSpan retention;
    internal IntegrationRecovery(IntegrationAuthoringContext owner) => Owner = owner;

    /// <summary>Requires stable logical identity for retries.</summary>
    /// <returns>This policy builder.</returns>
    /// <exception cref="InvalidOperationException">The model is frozen.</exception>
    public IntegrationRecovery StableRequestIdentity() { Owner.Mutable(); stableIdentity = true; return this; }
    /// <summary>Requires reconciliation after an ambiguous external outcome.</summary>
    /// <returns>This policy builder.</returns>
    /// <exception cref="InvalidOperationException">The model is frozen.</exception>
    public IntegrationRecovery ReconcileAmbiguousOutcomes() { Owner.Mutable(); reconcile = true; return this; }
    /// <summary>Requires reuse of a duplicate result's original disposition.</summary>
    /// <returns>This policy builder.</returns>
    /// <exception cref="InvalidOperationException">The model is frozen.</exception>
    public IntegrationRecovery ReusePriorDisposition() { Owner.Mutable(); reuse = true; return this; }
    /// <summary>Declares the minimum response-obligation retention horizon.</summary>
    /// <param name="horizon">Positive retention duration.</param>
    /// <returns>This policy builder.</returns>
    /// <exception cref="InvalidOperationException">The model is frozen.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The horizon is not positive.</exception>
    public IntegrationRecovery RetainEvidenceFor(TimeSpan horizon)
    {
        Owner.Mutable();
        if (horizon <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(horizon));
        retention = horizon;
        return this;
    }

    internal RequestProtocolResponsePolicy Lower()
    {
        if (!stableIdentity || !reconcile || !reuse || retention <= TimeSpan.Zero)
            throw new InvalidOperationException("Declare stable retry identity, ambiguity reconciliation, duplicate disposition and evidence retention.");
        return new(RequestOptionalTerminalSemantics.Unsupported, RequestOptionalTerminalSemantics.Unsupported,
            RequestResultDisposition.Observe, RequestResultDisposition.Reject, RequestResultDisposition.ReusePriorDisposition,
            RequestRetrySemantics.StableIdentity, RequestResolutionSemantics.Reconcile, RequestResolutionSemantics.Escalate, retention);
    }
}

/// <summary>Starts one typed Request before its successful result is declared.</summary>
/// <typeparam name="TInput">Request payload type.</typeparam>
public sealed class RequestBuilder<TInput>
{
    readonly IntegrationAuthoringContext owner;
    readonly string name;
    internal RequestBuilder(IntegrationAuthoringContext owner, string name) { this.owner = owner; this.name = name; }

    /// <summary>Declares the bounded ingestion profile's single successful result.</summary>
    /// <typeparam name="TResult">Successful result payload type.</typeparam>
    /// <param name="name">Stable result identity.</param>
    /// <returns>A typed Request handle supporting failures and recovery policy.</returns>
    /// <exception cref="InvalidOperationException">The model is frozen or the result is already declared.</exception>
    /// <exception cref="ArgumentException">The result name is empty.</exception>
    public RequestHandle<TInput, TResult> Result<TResult>(string name)
    {
        owner.Mutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (owner.Requests[this.name] is not null) throw new InvalidOperationException("A successful result is already declared.");
        var handle = new RequestHandle<TInput, TResult>(owner, this.name, name);
        owner.Requests[this.name] = handle;
        return handle;
    }
}

/// <summary>Untyped linkage of a typed Request within one authoring model.</summary>
public abstract class IntegrationRequest
{
    internal IntegrationAuthoringContext Owner { get; }
    internal string Name { get; }
    internal string ResultName { get; }
    /// <summary>Initializes a source handle owned by this assembly's typed request builder.</summary>
    /// <param name="owner">Model owning the declaration.</param>
    /// <param name="name">Local Request identity.</param>
    /// <param name="resultName">Successful result identity.</param>
    private protected IntegrationRequest(IntegrationAuthoringContext owner, string name, string resultName)
    { Owner = owner; Name = name; ResultName = resultName; }
    internal abstract (RequestContractReference Request, ImmutableArray<ExecutionDefinitionDocument> Documents) Lower();
}

/// <summary>Typed source handle whose native Request/Reply protocol is materialized during compilation.</summary>
/// <typeparam name="TInput">Request payload type.</typeparam>
/// <typeparam name="TResult">Successful result type.</typeparam>
public sealed class RequestHandle<TInput, TResult> : IntegrationRequest
{
    readonly List<(string Name, Type Payload, Action<RequestProtocolOutcomeBuilder> Lower)> failures = [];
    IntegrationRecovery? recovery;
    RequestProtocolResponsePolicy? singleAttemptPolicy;
    internal RequestHandle(IntegrationAuthoringContext owner, string name, string resultName) : base(owner, name, resultName) { }

    /// <summary>Adds a declared terminal failure.</summary>
    /// <typeparam name="TFailure">Failure payload type.</typeparam>
    /// <param name="name">Stable terminal outcome identity.</param>
    /// <returns>This Request handle.</returns>
    /// <exception cref="InvalidOperationException">The model is frozen.</exception>
    /// <exception cref="ArgumentException">The outcome identity is empty.</exception>
    public RequestHandle<TInput, TResult> Failure<TFailure>(string name)
    {
        Owner.Mutable();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        failures.Add((name,typeof(TFailure),builder => builder.Failure<TFailure>(new(name), Owner.Schema<TFailure>())));
        return this;
    }

    /// <summary>Attaches the explicit response recovery policy.</summary>
    /// <param name="policy">Policy declared in this model.</param>
    /// <returns>This Request handle.</returns>
    /// <exception cref="InvalidOperationException">The model is frozen.</exception>
    /// <exception cref="ArgumentException">The policy belongs to another model.</exception>
    /// <exception cref="ArgumentNullException">Policy is null.</exception>
    public RequestHandle<TInput, TResult> Recovery(IntegrationRecovery policy)
    {
        Owner.Mutable();
        ArgumentNullException.ThrowIfNull(policy);
        Owner.Owns(policy.Owner);
        if (singleAttemptPolicy is not null) throw new InvalidOperationException("A single-attempt Request already has a response policy.");
        recovery = policy;
        return this;
    }

    /// <summary>Declares one provider attempt per invocation, with ambiguous or unresolved replies escalated to the caller.</summary>
    /// <param name="responseHorizon">How long the surrounding service keeps this response obligation addressable.</param>
    /// <returns>This request, ready to bind to a provider SDK.</returns>
    public RequestHandle<TInput,TResult> SingleAttempt(TimeSpan responseHorizon)
    {
        Owner.Mutable();
        if (recovery is not null || singleAttemptPolicy is not null)
            throw new InvalidOperationException("The Request already has a response policy.");
        singleAttemptPolicy = new(RequestOptionalTerminalSemantics.Unsupported, RequestOptionalTerminalSemantics.Unsupported,
            RequestResultDisposition.Reject, RequestResultDisposition.Reject, RequestResultDisposition.Reject,
            RequestRetrySemantics.Never, RequestResolutionSemantics.Escalate, RequestResolutionSemantics.Escalate, responseHorizon);
        return this;
    }

    /// <summary>Binds a declared single-attempt Request to an asynchronous provider SDK operation.</summary>
    /// <remarks>Disable retries in the supplied SDK client. Each explicit invocation is a distinct attempt.
    /// The host owns retention. Cancellation or an exception leaves the outcome unresolved.</remarks>
    public SingleAttemptRequest<TInput,TResult> BindSingleAttempt(Func<TInput,CancellationToken,Task<TResult>> invoke)
    {
        ArgumentNullException.ThrowIfNull(invoke);
        if (singleAttemptPolicy is null || failures.Count != 0)
            throw new InvalidOperationException("BindSingleAttempt requires a single-attempt Request with one result.");
        var request = new SingleAttemptRequest<TInput,TResult>(Lower().Request, invoke);
        Owner.Freeze();
        return request;
    }

    /// <summary>Bind a side-effect-free, time-sensitive observation such as a quote to one JSON POST.</summary>
    /// <param name="client">Provider client configured without retries or redirects.</param>
    /// <param name="path">Relative POST path.</param>
    /// <param name="json">Optional wire serialization settings.</param>
    /// <returns>One typed observation per invocation. Only HTTP 200 carries a result.</returns>
    /// <exception cref="ArgumentException">Invalid client or relative path.</exception>
    /// <exception cref="InvalidOperationException">The declaration does not support a single attempt.</exception>
    public SingleAttemptRequest<TInput,TResult> BindSingleAttemptJson(HttpClient client, string path,
        JsonSerializerOptions? json = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.BaseAddress is null) throw new ArgumentException("Supply the provider base address.", nameof(client));
        var relative = ProviderJsonPath.RequireRelative(path);
        return BindSingleAttempt(async (input, ct) =>
        {
            using var response = await client.PostAsJsonAsync(relative, input, json, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Unexpected observation status.", null, response.StatusCode);
            return await Read<TResult>(response, json, ct).ConfigureAwait(false);
        });
    }

    internal RequestContractReference ForEntityEffect(bool decision = false)
    {
        if (failures.Count != (decision ? 1 : 0))
            throw new NotSupportedException(decision
                ? "Entity decisions require exactly one declared terminal failure."
                : "Entity receipt transitions require a single terminal result.");
        var contract = LowerRecoverable().Request;
        Owner.Freeze();
        return contract;
    }

    (RequestContractReference Request, ImmutableArray<ExecutionDefinitionDocument> Documents) LowerRecoverable()
    {
        if (singleAttemptPolicy is not null)
            throw new InvalidOperationException("A single-attempt Request cannot be bound to a replaying provider.");
        return Lower();
    }

    /// <summary>Bind a side-effect-free JSON computation. Repeating the same immutable input must reproduce its original outcome.</summary>
    /// <remarks>The caller must pin all external model or dataset versions in the input or binding.
    /// A repeatable computation reconciles a lost reply by recomputation. This binding is unsuitable for commands
    /// that acquire resources, change external state or return time-dependent outcomes.</remarks>
    public RepeatableJsonQuery<TInput,TResult> BindRepeatableJsonQuery(HttpClient client, string path,
        JsonSerializerOptions? json = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.BaseAddress is null) throw new ArgumentException("Supply the provider base address.", nameof(client));
        var binding = new RepeatableJsonQuery<TInput,TResult>(LowerRecoverable().Request, client, path, json);
        Owner.Freeze();
        return binding;
    }

    /// <summary>Realize the declared stable-identity recovery policy with a JSON submit endpoint and keyed lookup.</summary>
    public IdempotentJsonRequest<TInput,TResult> BindIdempotentJson(HttpClient client, string submitPath,
        string lookupPrefix, System.Text.Json.JsonSerializerOptions? json = null)
    {
        return Bind<TResult>(client,submitPath,lookupPrefix ?? throw new ArgumentNullException(nameof(lookupPrefix)),json,(_,message,ct)=>Read<TResult>(message,json,ct));
    }

    /// <summary>Construct the declared receipt from the original request and a provider response.</summary>
    /// <remarks>Use a deterministic mapping on both submission and reconciliation. Pass the original
    /// immutable input to LookupForInputAsync when looking up without permission to submit.</remarks>
    public IdempotentJsonRequest<TInput,TResult> BindIdempotentJson<TResponse>(
        HttpClient client, string submitPath, string lookupPrefix, Func<TInput,TResponse,TResult> receipt,
        JsonSerializerOptions? json = null)
    {
        ArgumentNullException.ThrowIfNull(lookupPrefix);
        ArgumentNullException.ThrowIfNull(receipt);
        return Bind<TResult>(client, submitPath, lookupPrefix, json, async (input, message, ct) =>
        {
            var response = await Read<TResponse>(message, json, ct);
            return receipt(input, response) ?? throw new JsonException("Receipt projection returned null.");
        }, requiresInput: true);
    }

    /// <summary>Map one declared typed business failure on both submit and lookup. Other error responses remain unresolved.</summary>
    public IdempotentJsonRequest<TInput,ProviderDecision<TResult,TFailure>> BindIdempotentJson<TFailure>(
        HttpClient client, string submitPath, string lookupPrefix, string failureName, HttpStatusCode failureStatus,
        JsonSerializerOptions? json = null)
    {
        RequireTerminalFailure<TFailure>(failureName, failureStatus);
        ArgumentNullException.ThrowIfNull(lookupPrefix);
        return Bind<ProviderDecision<TResult,TFailure>>(client,submitPath,lookupPrefix,json,
            async (_,message,ct)=>new ProviderDecision<TResult,TFailure>.Accepted(await Read<TResult>(message,json,ct)),
            failureStatus, async (message,ct)=>new ProviderDecision<TResult,TFailure>.Rejected(await Read<TFailure>(message,json,ct)),
            refusal: failureName);
    }

    /// <summary>Recover a lost receipt by repeating a POST with its original key. A declared empty error response represents a fixed failure.</summary>
    public IdempotentJsonRequest<TInput,ProviderDecision<TResult,TFailure>> BindIdempotentPost<TFailure>(
        HttpClient client, string submitPath, string failureName, HttpStatusCode failureStatus, TFailure emptyFailure,
        JsonSerializerOptions? json = null) where TFailure : notnull
    {
        RequireTerminalFailure<TFailure>(failureName, failureStatus);
        ArgumentNullException.ThrowIfNull(emptyFailure);
        return Bind<ProviderDecision<TResult,TFailure>>(client, submitPath, null, json,
            async (_, message, ct) => new ProviderDecision<TResult,TFailure>.Accepted(await Read<TResult>(message, json, ct)),
            failureStatus, async (message, ct) =>
            {
                var stream = await message.Content.ReadAsStreamAsync(ct);
                if (await stream.ReadAsync(new byte[1], ct) != 0)
                    throw new JsonException("Expected an empty terminal provider response.");
                return new ProviderDecision<TResult,TFailure>.Rejected(emptyFailure);
            });
    }

    void RequireTerminalFailure<TFailure>(string failureName, HttpStatusCode failureStatus)
    {
        if (!failures.Any(f => f.Name == failureName && f.Payload == typeof(TFailure)))
            throw new ArgumentException("Declare the named failure with the matching payload before binding.", nameof(failureName));
        if ((int)failureStatus is < 400 or >= 500 || failureStatus is HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests)
            throw new ArgumentException("Use a terminal client-error status distinct from missing, timeout or throttling.",nameof(failureStatus));
    }

    static async Task<T> Read<T>(HttpResponseMessage message, JsonSerializerOptions? json, CancellationToken ct) =>
        await message.Content.ReadFromJsonAsync<T>(json,ct) ?? throw new JsonException("Provider returned a null outcome.");

    IdempotentJsonRequest<TInput,TDecision> Bind<TDecision>(HttpClient client, string submitPath, string? lookupPrefix,
        JsonSerializerOptions? json, Func<TInput,HttpResponseMessage,CancellationToken,Task<TDecision>> success,
        HttpStatusCode? status = null, Func<HttpResponseMessage,CancellationToken,Task<TDecision>>? failure = null,
        bool requiresInput = false, string? refusal = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client.BaseAddress is null) throw new ArgumentException("Supply the provider base address.", nameof(client));
        var (request, documents) = LowerRecoverable();
        var binding = new IdempotentJsonRequest<TInput,TDecision>(request,client,submitPath,lookupPrefix,json,success,status,failure,requiresInput)
        {
            Protocol = documents,
            Refusal = refusal
        };
        Owner.Freeze();
        return binding;
    }

    internal override (RequestContractReference Request, ImmutableArray<ExecutionDefinitionDocument> Documents) Lower()
    {
        var protocol = Protocol();
        return (protocol.Request, protocol.Documents);
    }

    internal RequestProtocol<TInput, RequestProtocolOutcome<TResult>> Protocol()
    {
        var policy = singleAttemptPolicy ?? recovery?.Lower() ?? throw new InvalidOperationException($"Request '{Name}' needs an explicit recovery policy.");
        var protocol = InteractionContractAuthoring.CreateRequestProtocol<TInput, RequestProtocolOutcome<TResult>>(
            Owner.Identity("requests/" + Name), Owner.Revision, Owner.Schema<TInput>(), builder =>
            {
                var result = builder.Result<TResult>(new(ResultName), Owner.Schema<TResult>());
                foreach (var failure in failures) failure.Lower(builder);
                return result;
            }, policy, Owner.Origin("requests/" + Name));
        if (!protocol.IsValid) throw new InvalidOperationException(string.Join("\n", protocol.Validation.Diagnostics.Select(d => d.Message)));
        return protocol;
    }
}
