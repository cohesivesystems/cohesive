using System.Collections.Immutable;
using System.Text.Json;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Cohesive.Processes.Compilation;
using Cohesive.Processes.IR;

namespace Cohesive.Integrations.Authoring;

// Bounded specialization of a Request-only Process. Every node reuses the same
// immutable payload, so its only live state between calls is the refusal path.
// The worker already owns the outbox, lease and terminal transaction.
internal sealed class ProviderFallbackProcess
{
    readonly RequestContractReference reference;
    readonly InteractionContractCatalog catalog;
    readonly RequestContractDefinition contract;
    readonly string refusal;
    readonly string success;
    Plan? recent;

    internal ProviderFallbackProcess(RequestContractReference reference,
        ImmutableArray<ExecutionDefinitionDocument> documents, string refusal)
    {
        this.reference = reference;
        this.refusal = refusal;
        var validation = InteractionContractCatalog.TryCreate(documents, out var contracts);
        if (!validation.IsValid) throw new ArgumentException(validation.Diagnostics[0].Message);
        catalog = contracts!;
        contract = (RequestContractDefinition)documents.Single(d => d.Reference == reference.Definition)
            .GetDefinition<InteractionContractDefinition>();
        success = contract.Response.TerminalOutcomes.OfType<RequestResultDefinition>().Single().Id.Value;
    }

    internal sealed record Plan(RequestDestination[] Accounts, CompiledProcessPlan Graph,
        IReadOnlyDictionary<ExecutionNodeId, RequestDestination> Destinations);

    internal Plan Prepare(RequestDestination[] accounts)
    {
        var previous = Volatile.Read(ref recent);
        if (previous != null && accounts.SequenceEqual(previous.Accounts)) return previous;

        static ExecutionNodeId Node(RequestDestination account) => new($"offer/{account.Provider}/{account.Connection}");
        var nodes = ImmutableArray.CreateBuilder<ProcessNode>();
        for (var i = 0; i < accounts.Length; i++)
        {
            var id = Node(accounts[i]);
            var branches = ImmutableArray.CreateBuilder<ProcessRequestOutcomeBranch>();
            foreach (var outcome in contract.Response.TerminalOutcomes)
            {
                var branch = id.Value + "/" + outcome.Id.Value;
                var target = outcome.Id.Value == success ? new ExecutionNodeId("accepted")
                    : outcome.Id.Value == refusal && i + 1 < accounts.Length ? Node(accounts[i + 1])
                    : new ExecutionNodeId("failed");
                var edge = new ProcessEdge(new(branch + "/next"), target);
                var output = new ProcessOutputBinding(new(branch), outcome.Schema.Contract);
                branches.Add(new(new(branch), outcome.Id, new(edge, output)));
            }
            nodes.Add(new RequestProcessNode(id, reference, Expr.BoundValue(ProcessBindingIds.Input), branches.ToImmutable()));
        }
        nodes.Add(new ReturnProcessNode(new("accepted"), Expr.Const(true)));
        nodes.Add(new FailProcessNode(new("failed"), Expr.Const(false)));
        var definition = new ProcessDefinition(contract.Payload.Contract, new(new ScalarTypeRef(ScalarTypeKind.Bool)),
            Node(accounts[0]), nodes.ToImmutable(), ProcessRecoveryPolicy.ContinueAttempt);
        var document = ProcessDefinitionDocuments.Create(new(reference.Definition.DefinitionId.Value + "/fallback"),
            reference.Definition.RevisionId, definition, new(new("cohesive.integrations.fallback", "1"),
                new("fallback:" + reference.Definition.Fingerprint.Value), DocumentOrigin.Generated));
        var compilation = ProcessStaticCompiler.Compile(document, new(interactionContracts: catalog));
        var plan = new Plan(accounts, compilation.Plan ?? throw new InvalidOperationException(compilation.Validation.Diagnostics[0].Message),
            accounts.ToDictionary(Node));
        // Do not retain the key, payload or an unbounded cache of orderings.
        Volatile.Write(ref recent, plan);
        return plan;
    }

    sealed record Progress(int Version, string Identity, string Graph, string[] Refused);
    internal sealed record Position(CompiledProcessPlan Graph, RequestProcessNode Current, string[] Refused);

    static ProcessNode Follow(CompiledProcessPlan graph, RequestProcessNode node, string outcome) =>
        graph.GetNode(node.Outcomes.Single(b => b.Outcome.Value == outcome).Continuation.Edge.Target);

    internal Position Resume(Plan plan, string identity, string? checkpoint)
    {
        var graph = plan.Graph;
        var current = (RequestProcessNode)graph.GetNode(graph.Definition.Entry);
        if (checkpoint == null) return new(graph, current, []);
        Progress? progress;
        try { progress = JsonSerializer.Deserialize<Progress>(checkpoint); }
        catch (JsonException error) { throw new InvalidOperationException("Invalid fallback checkpoint.", error); }
        if (progress is not { Version: 1, Refused.Length: > 0 } || progress.Identity != identity ||
            progress.Graph != graph.DefinitionReference.Fingerprint.Value)
            throw new InvalidOperationException("Checkpoint does not match the pinned fallback Process.");
        foreach (var id in progress.Refused)
        {
            if (current.Id.Value != id || Follow(graph, current, refusal) is not RequestProcessNode next)
                throw new InvalidOperationException("Invalid fallback refusal path.");
            current = next;
        }
        return new(graph, current, progress.Refused);
    }

    internal string? Settle(Position position, string identity, bool accepted)
    {
        var target = Follow(position.Graph, position.Current, accepted ? success : refusal);
        if (accepted && target is ReturnProcessNode || !accepted && target is FailProcessNode) return null;
        if (accepted || target is not RequestProcessNode) throw new InvalidOperationException("Invalid fallback edge.");
        return JsonSerializer.Serialize(new Progress(1, identity, position.Graph.DefinitionReference.Fingerprint.Value,
            [.. position.Refused, position.Current.Id.Value]));
    }
}
