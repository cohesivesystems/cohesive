using System.Collections.Immutable;
using System.Text.Json;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.IR;
using Cohesive.Relations.IR;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Serialization;
using Cohesive.Semantics;
using Cohesive.Transitions.IR;

namespace Cohesive.Sdk.Discovery;

internal sealed record ExplanationPage(string Id, string Kind, string SnapshotId, string Freshness, int ChangedInputs,
    string Scope, int IncompleteReferenceReaders, string[] Facts, int Total, int? NextOffset);

// The whole JSON page is budgeted, including metadata, escaping and continuation.
// Protocol envelopes (e.g. JSON-RPC) belong to the caller.
internal static class WorkspaceExplanation
{
    internal const int DefaultBytes = 2048;
    internal const int MaximumBytes = 16384;

    internal static ExplanationPage Explain(SemanticWorkspace workspace, string id, string? snapshot,
        int offset = 0, int bytes = DefaultBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (bytes is < 1024 or > MaximumBytes)
            throw new ArgumentOutOfRangeException(nameof(bytes), "Use 1024 to 16384 bytes.");
        if (offset < 0 || (offset > 0 && string.IsNullOrWhiteSpace(snapshot)))
            throw new ArgumentException("Use a nonnegative offset and pin the snapshot for later pages.");
        var read = workspace.InspectSubject(id, snapshot, (subject, edges, incomplete, documents) =>
            (subject.Kind, Incomplete: incomplete, Facts: Facts(subject, edges, documents).ToList()));
        var facts = read.Result.Facts;
        foreach (var path in read.ChangedInputs)
            facts.Add($"changed input {path}");
        if (offset > 0 && offset >= facts.Count)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var header = new ExplanationPage(id, read.Result.Kind, read.SnapshotId,
            read.ChangedInputs.IsEmpty ? "declared inputs match" : "stale", read.ChangedInputs.Length,
            "Exported declarations only. No runtime or placement guarantees.",
            read.Result.Incomplete, [], facts.Count, null);
        // Reserve the longest possible continuation and newline. JSON escaping counts toward the bound.
        var available = bytes - JsonSerializer.SerializeToUtf8Bytes(header, JsonSerializerOptions.Web).Length
            - Math.Max(4, facts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture).Length) - 2;
        var page = new List<string>();
        foreach (var fact in facts.Skip(offset))
        {
            var size = JsonSerializer.SerializeToUtf8Bytes(fact).Length + (page.Count > 0 ? 1 : 0);
            if (size > available)
            {
                if (page.Count > 0) break;
                const string marker = "Fact omitted for size. Increase bytes at this offset or use inspect.";
                if (JsonSerializer.SerializeToUtf8Bytes(marker).Length > available)
                    throw new ArgumentException("Increase bytes to fit the identity and omission marker.");
                page.Add(marker);
                break;
            }
            page.Add(fact);
            available -= size;
        }
        int next = offset + page.Count;
        return header with { Facts = [.. page], NextOffset = next < facts.Count ? next : null };
    }

    static IEnumerable<string> Facts(WorkspaceDocument subject, ImmutableArray<WorkspaceReference> edges,
        ImmutableArray<WorkspaceDocument> documents)
    {
        var id = subject.Reference.DefinitionId;
        if (subject.Source is { } source)
            yield return $"source {source.Reference}";
        else
            yield return "source unavailable";
        foreach (var edge in edges.Where(e => e.Expected.DefinitionId == id))
            yield return $"consumer {edge.Source.DefinitionId.Value} ({Link(edge)})";

        var doc = subject.Execution;
        var compact = false;
        if (doc?.Kind == TransitionDefinitionDocuments.Kind)
        {
            var transition = doc.GetDefinition<TransitionDefinition>();
            foreach (var guard in transition.Preconditions)
                yield return $"guard {guard.Id.Value} {Describe(guard.Predicate)}";
            foreach (var step in Steps(transition.Body))
                yield return step;
            foreach (var invariant in transition.Invariants)
                yield return $"invariant {Describe(invariant.Predicate)}";
            if (transition.MachineBinding is not null)
                yield return "machine constraints also apply. Inspect the machine binding.";
        }
        else if (doc?.Kind == ProcessDefinitionDocuments.Kind)
        {
            var process = doc.GetDefinition<ProcessDefinition>();
            yield return process.AtomicIsolation is { } isolation
                ? $"root transaction requires {isolation}" : "no root atomicity demand";
            foreach (var step in Process(process))
                yield return step;
        }
        else if (doc?.Kind == InteractionContractDocuments.Kind &&
                 doc.GetDefinition<InteractionContractDefinition>() is RequestContractDefinition request)
        {
            var rule = request.Response;
            yield return $"retry {rule.Retry}, ambiguous {rule.AmbiguousOutcome}, unresolved {rule.UnresolvedOutcome}";
            yield return $"retention {rule.RetentionHorizon:c}, duplicate {rule.DuplicateResult}, late {rule.LateResult}, stale {rule.StaleResult}";
            foreach (var response in rule.TerminalOutcomes)
                yield return $"terminal {response.Id.Value}";
            yield return "Delivery worker bindings are outside the request contract.";
        }
        else if (doc?.Kind == ServiceDefinitionDocuments.Kind)
        {
            foreach (var op in doc.GetDefinition<ServiceDefinition>().Operations)
            {
                var action = op switch
                {
                    ServiceProcessOperation process => $"process {process.Process.DefinitionId.Value}",
                    ServiceTransitionOperation command => $"transition {command.Transition.DefinitionId.Value}",
                    ServiceQueryOperation query => $"query {query.Query.DefinitionId.Value}",
                    ServiceEntityReadOperation read => $"entity read {read.Query.DefinitionId.Value}",
                    _ => $"{op.GetType().Name} (details omitted)"
                };
                yield return $"{op.Id} {action} grants [{string.Join(", ", op.AuthorizationRequirements.Select(r => r.Id))}]";
            }
        }
        else if (subject.Kind == DomainDocumentReaders.RelationKind)
        {
            if (!RelationQueryJsonSerializer.TryDeserialize(subject.Json.GetRawText(), out var relation).IsValid || relation is null)
                throw new InvalidOperationException("Expected a validated relation document.");
            var views = documents.Where(d => d.Kind == DomainDocumentReaders.MaintenanceKind
                && d.Dependencies is { Length: 1 } links && links[0] == subject.Reference)
                .OrderBy(d => d.Reference.DefinitionId.Value, StringComparer.Ordinal).ToArray();
            compact = views.Length > 0;
            foreach (var fact in Query(relation.Definition, views))
                yield return fact;
        }
        else if (subject.Kind == DomainDocumentReaders.MaintenanceKind)
        {
            if (!edges.Any(e => e.Source == subject.Reference && e.IsExactMatch))
                yield return "No matching relation fingerprint. Maintenance details withheld.";
            else
            {
                foreach (var fact in Maintenance(subject))
                    yield return fact;
            }
        }
        else
            yield return "No specialized summary. Use inspect for the full definition.";

        var dependencies = edges.Where(e => e.Source.DefinitionId == id);
        if (compact)
        {
            var absent = dependencies.Count(e => e.Available is null);
            if (absent > 0)
                yield return $"{absent} referenced definitions absent. Use references for IDs.";
            dependencies = dependencies.Where(e => e.Available is not null);
        }
        foreach (var edge in dependencies)
            yield return $"uses {edge.Expected.DefinitionId.Value} ({Link(edge)})";
        foreach (var location in (subject.SourceMap?.Entries ?? []).Select(e => e.Location).Prepend(subject.Source?.Location).OfType<Cohesive.Execution.ExecutionSourceLocation>().Distinct())
            yield return $"source {location.Path} lines {location.StartLine}-{location.EndLine}";
    }

    static string Link(WorkspaceReference edge) =>
        edge.Available is null ? "absent" : edge.IsExactMatch ? "exact" :
        edge.Expected.Fingerprint is null ? "identity only" : "mismatch";

    static IEnumerable<string> Process(ProcessDefinition process)
    {
        // Use short page-stable node labels, preserving actual edges rather than implying linear execution.
        var labels = process.Nodes.Select((node, index) => (node.Id, Label: index + 1))
            .ToDictionary(pair => pair.Id, pair => pair.Label);
        string Next(ProcessEdge edge) => $"to #{labels[edge.Target]}";
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in process.Nodes)
        {
            var output = node switch
            {
                EvaluateRelationProcessNode read => read.Continuation.Output,
                InvokeTransitionProcessNode call => call.Continuation.Output,
                _ => null
            };
            if (output is not null)
                outputs[output.Binding.Value] = $"result(#{labels[node.Id]})";
        }
        yield return $"entry #{labels[process.Entry]}. Follow edges from entry. Labels identify nodes.";
        foreach (var node in process.Nodes.OrderBy(n => n switch
        {
            EvaluateRelationProcessNode or InvokeTransitionProcessNode or RequestProcessNode or EmitEventProcessNode => 0,
            ChoiceProcessNode => 1,
            _ => 2
        }))
        {
            var label = $"#{labels[node.Id]}";
            switch (node)
            {
                case InvokeTransitionProcessNode call:
                    yield return $"{label} transition {call.Transition.DefinitionId.Value} {Next(call.Continuation.Edge)}";
                    break;
                case EvaluateRelationProcessNode read:
                    yield return $"{label} read {read.Relation.DefinitionId.Value} {Next(read.Continuation.Edge)}";
                    break;
                case RequestProcessNode request:
                    yield return $"{label} request {request.Contract.Definition.DefinitionId.Value}";
                    foreach (var outcome in request.Outcomes)
                    {
                        yield return $"{label} on {outcome.Outcome.Value} {Next(outcome.Continuation.Edge)}";
                        if (outcome.OnCancellation is { } cancel)
                            yield return $"{label} cancelled with {outcome.Outcome.Value} {Next(cancel.Edge)}";
                    }
                    break;
                case EmitEventProcessNode emit:
                    yield return $"{label} emit {emit.Contract.Definition.DefinitionId.Value} {Next(emit.Next)}";
                    break;
                case ChoiceProcessNode choice:
                    foreach (var branch in choice.Cases)
                        yield return $"{label} if {Describe(branch.Predicate, outputs)} {Next(branch.Next)}";
                    if (choice.Fallback is { } fallback)
                        yield return $"{label} otherwise {Next(fallback.Next)}";
                    break;
                case ReturnProcessNode done:
                    yield return $"{label} return {Describe(done.Result, outputs)}";
                    break;
                case FailProcessNode fail:
                    yield return $"{label} fail {Describe(fail.Result, outputs)}";
                    break;
                default:
                    yield return $"{label} {node.GetType().Name} (details omitted, use inspect)";
                    break;
            }
        }
        foreach (var node in process.Nodes)
            yield return $"#{labels[node.Id]} node {node.Id.Value}";
    }

    static IEnumerable<string> Steps(SequenceTransitionNode sequence)
    {
        foreach (var step in sequence.Steps)
        {
            yield return step switch
            {
                UpdateTransitionNode { Operation: SetTransitionPatch set } update => $"set {update.Path} = {Describe(set.Value)}",
                UpdateTransitionNode update => $"update {update.Path} {update.Operation.GetType().Name}",
                EmitTransitionNode emit => $"emit {emit.Contract.DefinitionId.Value}",
                MoveMachineTransitionNode move => $"machine edge {move.Edge.Value}",
                OutcomeTransitionNode outcome => $"outcome {outcome.Disposition}",
                _ => $"{step.Id.Value} {step.GetType().Name} (details omitted, use inspect)"
            };
        }
    }

    static IEnumerable<string> Maintenance(WorkspaceDocument view)
    {
        var data = RootedMaintenance.Read(view.Json).Payload;
        yield return $"PostgreSQL view {data.View}, root {data.Root}.{data.Key}";
        yield return "After source commit deliver complete before/after images (null for absent). Use distinct keys from both images, including old and new owners on moves. Refresh every matching root.";
        foreach (var operation in data.Publications)
            yield return $"{operation.Operation}: {operation.TransactionOwner} owns {operation.Isolation} transaction";
        if (data.Publications.FirstOrDefault(p => p.Operation == "ApplyAsync")?.OrderedCacheRoots is int roots)
            yield return $"ApplyAsync requires source order across all inputs. LRU capacity is {roots} roots per worker.";
        else if (data.Publications.Any(p => p.Operation == "ApplyOrderedAsync"))
            yield return "ApplyOrderedAsync requires complete source-ordered changes across inputs. Use ApplyAsync for invalidations.";
        yield return "One ApplyAsync call publishes all affected pages atomically. Separate calls commit independently. Caller must roll back a failed ApplyInTransactionAsync.";
        yield return "Source writes, external reads and wrapper behavior are outside this guarantee.";
        if (data.Dependencies.Any(d => !d.SourceLookup))
            yield return "Indexed lookups retain missing targets and empty child sets for later arrivals.";
        if (data.Dependencies.Any(d => d.SourceLookup))
            yield return "Current-source routes need every owner change. Delayed moves can leave old owners stale until delivered.";
        foreach (var edge in data.Dependencies)
        {
            var key = $"{edge.Child}.{edge.Lookup}";
            var direction = edge.Inverse ? $"owner {edge.Parent}" : $"via {edge.Parent}.{edge.Reference}";
            yield return $"{key} {direction} ({(edge.SourceLookup ? "current source" : "index")})";
        }
    }

    static IEnumerable<string> Query(RelationQueryDefinition definition, WorkspaceDocument[] views)
    {
        foreach (var collection in definition.Assembly?.Collections ?? [])
        {
            var key = collection.OrderBy is { } field ? $"{field} ascending then " : "";
            var identity = collection.Fields.FirstOrDefault(field => field.Source == collection.Identity)?.Target;
            yield return $"collection {collection.Target} order {key}{identity ?? collection.Identity} ordinal";
        }
        foreach (var view in views)
            foreach (var fact in Maintenance(view))
                yield return fact;
        foreach (var node in definition.Body.Nodes)
        {
            if (views.Length > 0 && node is TraverseRelationshipQueryNode or SourceQueryNode)
                continue;
            var detail = node switch
            {
                OrderQueryNode order => "order " + string.Join(", ", order.Orderings.Select(key =>
                    $"{Describe(key.Key)} {key.Direction} nulls {key.NullPlacement}")),
                PageQueryNode { Page: OffsetPageDefinition page } => $"limit {page.Limit} offset {page.Offset}",
                PageQueryNode page => $"keyset limit {page.Page.Limit}",
                SourceQueryNode source => $"source {source.Binding.Value} {source.Shape}",
                FilterQueryNode filter => $"filter {Describe(filter.Predicate)}",
                JoinQueryNode join => $"join {join.Kind} {Describe(join.Predicate)}",
                TraverseRelationshipQueryNode traversal => $"traverse {traversal.Relationship.Value} {traversal.JoinKind}",
                _ => $"{node.GetType().Name} (details omitted)"
            };
            yield return $"{node.Id.Value} {detail}";
        }
    }

    static string Literal(ObservationValue value) => value.Kind == ObservationValueKind.String
        ? JsonSerializer.Serialize(value.String) : value.ToString();

    static string Describe(Expr expression, Dictionary<string, string>? outputs = null) => expression switch
    {
        FieldExpr field => field.Binding is { } binding ? $"{outputs?.GetValueOrDefault(binding.Value) ?? binding.Value}.{field.Path}" : field.Path.ToString(),
        FieldRefExpr field => field.Path.ToString(),
        ParameterExpr parameter => $"parameter {parameter.Parameter}",
        BindingExpr value => outputs?.GetValueOrDefault(value.Binding.Value) ?? value.Binding.Value,
        LiteralExpr literal => Literal(literal.Value),
        ConstantExpr constant => Literal(constant.Value),
        BinaryExpr binary => $"({Describe(binary.Left, outputs)} {binary.Operator} {Describe(binary.Right, outputs)})",
        UnaryExpr unary => $"{unary.Operator}({Describe(unary.Operand, outputs)})",
        CallExpr call => $"{call.Function}({string.Join(", ", call.Arguments.Select(arg => Describe(arg, outputs)))})",
        _ => $"[{expression.GetType().Name} omitted]"
    };
}
