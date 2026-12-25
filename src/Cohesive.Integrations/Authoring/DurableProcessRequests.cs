using Cohesive.Model;
using Cohesive.Processes.Authoring;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Prelude;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.IR;

namespace Cohesive.Integrations.Authoring;

/// <summary>Bind recoverable integration requests for native receipt-driven Process scopes.</summary>
public sealed class DurableProcessRequests
{
    readonly HashSet<string> names = new(StringComparer.Ordinal);
    readonly List<DurableRequestBinding> bindings = [];
    readonly List<ExecutionDefinitionDocument> documents = [];
    readonly Dictionary<RequestContractReference, Func<EmissionId, IDurableOperationAdapter>> adapters = [];
    DurableRequestBindingCatalog? catalog;

    /// <summary>Freeze the bindings for use in Process.Scope.</summary>
    public DurableRequestBindingCatalog Bindings => catalog ??= new(bindings);

    /// <summary>Bind a keyed JSON operation with authoritative lookup and one string refusal.
    /// Only an explicit refusal takes the failure branch. An ambiguous attempt requires reconciliation.</summary>
    /// <remarks>Keys are emission ID, hyphen and local request name. Use each operation once per path. The provider must retain keys and dispositions
    /// through recovery. A lookup miss must establish that no effect committed.</remarks>
    public RequestProtocol<TInput, RequestProtocolOutcome<TResult>> Bind<TInput, TResult>(
        RequestHandle<TInput, TResult> handle, IdempotentJsonRequest<TInput, TResult> transport,
        Func<TResult, bool> refused, TimeSpan? lease = null)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(refused);
        if (catalog is not null) throw new InvalidOperationException("Process request bindings are frozen.");
        var protocol = handle.Protocol();
        if (!transport.SupportsLookup || protocol.Request != transport.Definition)
            throw new ArgumentException("Bind the same request with an authoritative lookup.", nameof(transport));
        var failures = protocol.TerminalOutcomes.Where(x => x.Definition is RequestFailureDefinition).ToArray();
        if (failures.Length != 1 || failures[0].PayloadType != typeof(string))
            throw new ArgumentException("Declare one string refusal for the request.", nameof(handle));
        var binding = protocol.BindDurably(3, lease ?? TimeSpan.FromSeconds(30),
            DurableOperationIdempotencyEvidence.TargetDeduplication,
            reconciliationTarget: new(protocol.Request.Definition, new("lookup")),
            escalationTarget: new(protocol.Request.Definition, new("review")));
        RequestTerminalOutcome Interpret(TResult receipt) => refused(receipt)
            ? new RequestFailureOutcome(failures[0].Id, PortableValue.Concrete(failures[0].Schema.Contract,
                ObservationValue.FromObject("refused")))
            : new RequestResultOutcome(protocol.Outcomes.Id, PortableValue.Concrete(protocol.Outcomes.Schema.Contract,
                ObservationValue.FromObject(receipt!)));
        IdempotentJsonRequestKey.Validate(handle.Name);
        if (!names.Add(handle.Name)) throw new ArgumentException("Duplicate request key suffix.", nameof(handle));
        adapters.Add(protocol.Request, id => new Adapter<TInput, TResult>(transport, id.Value + "-" + handle.Name, Interpret));
        bindings.Add(binding);
        documents.AddRange(protocol.Documents);
        return protocol;
    }

    internal DurableOperationAdapterCatalog Adapters(EmissionId emission) =>
        new(adapters.Values.Select(create => create(emission)));

    internal CompiledProcessPlan Compile<TInput, TResult>(Process<TInput, TResult> definition)
    {
        _ = Bindings;
        if (bindings.Count == 0) throw new ArgumentException("Declare at least one durable request.");
        var validation = InteractionContractCatalog.TryCreate([.. documents.DistinctBy(d => d.Reference)], out var contracts);
        if (!validation.IsValid) throw new InvalidOperationException(string.Join("\n", validation.Diagnostics.Select(d => d.Message)));
        var result = definition.Compile(new(interactionContracts: contracts));
        if (!result.IsSuccessful) throw new InvalidOperationException(string.Join("\n", result.Validation.Diagnostics.Select(d => d.Message)));
        var requests = result.Plan!.Definition.Nodes.OfType<RequestProcessNode>().ToArray();
        if (result.Plan.Definition.RecoveryPolicy != ProcessRecoveryPolicy.ContinueAttempt || requests.Length == 0 || requests.Any(node => !adapters.ContainsKey(node.Contract)) ||
            result.Plan.Definition.Nodes.Any(n => n is not (RequestProcessNode or ChoiceProcessNode or MatchProcessNode
                or ReturnProcessNode or FailProcessNode)))
            throw new ArgumentException("Durable event reactions require a bounded request-only Process with bindings for every effect.");
        ValidateKeys(result.Plan.Definition);
        return result.Plan;
    }

    // The generator may clone a correction at several mutually exclusive exits. Only two
    // uses on the same path would alias a provider key, so compare reachable sites.
    static void ValidateKeys(ProcessDefinition definition)
    {
        var nodes = definition.Nodes.ToDictionary(n => n.Id);
        foreach (var request in definition.Nodes.OfType<RequestProcessNode>())
        {
            var visited = new HashSet<ExecutionNodeId>();
            var todo = new Stack<ExecutionNodeId>(Targets(request));
            while (todo.TryPop(out var next))
            {
                if (!visited.Add(next)) continue;
                var node = nodes[next];
                if (node is RequestProcessNode other && other.Contract == request.Contract)
                    throw new ArgumentException($"Request {request.Id} would reuse a provider key at {other.Id}.");
                foreach (var target in Targets(node)) todo.Push(target);
            }
        }

        static IEnumerable<ExecutionNodeId> Targets(ProcessNode node) => node switch
        {
            RequestProcessNode r => r.Outcomes.SelectMany(o => o.OnCancellation is { } c
                ? new[] { o.Continuation.Edge.Target, c.Edge.Target } : [o.Continuation.Edge.Target]),
            ChoiceProcessNode c => WithFallback(c.Cases.Select(x => x.Next.Target), c.Fallback),
            MatchProcessNode m => WithFallback(m.Cases.Select(x => x.Next.Target), m.Fallback),
            _ => []
        };

        static IEnumerable<ExecutionNodeId> WithFallback(IEnumerable<ExecutionNodeId> targets, ProcessFallback? fallback)
            => fallback == null ? targets : targets.Append(fallback.Next.Target);
    }

    sealed class Adapter<TInput, TResult>(IdempotentJsonRequest<TInput, TResult> transport, string key,
        Func<TResult, RequestTerminalOutcome> interpret) : IDurableOperationAdapter
    {
        public DurableOperationAdapterCapabilities Capabilities { get; } = new(
            DurableOperationIdempotencyEvidence.TargetDeduplication, DurableOperationReconciliationCapability.Supported,
            [transport.Definition]);

        static TInput Input(RequestEnvelope request) =>
            (request.Payload.Value ?? throw new InvalidOperationException("Missing request input.")).Deserialize<TInput>()!;

        public async ValueTask<DurableOperationAttemptObservation> ExecuteAsync(
            OperationContext context, DurableOperationInvocation invocation)
        {
            var result = await transport.ExecuteAsync(key, Input(invocation.Request), context.CancellationToken).ConfigureAwait(false);
            return new DurableOperationOutcomeObservation(interpret(result));
        }

        public async ValueTask<DurableOperationReconciliationObservation> ReconcileAsync(
            OperationContext context, DurableOperationReconciliationRequest request)
        {
            var lookup = await transport.LookupForInputAsync(key, Input(request.Request), context.CancellationToken).ConfigureAwait(false);
            return lookup.Found ? new DurableOperationReconciledOutcome(interpret(lookup.Result!))
                : new DurableOperationConfirmedNotExecuted();
        }
    }
}
