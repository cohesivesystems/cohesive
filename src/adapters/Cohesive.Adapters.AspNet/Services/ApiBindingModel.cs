using System.Collections.Immutable;
using Cohesive.Api.Execution.Services;
using Cohesive.Prelude;
using Cohesive.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

/// <summary>Constructor-authored API implementation recipes; activation validates coverage without resolving storage.</summary>
/// <remarks>Use ServiceApiBindingsBuilder directly when inheritance is unnecessary. Native preparation is explicit and host-owned.</remarks>
public abstract class ApiBindingModel : IAuthoringModel, IServiceImplementationModel, IExecutionDocumentSource
{
    /// <summary>Construction-only implementation builder, shared with direct authoring.</summary>
    protected ServiceApiBindingsBuilder Bindings { get; } = new();
    internal ServiceApiBindingsBuilder Builder => Bindings;
    /// <summary>Portable selection evidence for infrastructure preparation.</summary>
    public ServiceImplementationPlan Plan => Bindings.Plan;
    /// <summary>Inspect service declarations and bound atomic subject processes once per exact reference.</summary>
    /// <remarks>References without an authored document remain dependencies. No runtime provider is resolved.</remarks>
    public IReadOnlyList<ExecutionDefinitionDocument> ExecutionDocuments => Plan.Implementations
        .Select(implementation => implementation.Service)
        .OfType<ServiceEndpointOperation>()
        .SelectMany(static service => service.ProcessDocument is { } process
            ? new[] { service.Declaration, process }
            : [service.Declaration])
        .DistinctBy(document => document.Reference)
        .ToImmutableArray();

    void IAuthoringModel.Complete() => Bindings.Complete();
    /// <summary>Resolves runtime bindings once for the supplied host and persistence.</summary>
    /// <param name="services">Host services.</param><param name="persistence">Caller-owned native persistence.</param>
    /// <param name="durableProvider">Optional native provider for durable execution when preparing before host construction.</param>
    /// <returns>Prepared HTTP bindings.</returns>
    public ServiceApiBindings Build(IServiceCollection services, IServicePersistence persistence, IDurableServiceProcessProvider? durableProvider = null) => Bindings.Build(services, persistence, durableProvider);
}
