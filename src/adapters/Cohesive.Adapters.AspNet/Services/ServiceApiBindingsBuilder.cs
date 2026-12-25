using Cohesive.Relations.Execution;
using Cohesive.Api.Services;
using Cohesive.Transitions.Authoring;
using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Adapters.AspNet.Entities;
using Cohesive.Execution;
using Cohesive.Host.Services;
using Cohesive.Model;
using Cohesive.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Cohesive.Prelude;
using Cohesive.Processes.Authoring;
using Cohesive.Relations.Authoring;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

/// <summary>Composes partial implementations of instance-owned HTTP API contracts.</summary>
/// <remarks>Single-threaded authoring; Build freezes contributions. Existing API, query and service documents
/// remain authorities. Native route configuration is retained as host attachment, never portable semantics.</remarks>
public sealed class ServiceApiBindingsBuilder
{
    /// <summary>Portable admission and query evidence; can be inspected without persistence.</summary>
    public ServiceImplementationPlan Plan { get; } = new();

    static IResult ReadResponse((ApiResultKind Kind, object? Value) result) => result.Kind switch
    {
        ApiResultKind.Success => Results.Ok(result.Value),
        ApiResultKind.NotFound => Results.NotFound(),
        ApiResultKind.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
        ApiResultKind.DomainError when result.Value is ApiProblem problem =>
            Results.Json(problem, statusCode: ApiHttpResultConventions.DefaultStatusCode(result.Kind, typeof(ApiProblem))),
        _ => throw new InvalidOperationException("Unexpected service read outcome.")
    };

    internal bool RequiresDurableProvider { get; private set; }
    internal void RequireDurableProvider() => RequiresDurableProvider = true;
    readonly object buildGate = new();
    ServiceApiBindings? built;
    IServiceCollection? builtServices;
    IServicePersistence? builtPersistence;
    readonly List<Func<IServiceProcessLifetime, IServicePersistence, PreparedApiContribution>> contributions = [];
    readonly List<Action<IServiceCollection>> registrations = [];
    internal void ConfigureServices(Action<IServiceCollection> configure) => registrations.Add(configure);
    internal void Register(IServiceCollection services)
    {
        Complete();
        lock (buildGate)
        {
            if (builtServices is not null)
            {
                if (!ReferenceEquals(builtServices, services)) throw ServiceImplementationPlan.Error("services.api.hostMismatch", "API bindings belong to one host.");
                return;
            }
            foreach (var register in registrations) register(services);
            builtServices = services;
        }
    }
    readonly AuthoringState<ServiceApiBindingsBuilder> state;

    /// <summary>Starts an empty, host-local implementation composition.</summary>
    public ServiceApiBindingsBuilder() => state = new(() => this);

    /// <summary>Contributes implementations to a catalog that owns its definition; repeated contributions compose the same contract.</summary>
    /// <typeparam name="TApi">Application API declaration type.</typeparam>
    /// <param name="api">Shared instance-owned contract.</param><param name="configure">Setup-only contribution.</param>
    /// <returns>This builder.</returns>
    public ServiceApiBindingsBuilder Implement<TApi>(TApi api, Action<ServiceApiImplementation<TApi>> configure) where TApi : IApiDeclaration
    {
        ArgumentNullException.ThrowIfNull(api);
        return Implement(api, api.Definition, configure);
    }

    /// <summary>Contributes to a separately declared API using an arbitrary typed catalog.</summary>
    /// <typeparam name="TApi">Typed endpoint catalog.</typeparam><param name="api">Catalog used by selectors.</param>
    /// <param name="definition">Explicit contract authority.</param><param name="configure">Setup-only contribution.</param>
    /// <returns>This builder.</returns>
    public ServiceApiBindingsBuilder Implement<TApi>(TApi api, ApiDefinition definition, Action<ServiceApiImplementation<TApi>> configure)
    {
        ArgumentNullException.ThrowIfNull(api); ArgumentNullException.ThrowIfNull(definition); ArgumentNullException.ThrowIfNull(configure);
        return state.Edit(() =>
        {
            var count = contributions.Count;
            var registrationCount = registrations.Count;
            var previousDurableRequirement = RequiresDurableProvider;
            try { Plan.Contribute(definition, () => configure(new(this, api, definition))); }
            catch { RequiresDurableProvider = previousDurableRequirement; contributions.RemoveRange(count, contributions.Count - count); registrations.RemoveRange(registrationCount, registrations.Count - registrationCount); throw; }
            return this;
        });
    }

    /// <summary>Registers subject commands sharing a transaction authority and an admission policy.</summary>
    /// <typeparam name="T">Terminal outcomes declared by the commands.</typeparam>
    /// <param name="scope">Trusted authority and partition for each independent transaction.</param>
    /// <param name="authorization">Checks the selected operation and each accessed resource.</param>
    /// <param name="commands">One or more PostSubject declarations. The batch is admitted as a unit.</param>
    /// <returns>This builder for subsequent contributions.</returns>
    public ServiceApiBindingsBuilder BindAtomic<T>(InteractionAuthorityScope scope,
        IServiceInvocationAuthorization authorization, params ServiceSubjectApi<T>[] commands) where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Length == 0 || Array.Exists(commands, command => command is null))
            throw new ArgumentException("Provide at least one command and no null entries.", nameof(commands));

        var definition = new ApiDefinition(commands.Select(command => command.Responses.Endpoint).ToArray());
        return Implement(commands, definition, _ =>
        {
            foreach (var command in commands)
            {
                Plan.ImplementProcess(definition, command);
                var endpoint = command.Responses.Endpoint;
                AspNetAuthorizationPolicyResolver? policies = null;
                ConfigureServices(services => policies = ServiceProcessHttpAuthorization.Register(
                    services, endpoint, command.Operation, authorization));
                Add(storage =>
                {
                    var runtime = command.BindAtomic(storage, scope, authorization);
                    return new([endpoint], routes => routes.MapServiceSubjectProcess(command, runtime, policies)
                        .WithMetadata(command.Operation), []);
                });
            }
        });
    }

    /// <summary>Bind a subject group using its declared service identity policy.</summary>
    public ServiceApiBindingsBuilder BindAtomic<T>(InteractionAuthorityScope scope, ServiceSubjectGroup<T> group)
        where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(group);
        return BindAtomic(scope, group.ResolveAuthorization(), group);
    }

    /// <summary>Register one service with independent atomic commands and authorized point and collection reads.</summary>
    public ServiceApiBindingsBuilder BindAtomic<T>(InteractionAuthorityScope scope,
        IServiceInvocationAuthorization authorization, ServiceSubjectGroup<T> group) where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(authorization);
        ArgumentNullException.ThrowIfNull(group);
        authorization = group.ResolveAuthorization(authorization);
        var endpoints = SubjectEndpoints(group);
        var definition = new ApiDefinition(endpoints);
        return Implement(group, definition, _ =>
        {
            var policies = new Dictionary<ApiEndpoint, AspNetAuthorizationPolicyResolver>();
            void Register(ApiEndpoint endpoint, ServiceOperation operation)
            {
                ConfigureServices(services => policies.Add(endpoint, ServiceProcessHttpAuthorization.Register(
                    services, endpoint, operation, authorization)));
            }

            foreach (var command in group.Commands)
            {
                Plan.ImplementProcess(definition, command);
                Register(command.Responses.Endpoint, command.Operation);
            }
            foreach (var collection in group.Collections)
            {
                collection.ValidateAuthorization(authorization);
                Plan.ImplementRead(definition, collection);
                Register(collection.Endpoint, collection.Operation);
            }
            foreach (var read in group.Reads)
            {
                Plan.ImplementRead(definition, read);
                Register(read.Endpoint, read.Operation);
            }
            Add(storage => PrepareSubjects(group, endpoints, storage, scope, authorization, endpoint => policies[endpoint]));
        });
    }

    internal static ApiEndpoint[] SubjectEndpoints<T>(ServiceSubjectGroup<T> group) where T : struct, Enum
    {
        var endpoints = group.Commands.Select(command => command.Responses.Endpoint)
            .Concat(group.Reads.Select(read => read.Endpoint)).ToArray();
        foreach (var endpoint in endpoints)
            foreach (var parameter in endpoint.Operation.Http!.Parameters)
                ServiceEndpointRouteBuilderExtensions.ValidateSubjectRoute(endpoint.Operation.Http.Route, parameter.Name);
        foreach (var collection in group.Collections)
            if (Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(collection.Endpoint.Operation.Http!.Route).Parameters.Count != 0)
                throw new ArgumentException("A scoped collection route cannot accept caller parameters.");
        return [.. endpoints, .. group.Collections.Select(read => read.Endpoint)];
    }

    internal static PreparedApiContribution PrepareSubjects<T>(ServiceSubjectGroup<T> group, ApiEndpoint[] endpoints,
        IServicePersistence storage, InteractionAuthorityScope scope, IServiceInvocationAuthorization authorization,
        Func<ApiEndpoint, AspNetAuthorizationPolicyResolver> policies) where T : struct, Enum
    {
        var runtime = group.BindAtomic(storage, scope, authorization);
        return new(endpoints, routes =>
        {
            foreach (var command in group.Commands)
                routes.MapServiceSubjectProcess(command, runtime, policies(command.Responses.Endpoint))
                    .WithMetadata(command.Operation);
            foreach (var collection in group.Collections)
            {
                routes.MapApiEndpoint(collection.Endpoint, async (OperationContext context) =>
                {
                    var result = await runtime.ReadCollectionAsync(context, collection.Operation.Id).ConfigureAwait(false);
                    return ReadResponse(result);
                }, authorizationPolicyResolver: policies(collection.Endpoint)).WithMetadata(group.Declaration, collection.Operation);
            }
            foreach (var read in group.Reads)
            {
                routes.MapApiEndpoint(read.Endpoint, async (OperationContext context, HttpContext http) =>
                {
                    var subject = read.Key(new(http.Request.RouteValues));
                    if (string.IsNullOrWhiteSpace(subject)) return Results.NotFound();
                    var result = await runtime.ReadSubjectAsync(context, read.Operation.Id, subject).ConfigureAwait(false);
                    return ReadResponse(result);
                }, authorizationPolicyResolver: policies(read.Endpoint)).WithMetadata(group.Declaration, read.Operation);
            }
        }, []);
    }

    internal void Add(Func<IServicePersistence, PreparedApiContribution> prepare) => state.Edit(() => { contributions.Add((_, persistence) => prepare(persistence)); return this; });
    internal void Add(Func<IServiceProcessLifetime, IServicePersistence, PreparedApiContribution> prepare) =>
        state.Edit(() => { contributions.Add(prepare); return this; });
    /// <summary>Freezes authoring and validates offline endpoint coverage without preparing native resources.</summary>
    /// <exception cref="ServiceBindingValidationException">Coverage is incomplete or inconsistent.</exception>
    public void Complete()
    {
        _ = state.Value;
        _ = Plan.Definition;
    }

    /// <summary>Freezes all contributions, resolves storage once and checks complete, unique implementation coverage.</summary>
    /// <param name="services">Host services owning optional logging subscriptions.</param>
    /// <param name="persistence">Native storage resolution; resources remain caller-owned.</param>
    /// <param name="durableProvider">Optional native durable provider for explicit preparation before host construction.</param>
    /// <returns>A prepared HTTP model. Mapping performs no storage resolution.</returns>
    /// <exception cref="ServiceBindingValidationException">Contract coverage or implementation ownership is invalid.</exception>
    public ServiceApiBindings Build(IServiceCollection services, IServicePersistence persistence, IDurableServiceProcessProvider? durableProvider = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (RequiresDurableProvider && durableProvider is null)
            throw ServiceImplementationPlan.Error("services.binding.durableProviderMissing", "Supply a durable process provider before preparing this API.");
        Register(services);
        return Build(new ServiceCollectionProcessLifetime(services, durableProvider), persistence);
    }

    internal ServiceApiBindings Build(IServiceProcessLifetime lifetime, IServicePersistence persistence)
    {
        ArgumentNullException.ThrowIfNull(persistence);
        _ = state.Value;
        lock (buildGate)
        {
            if (built is not null)
            {
                if (!ReferenceEquals(builtPersistence, persistence))
                    throw ServiceImplementationPlan.Error("services.api.hostMismatch", "API bindings are already prepared for another persistence runtime.");
                return built;
            }
            var definition = Plan.Definition;
            var prepared = contributions.Select(prepare => prepare(lifetime, persistence)).ToArray();
            foreach (var process in prepared.SelectMany(item => item.LoggedProcesses)) lifetime.Log(process);
            builtPersistence = persistence;
            return built = new(definition, prepared);
        }
    }
}

internal sealed record PreparedApiContribution(IReadOnlyList<ApiEndpoint> Endpoints,
    Action<IEndpointRouteBuilder> Map, IReadOnlyList<HostedServiceProcess> LoggedProcesses);

/// <summary>Typed implementation contribution to one separately owned API contract.</summary>
/// <typeparam name="TApi">Endpoint catalog type.</typeparam>
public sealed class ServiceApiImplementation<TApi>
{
    readonly ServiceApiBindingsBuilder model;
    readonly TApi api;
    readonly ApiDefinition definition;
    internal ServiceApiImplementation(ServiceApiBindingsBuilder model, TApi api, ApiDefinition definition)
    { this.model = model; this.api = api; this.definition = definition; }

    TEndpoint Select<TEndpoint>(Func<TApi, TEndpoint> select) where TEndpoint : ApiEndpoint
    {
        ArgumentNullException.ThrowIfNull(select);
        var endpoint = select(api) ?? throw ServiceImplementationPlan.Error("services.api.foreignEndpoint", "Endpoint selector returned null.");
        if (!definition.Endpoints.Any(item => ReferenceEquals(item.Operation, endpoint.Operation)))
            throw ServiceImplementationPlan.Error("services.api.foreignEndpoint", "Select an endpoint belonging to this API instance.");
        return endpoint;
    }

    /// <summary>Binds a typed query and records its bounded storage requirement once.</summary>
    /// <typeparam name="TInput">Query input.</typeparam><typeparam name="TResult">Declared result.</typeparam>
    /// <param name="select">Typed API endpoint selector.</param><param name="query">Canonical query.</param>
    /// <param name="revision">Semantic query revision.</param><param name="maximumRows">Result row bound.</param>
    /// <param name="consistency">Required consistency across every read contributing to the result.</param>
    /// <param name="maximumBytes">Decoded-value bound.</param><param name="configure">Native input and result binding.</param>
    /// <returns>This contribution.</returns>
    public ServiceApiImplementation<TApi> Bind<TInput, TResult>(Func<TApi, ApiEndpoint<TResult>> select,
        RelationQuery<TInput, TResult?> query, ExecutionRevisionId revision, int maximumRows, long maximumBytes,
        Action<ApiQueryBinding<TInput, TResult>> configure, RelationQueryConsistency consistency)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var endpoint = Select(select);
        var reference = model.Plan.Query(query, revision, maximumRows, maximumBytes, consistency);
        model.Plan.Implement(definition, endpoint, reference);
        model.Add(persistence =>
        {
            var reader = ServiceQueryConsistencyValidation.Require(persistence.Query(query, maximumRows, maximumBytes, consistency), consistency);
            return new([endpoint], routes => configure(routes.MapApiQuery(endpoint, reader)), []);
        });
        return this;
    }

    /// <summary>Binds entity endpoints using the existing concurrency and transition pipeline.</summary>
    /// <typeparam name="TEntity">Canonical entity state.</typeparam><param name="entity">Exact domain entity.</param>
    /// <param name="partition">Trusted read partition; not authorization.</param>
    /// <param name="configure">Native response and transition policies using this API instance.</param>
    /// <returns>This contribution.</returns>
    public ServiceApiImplementation<TApi> Entity<TEntity>(DomainEntity<TEntity> entity, string partition,
        Action<TApi, TypedEntityApiBindings<TEntity>> configure) where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(entity); ArgumentNullException.ThrowIfNull(configure);
        var binding = new TypedEntityApiBindings<TEntity>(entity.Definition, partition);
        configure(api, binding);
        var observation = ValueContract.FromShape(entity.Definition.Shape);
        model.Plan.RequireRepositories([observation]);
        foreach (var endpoint in binding.BoundEndpoints) model.Plan.Implement(definition, endpoint, repository: observation);
        model.Add(persistence =>
        {
            binding.Attach(persistence.Repository(ValueContract.FromShape(entity.Definition.Shape)));
            return new(binding.BoundEndpoints.ToArray(), binding.Map, []);
        });
        return this;
    }

    /// <summary>Binds an admission/poll pair without HTTP authorization requirements to a complete native service runtime.</summary>
    /// <typeparam name="TRequest">Caller-owned command input.</typeparam><typeparam name="TResult">Terminal response view.</typeparam>
    /// <param name="select">Linked endpoints belonging to this API contribution.</param>
    /// <param name="runtime">Complete service runtime; owns admission and protected result reads.</param>
    /// <param name="bind">Pure input and retry-identity projection.</param><param name="project">Pure authorized terminal projection.</param>
    /// <returns>This contribution.</returns>
    /// <typeparam name="TReceipt">Public admission receipt.</typeparam>
    /// <exception cref="ServiceBindingValidationException">The pair requires a policy resolver or does not match the runtime.</exception>
    public ServiceApiImplementation<TApi> Bind<TRequest, TResult, TReceipt>(Func<TApi, ServiceAcceptedProcessApi<TRequest, TResult, TReceipt>> select,
        ServiceRuntime runtime,
        Func<HttpContext, TRequest, (ProcessControlCommandId Command, ProcessControlIdempotencyKey Idempotency,
            ProcessContinuationIdentity Continuation, ObservationValue Input)> bind, Func<PortableValue, TResult> project)
        where TRequest : class => Bind(select, runtime, bind, project, authorizationPolicyResolver: null);

    /// <summary>Binds a declared admission/poll pair to a complete native service runtime.</summary>
    /// <typeparam name="TRequest">Caller-owned command input.</typeparam><typeparam name="TResult">Terminal response view.</typeparam>
    /// <param name="select">Linked endpoints belonging to this API contribution.</param>
    /// <param name="runtime">Complete service runtime; owns admission and protected result reads.</param>
    /// <param name="bind">Pure input and retry-identity projection.</param><param name="project">Pure authorized terminal projection.</param>
    /// <returns>This contribution.</returns>
    /// <param name="authorizationPolicyResolver">Required for declared authorization requirements on either operation.
    /// Resolves native policy names during authoring. The host registers the named ASP.NET policies.</param>
    /// <exception cref="ServiceBindingValidationException">Endpoints are foreign, duplicated, reference a different service,
    /// or lack a policy mapping for a declared requirement.</exception>
    /// <typeparam name="TReceipt">Public admission receipt.</typeparam>
    public ServiceApiImplementation<TApi> Bind<TRequest, TResult, TReceipt>(Func<TApi, ServiceAcceptedProcessApi<TRequest, TResult, TReceipt>> select,
        ServiceRuntime runtime,
        Func<HttpContext, TRequest, (ProcessControlCommandId Command, ProcessControlIdempotencyKey Idempotency,
            ProcessContinuationIdentity Continuation, ObservationValue Input)> bind, Func<PortableValue, TResult> project,
        AspNetAuthorizationPolicyResolver? authorizationPolicyResolver)
        where TRequest : class
    {
        ArgumentNullException.ThrowIfNull(select); ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(bind); ArgumentNullException.ThrowIfNull(project);
        var pair = select(api) ?? throw ServiceImplementationPlan.Error("services.api.foreignEndpoint", "Select a linked API contract.");
        var start = Select(_ => pair.Start);
        var result = Select(_ => pair.Result);
        if (runtime.Declaration.Reference != pair.Declaration.Reference)
            throw ServiceImplementationPlan.Error("services.api.processMismatch", "The linked API and runtime require the same exact service.");
        model.Plan.Contribute(definition, () =>
        {
            model.Plan.ImplementProcess(definition, pair);
            var policies = ServiceProcessHttpAuthorization.Prepare(pair, authorizationPolicyResolver);
            model.Add(_ => new([start, result], routes => routes.MapServiceAcceptedProcess(pair, runtime, bind, project, policies), []));
        });
        return this;
    }

    /// <summary>Binds a standard typed command envelope and decodes the declared process result automatically.</summary>
    /// <typeparam name="TInput">Process input.</typeparam><typeparam name="TResult">Declared process result.</typeparam>
    /// <param name="select">Colocated API pair using the standard command envelope.</param>
    /// <param name="authority">Execution authority.</param><param name="authorization">Shared HTTP and runtime admission policy.</param>
    /// <param name="maximumExecutions">Bound on retained host instances.</param>
    /// <param name="logPrivateFailures">Opt in to scoped private operator diagnostics.</param>
    /// <param name="authorizationPolicyResolver">Optional existing native policies; otherwise scoped policies use authorization.</param>
    /// <returns>This contribution; preparation remains host-scoped.</returns>
    /// <typeparam name="TReceipt">Public admission receipt.</typeparam>
    public ServiceApiImplementation<TApi> BindHosted<TInput, TResult, TReceipt>(
        Func<TApi, ColocatedProcessApi<ServiceProcessCommand<TInput>, TInput, TResult, TReceipt>> select,
        string authority, IServiceInvocationAuthorization authorization, int maximumExecutions,
        bool logPrivateFailures = false, AspNetAuthorizationPolicyResolver? authorizationPolicyResolver = null) where TResult : notnull =>
        BindProcess(select, authority, authorization, maximumExecutions, ProcessExecutionLifetime.Host, logPrivateFailures, authorizationPolicyResolver);

    /// <summary>Binds a standard command envelope to persistent admission and linked protected result polling.</summary>
    /// <typeparam name="TInput">Process input.</typeparam><typeparam name="TResult">Process result.</typeparam>
    /// <param name="select">Colocated start/result pair owned by this API.</param>
    /// <param name="authority">Logical execution authority.</param><param name="authorization">Per-invocation authorization.</param>
    /// <param name="logPrivateFailures">Opt in to scoped operator diagnostics.</param>
    /// <param name="authorizationPolicyResolver">Optional native authorization policy mapping.</param>
    /// <returns>This contribution; the registered durable provider is admitted during host preparation.</returns>
    /// <typeparam name="TReceipt">Public admission receipt.</typeparam>
    public ServiceApiImplementation<TApi> BindDurable<TInput, TResult, TReceipt>(
        Func<TApi, ColocatedProcessApi<ServiceProcessCommand<TInput>, TInput, TResult, TReceipt>> select,
        string authority, IServiceInvocationAuthorization authorization, bool logPrivateFailures = false,
        AspNetAuthorizationPolicyResolver? authorizationPolicyResolver = null) where TResult : notnull =>
        BindProcess(select, authority, authorization, 0, ProcessExecutionLifetime.Durable, logPrivateFailures, authorizationPolicyResolver);

    ServiceApiImplementation<TApi> BindProcess<TInput, TResult, TReceipt>(
        Func<TApi, ColocatedProcessApi<ServiceProcessCommand<TInput>, TInput, TResult, TReceipt>> select,
        string authority, IServiceInvocationAuthorization authorization, int maximumExecutions, ProcessExecutionLifetime executionLifetime,
        bool logPrivateFailures, AspNetAuthorizationPolicyResolver? authorizationPolicyResolver) where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(select);
        var pair = select(api) ?? throw ServiceImplementationPlan.Error("services.api.foreignEndpoint", "Select a linked API contract.");
        var resultContract = pair.Process.Definition.Definition.Result;
        return BindProcess(_ => pair, pair.Service, pair.Process, authority, authorization, maximumExecutions, executionLifetime,
            bind: (_, command) =>
            {
                if (string.IsNullOrWhiteSpace(command.CommandId) || string.IsNullOrWhiteSpace(command.IdempotencyKey)
                    || string.IsNullOrWhiteSpace(command.InstanceId) || string.IsNullOrWhiteSpace(command.AttemptId) || command.Input is null)
                    throw new BadHttpRequestException("A process command requires retry identities and input.");
                return (new(command.CommandId), new(command.IdempotencyKey), new(new(command.InstanceId), new(command.AttemptId)),
                    ObservationValue.FromObject(command.Input));
            }, project: value =>
            {
                var decoded = Cohesive.Relations.Execution.HostedQueryValueAdapter.Decode<TResult>(value, resultContract);
                return decoded.Type == ResultType.Success ? decoded.Success!
                    : throw new InvalidOperationException("The retained process result does not match its declared result contract.");
            }, logPrivateFailures, authorizationPolicyResolver);
    }

    /// <summary>Binds a colocated process API using its retained service and generated dependency recipe.</summary>
    /// <typeparam name="TRequest">HTTP command.</typeparam><typeparam name="TInput">Process input.</typeparam>
    /// <typeparam name="TResult">Process result.</typeparam>
    /// <param name="select">Pair owned by this API.</param><param name="authority">Execution authority.</param>
    /// <param name="authorization">Per-operation authorization.</param><param name="maximumExecutions">Retained instance bound.</param>
    /// <param name="bind">Retry identities and input projection.</param><param name="project">Authorized result projection.</param>
    /// <param name="logPrivateFailures">Opt in to scoped operator diagnostics.</param>
    /// <param name="authorizationPolicyResolver">HTTP policy mapping.</param><returns>This contribution.</returns>
    /// <typeparam name="TReceipt">Public admission receipt.</typeparam>
    public ServiceApiImplementation<TApi> BindHosted<TRequest, TInput, TResult, TReceipt>(
        Func<TApi, ColocatedProcessApi<TRequest, TInput, TResult, TReceipt>> select,
        string authority, IServiceInvocationAuthorization authorization, int maximumExecutions,
        Func<HttpContext, TRequest, (ProcessControlCommandId Command, ProcessControlIdempotencyKey Idempotency,
            ProcessContinuationIdentity Continuation, ObservationValue Input)> bind, Func<PortableValue, TResult> project,
        bool logPrivateFailures = false, AspNetAuthorizationPolicyResolver? authorizationPolicyResolver = null) where TRequest : class
    {
        ArgumentNullException.ThrowIfNull(select);
        var pair = select(api) ?? throw ServiceImplementationPlan.Error("services.api.foreignEndpoint", "Select a linked API contract.");
        return BindHosted(_ => pair, pair.Service, pair.Process, authority, authorization, maximumExecutions,
            bind, project, logPrivateFailures, authorizationPolicyResolver);
    }

    /// <summary>Attaches bounded host-owned execution to a declared admission/poll pair, preparing only at Build.</summary>
    /// <typeparam name="TRequest">HTTP command.</typeparam><typeparam name="TInput">Process input.</typeparam>
    /// <typeparam name="TResult">Process and response result.</typeparam>
    /// <param name="select">Pair owned by this API.</param><param name="service">Exact service declaration.</param>
    /// <param name="process">Generated process with dependency recipes.</param><param name="authority">Execution authority.</param>
    /// <param name="authorization">Per-operation authorization.</param><param name="maximumExecutions">Bound on retained host instances.</param>
    /// <param name="bind">Caller-owned retry identity and input projection.</param><param name="project">Authorized result projection.</param>
    /// <param name="logPrivateFailures">Opt in to scoped private operator diagnostics.</param>
    /// <param name="authorizationPolicyResolver">Native HTTP policy mapping for declared authorization requirements.</param>
    /// <returns>This contribution; no worker or storage is resolved during authoring.</returns>
    /// <typeparam name="TReceipt">Public admission receipt.</typeparam>
    public ServiceApiImplementation<TApi> BindHosted<TRequest, TInput, TResult, TReceipt>(
        Func<TApi, ServiceAcceptedProcessApi<TRequest, TResult, TReceipt>> select, ServiceBuilder service,
        ProcessModel<TInput, TResult> process, string authority, IServiceInvocationAuthorization authorization, int maximumExecutions,
        Func<HttpContext, TRequest, (ProcessControlCommandId Command, ProcessControlIdempotencyKey Idempotency,
            ProcessContinuationIdentity Continuation, ObservationValue Input)> bind, Func<PortableValue, TResult> project,
        bool logPrivateFailures = false, AspNetAuthorizationPolicyResolver? authorizationPolicyResolver = null) where TRequest : class =>
        BindProcess(select, service, process, authority, authorization, maximumExecutions, ProcessExecutionLifetime.Host,
            bind, project, logPrivateFailures, authorizationPolicyResolver);

    ServiceApiImplementation<TApi> BindProcess<TRequest, TInput, TResult, TReceipt>(
        Func<TApi, ServiceAcceptedProcessApi<TRequest, TResult, TReceipt>> select, ServiceBuilder service,
        ProcessModel<TInput, TResult> process, string authority, IServiceInvocationAuthorization authorization, int maximumExecutions,
        ProcessExecutionLifetime executionLifetime,
        Func<HttpContext, TRequest, (ProcessControlCommandId Command, ProcessControlIdempotencyKey Idempotency,
            ProcessContinuationIdentity Continuation, ObservationValue Input)> bind, Func<PortableValue, TResult> project,
        bool logPrivateFailures, AspNetAuthorizationPolicyResolver? authorizationPolicyResolver) where TRequest : class
    {
        ArgumentNullException.ThrowIfNull(select); ArgumentNullException.ThrowIfNull(service); ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(authorization); ArgumentNullException.ThrowIfNull(bind); ArgumentNullException.ThrowIfNull(project);
        if (executionLifetime == ProcessExecutionLifetime.Host && maximumExecutions <= 0) throw new ArgumentOutOfRangeException(nameof(maximumExecutions));
        var pair = select(api) ?? throw ServiceImplementationPlan.Error("services.api.foreignEndpoint", "Select a linked API contract.");
        var start = Select(_ => pair.Start);
        var result = Select(_ => pair.Result);
        var declaration = service.Build();
        if (pair.Declaration.Reference != declaration.Reference
            || declaration.GetDefinition<ServiceDefinition>().Operations.Any(operation => operation switch
            {
                ServiceProcessOperation entry => entry.Process != process.Definition.Reference
                    || entry.Execution is not { Completion: ServiceProcessCompletion.Admission } || entry.Execution.Lifetime != executionLifetime,
                ServiceProcessResultOperation read => read.Process != process.Definition.Reference,
                _ => true
            }))
            throw ServiceImplementationPlan.Error("services.api.processMismatch", "Process binding requires exact references and the declared admission lifetime.");
        model.Plan.Contribute(definition, () =>
        {
            if (executionLifetime == ProcessExecutionLifetime.Durable) model.RequireDurableProvider();
            model.Plan.RequireRepositories(service.Dependencies.RepositoryRequirements(process.Definition.Definition));
            model.Plan.RequireQueries(service.Dependencies);
            model.Plan.ImplementProcess(definition, pair);
            var policies = authorizationPolicyResolver is null ? null
                : ServiceProcessHttpAuthorization.Prepare(pair, authorizationPolicyResolver);
            if (authorizationPolicyResolver is null)
                model.ConfigureServices(services => policies = services.AddAcceptedProcessAuthorization(pair, authorization));
            model.Add((lifetime, persistence) =>
            {
                var prepared = service.PrepareProcess(process.Definition, persistence.Repository, persistence: persistence);
                if (logPrivateFailures) lifetime.Log(prepared);
                var runtime = executionLifetime == ProcessExecutionLifetime.Host
                    ? lifetime.Worker(prepared, maximumExecutions).Bind(declaration, authority, authorization)
                    : lifetime.Durable(prepared, declaration, authority, authorization);
                return new([start, result], routes => routes.MapServiceAcceptedProcess(pair, runtime, bind, project, policies), []);
            });
        });
        return this;
    }

    /// <summary>Binds an API projection to an exact ephemeral service process and its generated dependencies.</summary>
    /// <typeparam name="TInput">Process input.</typeparam><typeparam name="TResult">Process output.</typeparam>
    /// <param name="select">Endpoint projected from this service operation.</param><param name="service">Separate service declaration.</param>
    /// <param name="process">Generated process definition.</param><param name="authority">Execution authority.</param>
    /// <param name="authorization">Invocation authorization.</param>
    /// <param name="logPrivateFailures">Explicit opt-in to protected host logging of native failure details.</param>
    /// <returns>This contribution.</returns>
    public ServiceApiImplementation<TApi> Bind<TInput, TResult>(Func<TApi, ServiceProcessEndpoint<TInput, TResult>> select, ServiceBuilder service,
        ProcessModel<TInput, TResult> process, string authority, IServiceInvocationAuthorization authorization,
        bool logPrivateFailures = false)
    {
        ArgumentNullException.ThrowIfNull(service); ArgumentNullException.ThrowIfNull(process);
        var endpoint = Select(select);
        var declaration = service.Build();
        var reference = declaration.Reference;
        if (endpoint.Service != reference || endpoint.Process != process.Definition.Reference)
            throw ServiceImplementationPlan.Error("services.api.processMismatch", "Endpoint must project this exact service and process authority.");
        var operations = declaration.GetDefinition<ServiceDefinition>().Operations;
        if (operations.Length != 1 || operations[0].Id != endpoint.OperationId)
            throw ServiceImplementationPlan.Error("services.api.operationMismatch", "This finite host requires the endpoint's single declared service operation.");
        var http = endpoint.Operation.Http ?? throw ServiceImplementationPlan.Error("services.api.httpMissing", "Process endpoint requires HTTP binding.");
        model.Plan.RequireRepositories(service.Dependencies.RepositoryRequirements(process.Definition.Definition));
        model.Plan.RequireQueries(service.Dependencies);
        model.Plan.ImplementProcess(definition, endpoint, declaration);
        model.Add(persistence =>
        {
            var hosted = service.Bind(process.Definition, persistence).Build(authority, authorization);
            if (hosted.OperationId != endpoint.OperationId)
                throw ServiceImplementationPlan.Error("services.api.operationMismatch", "The endpoint and hosted service select different operations.");
            return new([endpoint], routes => routes.MapServiceEphemeralProcess(hosted, http,
                scopePolicies: endpoint.Operation.ScopePolicies), logPrivateFailures ? [hosted] : []);
        });
        return this;
    }
}
