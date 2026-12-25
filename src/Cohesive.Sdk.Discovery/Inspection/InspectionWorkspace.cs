using System.Collections.Immutable;
using Cohesive.Model;
using Cohesive.Relations.IR;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Model.Serialization;
using Cohesive.Processes.IR;
using Cohesive.Relations.Serialization;
using Cohesive.Semantics;
using Cohesive.Transitions.IR;

namespace Cohesive.Sdk.Discovery;

internal static class InspectionWorkspace
{
    internal static SemanticWorkspace Open(string root, string bundlePath) => new(root, bundlePath,
        new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, DocumentValidationResult>>
        {
            [ServiceDefinitionDocuments.Kind] = document => ServiceDefinitionDocuments.ValidateAndProject(document, out _),
            [TransitionDefinitionDocuments.Kind] = TransitionDefinitionDocuments.Validate,
            [ProcessDefinitionDocuments.Kind] = ProcessDefinitionDocuments.Validate,
            [HostedQueryDefinitionDocuments.Kind] = HostedQueryDefinitionDocuments.Validate
        }, new Dictionary<ExecutionDefinitionKind, Func<ExecutionDefinitionDocument, IReadOnlyList<ExecutionDefinitionReference>>>
        {
            [ServiceDefinitionDocuments.Kind] = document => document.GetDefinition<ServiceDefinition>().GetDefinitionDependencies(),
            [ProcessDefinitionDocuments.Kind] = ReadProcessReferences,
            [HostedQueryDefinitionDocuments.Kind] = document => document.GetDefinition<Cohesive.Relations.IR.HostedQueryDefinition>().Dependencies.Select(d => d.Definition).ToArray(),
            [TransitionDefinitionDocuments.Kind] = _ => []
        }, DomainDocumentReaders.Readers, ReadContractReferences);

    static ImmutableArray<WorkspaceDocumentReference> ReadContractReferences(ExecutionDefinitionDocument document)
    {
        IEnumerable<ValueContract> contracts = document.Kind == TransitionDefinitionDocuments.Kind ? Transition(document.GetDefinition<TransitionDefinition>())
            : document.Kind == ProcessDefinitionDocuments.Kind ? Process(document.GetDefinition<ProcessDefinition>())
            : document.Kind == HostedQueryDefinitionDocuments.Kind ? Query(document.GetDefinition<HostedQueryDefinition>()) : [];
        var shapes = contracts.Where(c => c.Shape is not null).Select(c => c.Shape!.Value);
        if (document.Kind == ServiceDefinitionDocuments.Kind)
            shapes = shapes.Concat(document.GetDefinition<ServiceDefinition>().Operations.Select(o => o switch
            {
                ServiceTransitionOperation t => (QualifiedShapeId?)t.Entity,
                ServiceProcessEntityResultOperation r => r.Entity,
                _ => null
            }).OfType<QualifiedShapeId>());
        return [.. shapes.Distinct().Select(s => ShapeWorkspaceProjection.Identity(ShapeWorkspaceProjection.ShapeId(s)))];
        static IEnumerable<ValueContract> Transition(TransitionDefinition d) => [d.Input, d.Observation, d.Outcome];
        static IEnumerable<ValueContract> Process(ProcessDefinition d) => [d.Input, d.Result];
        static IEnumerable<ValueContract> Query(HostedQueryDefinition d) => [d.Input, d.Result];
    }

    static IReadOnlyList<ExecutionDefinitionReference> ReadProcessReferences(ExecutionDefinitionDocument document)
    {
        if (!ProcessDefinitionDocuments.Validate(document).IsValid)
            throw new InvalidOperationException("Process reference inspection requires valid domain semantics. Use check for diagnostics.");
        return document.GetDefinition<ProcessDefinition>().GetDefinitionDependencies();
    }

}
