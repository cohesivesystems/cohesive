using Cohesive.Relations.Execution;
using Cohesive.Adapters.Postgres.Infra;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Processes.Authoring;
using Cohesive.Infra;
using Cohesive.Infra.Realization;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Compilation;
using Cohesive.Relations.Infra;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Prepares selected service queries through the existing PostgreSQL compiler, for runtime and Infra.</summary>
public static class PostgresServiceExtensions
{
    /// <summary>Bind a single finite Process with the same authorization policy at admission and on each locked row.</summary>
    /// <remarks>The trusted tenant is the physical partition for this target. The Process supplies isolation.</remarks>
    public static ServiceRuntime BindAtomicService<TInput, TResult>(this PostgresPersistenceRegistration storage,
        ExecutionDefinitionDocument declaration, Process<TInput, TResult> process,
        InteractionAuthorityScope scope, IEnumerable<ProcessDependency> dependencies,
        IServiceInvocationAuthorization authorization)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(authorization);
        var validation = ServiceDefinitionDocuments.ValidateAndProject(declaration, out var definition);
        if (!validation.IsValid) throw new ServiceBindingValidationException(validation);
        if (definition!.Operations is not [ServiceProcessOperation operation] || operation.Process != process.Reference)
            throw new ArgumentException("Expected one service operation referencing this exact Process.", nameof(declaration));
        var binding = storage.BindAtomic(process, scope, dependencies,
            (context, snapshot) => authorization.AuthorizeResourceAsync(context, operation, snapshot),
            validateResource: entity => authorization.ValidateResource(operation, entity));
        return new ServiceRuntime(declaration, [new ServiceEphemeralProcessBinding(operation.Id, binding)], authorization);
    }

    /// <summary>Prepares endpoint-selected queries once and contributes their requirements and native evidence.</summary>
    /// <param name="resource">Canonical resource receiving the prepared attachment.</param>
    /// <param name="bindings">Offline database mappings.</param>
    /// <param name="plan">Validated endpoint selections, including query bounds and consistency.</param>
    /// <param name="implementation">Optional explicit implementation identity; defaults to postgres/{node}/implementation.</param>
    /// <returns>The resource with requirements and prepared evidence attached.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="InvalidOperationException">The resource already has a preparation.</exception>
    /// <exception cref="ArgumentException">Requirements conflict or no queries are selected.</exception>
    /// <exception cref="ServiceBindingValidationException">Endpoint coverage or placement is invalid.</exception>
    /// <exception cref="RelationQueryPreparationException">Semantic preparation fails.</exception>
    /// <exception cref="PostgresQueryPreparationException">Native compilation fails.</exception>
    public static InfrastructureResourceBuilder Postgres(this InfrastructureResourceBuilder resource,
        PostgresPersistenceBindings bindings, ServiceImplementationPlan plan,
        InfrastructureTargetFacilityId? implementation = null)
    {
        ArgumentNullException.ThrowIfNull(resource);
        return resource.Prepared(bindings.PrepareService(plan,
            implementation ?? new InfrastructureTargetFacilityId($"postgres/{resource.Id.Value}/implementation")));
    }

    /// <summary>Derives native snapshot requirements and evidence from the service's selected query registrations.</summary>
    /// <param name="bindings">Offline database mappings.</param><param name="service">Service with explicit selected relational queries.</param>
    /// <param name="implementation">Stable target implementation identity.</param><returns>Database-affine prepared query evidence.</returns>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">There are no queries or a selected query cannot supply native snapshot evidence.</exception>
    /// <exception cref="RelationQueryPreparationException">A semantic query is invalid.</exception>
    /// <exception cref="PostgresQueryPreparationException">Native compilation fails.</exception>
    public static PostgresPreparedQueryEvidence PrepareService(this PostgresPersistenceBindings bindings,
        ServiceBuilder service, InfrastructureTargetFacilityId implementation) => PrepareService(bindings, service.Dependencies, implementation);

    /// <summary>Validates endpoint coverage and prepares native query evidence directly from the portable implementation plan.</summary>
    /// <param name="bindings">Offline native database mappings.</param>
    /// <param name="plan">Endpoint implementation authority; reading its selections freezes and validates the plan.</param>
    /// <param name="implementation">Stable target implementation identity.</param>
    /// <returns>Database-affine snapshot requirements and prepared PostgreSQL evidence, without database IO.</returns>
    /// <exception cref="ArgumentNullException">Bindings or plan is null.</exception>
    /// <exception cref="ServiceBindingValidationException">Endpoint coverage or native query selection is invalid.</exception>
    /// <exception cref="ArgumentException">The plan selects no queries.</exception>
    /// <exception cref="RelationQueryPreparationException">Semantic query compilation fails.</exception>
    /// <exception cref="PostgresQueryPreparationException">Native query preparation fails.</exception>
    public static PostgresPreparedQueryEvidence PrepareService(this PostgresPersistenceBindings bindings,
        ServiceImplementationPlan plan, InfrastructureTargetFacilityId implementation)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(plan);
        return PrepareService(bindings, plan.QueryDependencies, implementation);
    }

    /// <summary>Prepares query evidence from API-derived dependency selections.</summary>
    /// <param name="bindings">Offline native mappings.</param><param name="service">Selected query requirements.</param>
    /// <param name="implementation">Target implementation identity.</param><returns>Native prepared evidence.</returns>
    public static PostgresPreparedQueryEvidence PrepareService(this PostgresPersistenceBindings bindings,
        ServiceDependencies service, InfrastructureTargetFacilityId implementation)
    {
        ArgumentNullException.ThrowIfNull(bindings); ArgumentNullException.ThrowIfNull(service);
        return PrepareService(bindings, service.Queries, implementation);
    }

    /// <summary>Prepares routed selections from any number of independent API modules, without IO.</summary>
    /// <param name="bindings">Native entity placement.</param><param name="queries">Routed selections.</param>
    /// <param name="implementation">Target identity.</param><returns>Validated native evidence.</returns>
    public static PostgresPreparedQueryEvidence PrepareService(this PostgresPersistenceBindings bindings,
        IEnumerable<ServiceQuerySelection> queries, InfrastructureTargetFacilityId implementation)
    {
        var selected = queries.ToArray();
        foreach (var query in selected) RequireNative(query);
        return PostgresInfrastructure.Prepare(implementation, bindings, selected.Select(query =>
            new QuerySnapshotRequirement(query.Reference.DefinitionId.Value, query.Reference.RevisionId.Value, query.Request)).ToArray());
    }

    /// <summary>Prepares a selected service query using the same declaration and bounds consumed by infrastructure preparation.</summary>
    /// <typeparam name="TInput">Input projection.</typeparam><typeparam name="TResult">Result projection.</typeparam>
    /// <param name="persistence">Bound native persistence.</param><param name="service">Service query selections.</param>
    /// <param name="query">Exact selected typed query.</param><returns>A host-lifetime prepared reader.</returns>
    /// <exception cref="ServiceBindingValidationException">The query is unselected or its exact semantic inputs differ.</exception>
    /// <exception cref="RelationQueryPreparationException">Semantic compilation fails.</exception>
    /// <exception cref="PostgresQueryPreparationException">Native preparation fails.</exception>
    public static PostgresQueryReader<TInput, TResult> Query<TInput, TResult>(this PostgresPersistenceRegistration persistence,
        ServiceBuilder service, RelationQuery<TInput, TResult> query) => Query(persistence, service.Dependencies, query);

    /// <summary>Prepares a query selected by an API implementation model.</summary>
    /// <typeparam name="TInput">Input type.</typeparam><typeparam name="TResult">Result type.</typeparam>
    /// <param name="persistence">Native mappings and data source.</param><param name="service">Selected query bounds and requirements.</param>
    /// <param name="query">Exact query authority.</param><returns>A prepared reader.</returns>
    public static PostgresQueryReader<TInput, TResult> Query<TInput, TResult>(this PostgresPersistenceRegistration persistence,
        ServiceDependencies service, RelationQuery<TInput, TResult> query)
    {
        ArgumentNullException.ThrowIfNull(persistence); ArgumentNullException.ThrowIfNull(service); ArgumentNullException.ThrowIfNull(query);
        var selected = service.Queries.SingleOrDefault(item =>
            item.Request.DefinitionDocument.DefinitionFingerprint == query.CompilationRequest.DefinitionDocument.DefinitionFingerprint);
        if (selected is null || Fingerprint(selected.Request) != Fingerprint(query.CompilationRequest))
            throw new ServiceBindingValidationException(new([new(ServiceBindingDiagnosticCodes.QueryUnselected, Cohesive.Model.DiagnosticSeverity.Error,
                "The exact query must be selected on the service before native preparation.", "/bindings/queries")]));
        RequireNative(selected);
        return persistence.Query(query, selected.MaximumRows, selected.MaximumBytes);
    }

    static void RequireNative(ServiceQuerySelection query)
    {
        if (!Enum.IsDefined(query.Consistency))
            throw new ServiceBindingValidationException(new([new(ServiceBindingDiagnosticCodes.QueryPlacementUnsupported, Cohesive.Model.DiagnosticSeverity.Error,
                "The query consistency requirement is unknown.", "/bindings/queries")]));
    }

    static RelationQueryPlanComponentFingerprint Fingerprint(RelationQueryCompilationRequest request)
    {
        var result = RelationQueryStaticCompiler.Compile(request);
        if (!result.IsSuccessful) throw new RelationQueryPreparationException("service query", result);
        return RelationQueryCompiledPlanReferenceFingerprinter.Compute(RelationQueryCompiledPlanReference.From(result.Plan!));
    }
}
