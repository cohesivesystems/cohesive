using System.Text.Json;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.IR;
using Cohesive.Semantics;

namespace Cohesive.Sdk.Discovery;

// An inspection view only. Node numbers index the canonical array, never execution order.
internal static class AtomicPostTrace
{
    internal static WorkspaceResult<JsonElement> Read(SemanticWorkspace workspace, string route, string? snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        return workspace.InspectExecutions(snapshot, documents => Project(documents.ToArray(), route));
    }

    static JsonElement Project(ExecutionDefinitionDocument[] documents, string route)
    {
        var matches = new List<(ExecutionDefinitionReference, ServiceAtomicPostOperation)>();
        foreach (var document in documents.Where(d => d.Kind == ServiceDefinitionDocuments.Kind))
        {
            if (!ServiceDefinitionDocuments.ValidateAndProject(document, out var service).IsValid)
                throw new InvalidOperationException("Invalid service declaration. Check the workspace.");
            foreach (var post in service!.Operations.OfType<ServiceAtomicPostOperation>())
                if (post.Route == route) matches.Add((document.Reference, post));
        }
        if (matches.Count != 1)
            throw new InvalidOperationException($"Expected one atomic POST for this exact route template, found {matches.Count}.");
        var (owner, operation) = matches[0];
        var target = documents.SingleOrDefault(d => d.Reference == operation.Process);
        if (target == null || !ProcessDefinitionDocuments.Validate(target).IsValid)
            throw new InvalidOperationException("Export the exact referenced Process with the Service and check its integrity.");
        var process = target.GetDefinition<ProcessDefinition>();
        if (process.AtomicIsolation == null)
            throw new InvalidOperationException("The linked Process is not atomic.");
        var indexes = process.Nodes.Select((node, index) => (node.Id, index)).ToDictionary(x => x.Id, x => x.index);
        int Index(ProcessEdge edge) => indexes[edge.Target];
        object Step(ProcessNode node, int index) => node switch
        {
            EvaluateRelationProcessNode read => new { index, read = read.Relation.DefinitionId.Value, next = Index(read.Continuation.Edge) },
            InvokeTransitionProcessNode write => new { index, transition = write.Transition.DefinitionId.Value,
                write.ReturnRejection, next = Index(write.Continuation.Edge) },
            ChoiceProcessNode choice => new { index, cases = choice.Cases.Select(c => Index(c.Next)),
                fallback = choice.Fallback is null ? (int?)null : Index(choice.Fallback.Next) },
            ReturnProcessNode => new { index, terminal = "return" },
            FailProcessNode => new { index, terminal = "fail" },
            _ => throw new InvalidOperationException("Unsupported atomic graph node. Inspect the Process document directly.")
        };
        var view = JsonSerializer.SerializeToElement(new
        {
            service = owner, operation, isolation = process.AtomicIsolation.ToString(),
            entry = indexes[process.Entry], nodes = process.Nodes.Select(Step),
            scope = "Possible paths by node index. Inspect /definition/nodes/{index} for expressions. Projected reads run after commit. Transition rejection rolls back unless returned to the process. Host bindings are external."
        }, StrictDocumentJson.CreateOptions());
        if (System.Text.Encoding.UTF8.GetByteCount(view.GetRawText()) > 16384)
            throw new InvalidOperationException("Trace exceeds 16 KiB. Inspect individual workspace documents.");
        return view;
    }
}
