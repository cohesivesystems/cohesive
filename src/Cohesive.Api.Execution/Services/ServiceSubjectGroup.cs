using System.Collections.Immutable;
using System.Linq.Expressions;
using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Processes.Authoring;
using Cohesive.Storage;
using Cohesive.Relations.Authoring;
using Cohesive.Transitions.Authoring;

namespace Cohesive.Api.Execution.Services;

/// <summary>Required route values for a subject. Identity and scope never come from this collection.</summary>
public readonly struct SubjectRouteValues(IReadOnlyDictionary<string, object?> values)
{
    /// <summary>Return the required route segment as text.</summary>
    public string this[string name] => values.TryGetValue(name, out var value) && value?.ToString() is { Length: > 0 } text
        ? text : throw new ArgumentException($"Missing route value '{name}'.", nameof(name));
}

/// <summary>Actor-bound Process inputs carry their verified user in the required logical field Actor.</summary>
public interface IActorCommand
{
    /// <summary>Authenticated principal identifier. Also checked on direct service invocation.</summary>
    string Actor { get; }
}

/// <summary>Authors an atomic command family and separately authorized entity reads on a fresh service.</summary>
/// <remarks>Post, Get and GetMany return new builders. A shared prefix can be extended and built independently.</remarks>
public sealed class ServiceSubjectBuilder<T> where T : struct, Enum
{
    readonly ServiceBuilder service;
    readonly ApiAuthorizationRequirement write;
    readonly ApiAuthorizationRequirement? read;
    readonly IdentityServiceInvocationAuthorization? access;
    readonly IInputValidator? inputs;
    readonly TimeSpan timeout;
    readonly SubjectConflict? conflict;
    readonly ImmutableDictionary<T, ApiResultKind> rules;
    readonly ImmutableArray<Func<ExecutionDefinitionDocument, ServiceSubjectApi<T>>> commands = [];
    readonly ImmutableArray<Func<ExecutionDefinitionDocument, ServiceSubjectRead>> reads = [];

    readonly ImmutableArray<Func<ExecutionDefinitionDocument, ServiceCollectionRead>> collections = [];

    internal ServiceSubjectBuilder(ServiceBuilder service, ApiAuthorizationRequirement write,
        TimeSpan timeout, Action<SubjectOutcomes<T>> respond, ApiAuthorizationRequirement? read,
        IdentityServiceInvocationAuthorization? access, IInputValidator? inputs)
    {
        this.read = read;
        this.access = access;
        this.inputs = inputs;
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        this.write = write ?? throw new ArgumentNullException(nameof(write));
        this.timeout = timeout;
        ArgumentNullException.ThrowIfNull(respond);
        var outcomes = new SubjectOutcomes<T>();
        respond(outcomes);
        conflict = outcomes.ConflictBody;
        rules = outcomes.Rules.ToImmutableDictionary();
    }

    ServiceSubjectBuilder(ServiceSubjectBuilder<T> previous, ServiceBuilder service,
        ImmutableArray<Func<ExecutionDefinitionDocument, ServiceSubjectApi<T>>> commands,
        ImmutableArray<Func<ExecutionDefinitionDocument, ServiceSubjectRead>> reads,
        ImmutableArray<Func<ExecutionDefinitionDocument, ServiceCollectionRead>>? collections = null)
    {
        this.service = service;
        write = previous.write;
        read = previous.read;
        access = previous.access;
        inputs = previous.inputs;
        timeout = previous.timeout;
        conflict = previous.conflict;
        rules = previous.rules;
        this.commands = commands;
        this.reads = reads;
        this.collections = collections ?? previous.collections;
    }

    /// <summary>Use a required route subject as the input to one independent command transaction.</summary>
    public ServiceSubjectBuilder<T> Post(string id, string route, ProcessModel<string, T> process, string subject = "id",
        ApiAuthorizationRequirement? write = null)
    {
        return AddPost<string, string>(id, route, process, subject, null, write, null);
    }

    /// <summary>Run a subject command and read a typed view only for outcomes mapped with Ok.</summary>
    /// <remarks>The callback receives the admitted context and route subject after commit. The write
    /// grant must cover this view. Scope any additional reads to the admitted subject.</remarks>
    /// <typeparam name="TView">Typed public representation.</typeparam>
    /// <param name="id">Service-local operation identity.</param>
    /// <param name="route">POST route with a required string subject.</param>
    /// <param name="process">Atomic process consuming the route subject.</param>
    /// <param name="project">Read the authorized view after successful commit, including declared replays.</param>
    /// <param name="subject">Required route parameter name, defaulting to id.</param>
    /// <param name="write">Optional replacement for the inherited command grant.</param>
    /// <returns>A new builder retaining the group defaults and the added command.</returns>
    /// <exception cref="ArgumentNullException">Process or view reader is null.</exception>
    public ServiceSubjectBuilder<T> Post<TView>(string id, string route, ProcessModel<string, T> process,
        Func<OperationContext, string, Task<SubjectResult<TView>>> project, string subject = "id",
        ApiAuthorizationRequirement? write = null) where TView : notnull =>
        AddPost<string, string>(id, route, process, subject, null, write, null, SubjectProjection.Create(project));

    /// <summary>Combine the required route subject with a decoded JSON body for one command transaction.</summary>
    /// <remarks>The optional typed predicate runs after the configured input contract and before projection.
    /// A rejected body cannot invoke the projection or Process. Predicates belong to the HTTP adapter.</remarks>
    public ServiceSubjectBuilder<T> Post<TBody, TInput>(string id, string route, ProcessModel<TInput, T> process,
        Func<string, TBody, TInput> input, string subject = "id", ApiAuthorizationRequirement? write = null,
        Func<TBody, bool>? validate = null) where TBody : notnull where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(input);
        var validator = inputs?.For<TBody>();
        Func<TBody, bool>? check = validator is null ? validate :
            body => validator.Validate(body).IsValid && (validate?.Invoke(body) ?? true);
        return AddPost(id, route, process, subject, input, write, check);
    }

    sealed record EmptyCommandBody;

    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    sealed record StrictEmptyCommandBody;

    /// <summary>Build a literal-route command from the authenticated actor. Set requireEmptyObject to
    /// reject every JSON property. The body is still required and must be a JSON object.</summary>
    public ServiceSubjectBuilder<T> PostAs<TInput>(string id, string route, ProcessModel<TInput, T> process,
        Func<PrincipalRef, TInput> input, bool requireEmptyObject, ApiAuthorizationRequirement? write = null,
        ParticipantGrant? participant = null) where TInput : notnull, IActorCommand
    {
        ArgumentNullException.ThrowIfNull(input);
        return requireEmptyObject
            ? PostAs<StrictEmptyCommandBody, TInput>(id, route, process, [], (_, actor, _) => input(actor), write, participant)
            : PostAs(id, route, process, input, write, participant);
    }

    /// <summary>Bind a required JSON object on a literal route using only the authenticated actor.</summary>
    /// <typeparam name="TInput">Atomic command carrying the trusted actor.</typeparam>
    /// <param name="id">Service operation identity.</param>
    /// <param name="route">POST path without route parameters.</param>
    /// <param name="process">Atomic command to execute.</param>
    /// <param name="input">Build the command from the caller. Body fields cannot override identity.</param>
    /// <param name="write">Override the group's write requirement for this command.</param>
    /// <param name="participant">Optional participant authorization at the selected transition.</param>
    /// <returns>A new builder containing the command.</returns>
    /// <exception cref="ArgumentException">The path contains a placeholder or the atomic process or directory is missing.</exception>
    /// <exception cref="ArgumentNullException">The input projection is null.</exception>
    public ServiceSubjectBuilder<T> PostAs<TInput>(string id, string route, ProcessModel<TInput, T> process,
        Func<PrincipalRef, TInput> input, ApiAuthorizationRequirement? write = null, ParticipantGrant? participant = null)
        where TInput : notnull, IActorCommand
    {
        ArgumentNullException.ThrowIfNull(input);
        return PostAs(id, route, process, [], (_, actor) => input(actor), write, participant);
    }

    /// <summary>Accept a required JSON object but use only route values and trusted identity.
    /// Extra fields cannot supply a command value. There are no body fields to validate.</summary>
    public ServiceSubjectBuilder<T> PostAs<TInput>(string id, string route, ProcessModel<TInput, T> process,
        string[] parameters, Func<SubjectRouteValues, PrincipalRef, TInput> input,
        ApiAuthorizationRequirement? write = null, ParticipantGrant? participant = null)
        where TInput : notnull, IActorCommand
    {
        ArgumentNullException.ThrowIfNull(input);
        return PostAs<EmptyCommandBody, TInput>(id, route, process, parameters,
            (path, actor, _) => input(path, actor), write, participant);
    }

    /// <summary>Project route values and the authenticated actor into an atomic command.
    /// A participant grant applies only when the Process invokes its selected transition.</summary>
    public ServiceSubjectBuilder<T> PostAs<TBody, TInput>(string id, string route, ProcessModel<TInput, T> process,
        string[] parameters, Func<SubjectRouteValues, PrincipalRef, TBody, TInput> input,
        ApiAuthorizationRequirement? write = null, ParticipantGrant? participant = null)
        where TBody : notnull where TInput : notnull, IActorCommand
    {
        ArgumentNullException.ThrowIfNull(input);
        if (access?.Directory is null || process.Definition.Definition.AtomicIsolation is null)
            throw new ArgumentException("PostAs requires an atomic Process and a current membership directory.");
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        if (parameters.Length == 0 && route.Contains('{'))
            throw new ArgumentException("Declare the required route parameters or use a literal path.", nameof(parameters));
        var http = new HttpBinding("POST", route, parameters.Length == 0 ? [] : Parameters(parameters), new(typeof(TBody)));
        var validator = typeof(TBody) == typeof(EmptyCommandBody) || typeof(TBody) == typeof(StrictEmptyCommandBody)
            ? null : inputs?.For<TBody>();
        var next = service.Operation(id).Require(write ?? this.write).Run(process.Definition).ExecuteEphemerally(timeout);
        return new(this, next, commands.Add(document => ServiceSubjectApi<T>.Create(document, id, process,
            ServiceApiProjection.ProjectSubjectResponses<TBody, TInput, T>(document, id, process.Definition,
                http, rules, null, validator is null ? null : body => validator.Validate(body).IsValid, input, conflict: conflict), participant)), reads);
    }

    static HttpParameter[] Parameters(string[] names)
    {
        if (names.Length == 0 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ArgumentException("Declare distinct required route parameters.", nameof(names));
        return names.Select(name => new HttpParameter(name, HttpParameterSource.Route, typeof(string))).ToArray();
    }

    ServiceSubjectBuilder<T> AddPost<TBody, TInput>(string id, string route, ProcessModel<TInput, T> process,
        string subject, Func<string, TBody, TInput>? input, ApiAuthorizationRequirement? requirement,
        Func<TBody, bool>? validate, SubjectProjection? projection = null) where TBody : notnull where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(process);
        var http = new HttpBinding("POST", route, [new(subject, HttpParameterSource.Route, typeof(string))],
            body: input is null ? null : new(typeof(TBody)));
        var next = service.Operation(id).Require(requirement ?? write).Run(process.Definition).ExecuteEphemerally(timeout);
        var outcomes = rules;
        return new(this, next, commands.Add(document => ServiceSubjectApi<T>.Create(document, id, process,
            ServiceApiProjection.ProjectSubjectResponses(document, id, process.Definition, http, outcomes, input, validate, projection: projection, conflict: conflict))), reads);
    }

    ApiAuthorizationRequirement DefaultRead() => read ??
        throw new InvalidOperationException("Declare a read permission on Subjects or the individual read.");

    /// <summary>Read by route subject with the service read permission.</summary>
    public ServiceSubjectBuilder<T> Get<TEntity, TView>(string id, string route, DomainEntity<TEntity> entity,
        Func<TEntity, TView> project, string subject = "id") where TEntity : class where TView : notnull =>
        Get(id, route, entity, DefaultRead(), project, subject);

    /// <summary>Read by route subject. The projection only receives a resource after authorization.</summary>
    public ServiceSubjectBuilder<T> Get<TEntity, TView>(string id, string route, DomainEntity<TEntity> entity,
        ApiAuthorizationRequirement read, Func<TEntity, TView> project, string subject = "id")
        where TEntity : class where TView : notnull
    {
        return Get(id, route, entity, project, [subject], values => values[subject], read);
    }

    /// <summary>Read one scoped subject whose identity combines required route parameters.</summary>
    public ServiceSubjectBuilder<T> Get<TEntity, TView>(string id, string route, DomainEntity<TEntity> entity,
        Func<TEntity, TView> project, string[] parameters, Func<SubjectRouteValues, string> key,
        ApiAuthorizationRequirement? read = null) where TEntity : class where TView : notnull
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(project);
        var query = entity.PointRead();
        var http = new HttpBinding("GET", route, Parameters(parameters), body: null);
        var materializer = ObservationMaterializer.For<TEntity>(entity.Definition.StateShape).Compile();
        var next = service.ReadSubject(id, query.Reference, read ?? DefaultRead());
        return new(this, next, commands, reads.Add(document => new(document, id, http, ValueContract.FromShape(entity.Definition.Shape), typeof(TView),
            snapshot => project(materializer.Materialize(snapshot.Entity.Observation)), key)));
    }

    /// <summary>Use the group's declared ownership policy and optional read permission override.</summary>
    public ServiceSubjectBuilder<T> GetMany<TEntity, TRow>(string id, string route, DomainEntity<TEntity> entity,
        Expression<Func<TEntity, bool>> where, Expression<Func<TEntity, TRow>> select,
        ApiAuthorizationRequirement? read = null, ExecutionRevisionId? revision = null,
        int? maximumRows = null, long? maximumBytes = null) where TEntity : notnull where TRow : notnull =>
        GetMany(id, route, entity, read ?? DefaultRead(),
            access ?? throw new InvalidOperationException("Declare an ownership policy on Subjects or pass it to GetMany."),
            where, select, revision, maximumRows, maximumBytes);

    /// <summary>Expose a filtered entity list in the authorized scope with a typed projection.</summary>
    /// <remarks>Pass the identity policy used for binding. Its logical ownership field supplies the
    /// mandatory scope predicate independently of the business filter. Binding checks the resulting query
    /// against the actual policy. The same collection revision and complete-result limits apply as for
    /// an explicitly authored query.</remarks>
    public ServiceSubjectBuilder<T> GetMany<TEntity, TRow>(string id, string route, DomainEntity<TEntity> entity,
        ApiAuthorizationRequirement read, IdentityServiceInvocationAuthorization access,
        Expression<Func<TEntity, bool>> where, Expression<Func<TEntity, TRow>> select,
        ExecutionRevisionId? revision = null, int? maximumRows = null, long? maximumBytes = null)
        where TEntity : notnull where TRow : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(access);
        if (this.access is not null) this.access.RequireCompatible(access);
        ArgumentNullException.ThrowIfNull(where);
        ArgumentNullException.ThrowIfNull(select);
        var query = new QueryModelBuilder().WithInput<string>("scope")
            .Array($"{service.Id.Value}/collections/{id}", (q, scope) => q.Source(entity)
                .WhereEqual(access.OwnershipField, scope)
                .Where(where)
                .Select(select));
        return GetMany(id, route, query, read, revision, maximumRows, maximumBytes);
    }

    /// <summary>Expose a scoped, single-source row projection. Only the admitted logical scope supplies query input.</summary>
    /// <remarks>The predicate must require equality between the ownership field and the parameter. The identity
    /// grant covers the entire scope. The authorization policy is supplied at endpoint registration or
    /// runtime binding, where per-resource policies and unverifiable ownership are rejected.
    /// A complete result exceeding either limit returns a domain error (HTTP 422) without partial rows.
    /// Omitted revision and budgets independently inherit the service defaults for this operation.</remarks>
    public ServiceSubjectBuilder<T> GetMany<TRow>(string id, string route, RelationQuery<string, TRow[]> query,
        ApiAuthorizationRequirement? read = null, ExecutionRevisionId? revision = null, int? maximumRows = null, long? maximumBytes = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        read ??= DefaultRead();
        var selectedRevision = revision ?? service.QueryRevision;
        var limits = service.QueryLimits.Override(maximumRows, maximumBytes);
        if (query.InvocationParameter is not { } parameter || !query.IsDirectRowArray)
            throw new ArgumentException("A scoped collection requires a parameterized direct row array.", nameof(query));
        var next = service.Operation(id).Require(read).EvaluateQuery(query.CompilationRequest, selectedRevision, parameter);
        return new(this, next, commands, reads, collections.Add(document =>
            new ServiceCollectionRead<TRow>(document, id, route, query, limits)));
    }

    /// <summary>Freeze all routes against one immutable service revision.</summary>
    public ServiceSubjectGroup<T> Build()
    {
        if (commands.IsEmpty) throw new ArgumentException("Declare at least one subject command.");
        var declaration = service.Build();
        if (declaration.GetDefinition<ServiceDefinition>().Operations.Length != commands.Length + reads.Length + collections.Length)
            throw new ArgumentException("Start the subject group before adding individual service operations.");
        return new(declaration, access, [.. commands.Select(create => create(declaration))], [.. reads.Select(create => create(declaration))],
            [.. collections.Select(create => create(declaration))]);
    }
}

/// <summary>One canonical service and its immutable route projections.</summary>
public sealed class ServiceSubjectGroup<T> where T : struct, Enum
{
    internal ServiceSubjectGroup(ExecutionDefinitionDocument declaration, IdentityServiceInvocationAuthorization? access,
        ImmutableArray<ServiceSubjectApi<T>> commands,
        ImmutableArray<ServiceSubjectRead> reads, ImmutableArray<ServiceCollectionRead> collections) =>
        (Declaration, Access, Commands, Reads, Collections) = (declaration, access, commands, reads, collections);

    /// <summary>Immutable identity policy declared for all subject operations, when supplied.</summary>
    public IdentityServiceInvocationAuthorization? Access { get; }

    /// <summary>Resolve the binding policy and reject any substitution of declared scope semantics.</summary>
    public IServiceInvocationAuthorization ResolveAuthorization(IServiceInvocationAuthorization? authorization = null)
    {
        if (Access is null)
            return authorization ?? throw new InvalidOperationException("Declare access on Subjects or supply a binding policy.");
        if (authorization is not null) Access.RequireCompatible(authorization);
        return Access;
    }

    /// <summary>Common service identity for every operation.</summary>
    public ExecutionDefinitionDocument Declaration { get; }
    /// <summary>Each command runs in its own storage transaction.</summary>
    public ImmutableArray<ServiceSubjectApi<T>> Commands { get; }
    /// <summary>Separately protected reads outside the command transactions.</summary>
    public ImmutableArray<ServiceSubjectRead> Reads { get; }

    /// <summary>Authorized collection projections scoped independently of the command transactions.</summary>
    public ImmutableArray<ServiceCollectionRead> Collections { get; }

    /// <summary>Bind using the declared identity policy.</summary>
    public ServiceRuntime BindAtomic(IServicePersistence storage, InteractionAuthorityScope scope) =>
        BindAtomic(storage, scope, ResolveAuthorization());

    /// <summary>Resolve all dependencies and verify exact operation coverage before serving requests.</summary>
    public ServiceRuntime BindAtomic(IServicePersistence storage, InteractionAuthorityScope scope,
        IServiceInvocationAuthorization authorization)
    {
        authorization = ResolveAuthorization(authorization);
        var bindings = Commands.Select(command => (ServiceBinding)command.PrepareAtomic(storage, scope, authorization))
            .Concat(Reads.Select(read => new SubjectReadBinding(read, storage.Repository(read.Observation), scope)))
            .Concat(Collections.Select(read => read.Bind(storage, scope, authorization)));
        return new(Declaration, bindings, authorization);
    }
}

/// <summary>HTTP projection of a scoped point read with a host-owned public view.</summary>
public sealed class ServiceSubjectRead
{
    internal ServiceSubjectRead(ExecutionDefinitionDocument declaration, string id, HttpBinding http,
        ValueContract observation, Type view, Func<EntitySnapshot, object> project, Func<SubjectRouteValues, string> key)
    {
        Declaration = declaration;
        Operation = (ServiceEntityReadOperation)declaration.GetDefinition<ServiceDefinition>().Operations.Single(o => o.Id == id);
        Observation = observation;
        Project = project;
        Key = key;
        Endpoint = new(new ApiOperation(id, ApiOperationKind.Query, typeof(string), view,
            id: new(ServiceApiProjection.OperationIdentity(declaration.Reference, id)),
            authorizationRequirements: Operation.AuthorizationRequirements,
            results: [new(ApiResultKind.Success, view, isPrimary: true),
                new(ApiResultKind.NotFound, typeof(void)), new(ApiResultKind.Forbidden, typeof(void))]).WithHttp(http));
    }

    /// <summary>Project the route to a repository identity before the authorized read.</summary>
    public Func<SubjectRouteValues, string> Key { get; }
    internal Func<EntitySnapshot, object> Project { get; }
    /// <summary>Exact service revision.</summary>
    public ExecutionDefinitionDocument Declaration { get; }
    /// <summary>Point read and authorization requirements.</summary>
    public ServiceEntityReadOperation Operation { get; }
    /// <summary>Repository requirement derived from the entity.</summary>
    public ValueContract Observation { get; }
    /// <summary>Public response type and route.</summary>
    public ApiEndpoint Endpoint { get; }
}

sealed class SubjectReadBinding(ServiceSubjectRead read, IEntityRepository repository, InteractionAuthorityScope scope)
    : ServiceBinding(read.Operation.Id)
{
    internal ServiceSubjectRead Read => read;
    internal IEntityRepository Repository => repository;
    internal string? Tenant => scope.Tenant;

    internal override void Validate(ServiceOperation operation)
    {
        if (operation != read.Operation || ValueContract.FromShape(repository.EntityDefinition.Shape) != read.Observation
            || scope.Tenant is null)
            throw ServiceBindingValidationException.Error("services.binding.subjectReadMismatch",
                "A subject read requires the declared repository, operation and a tenant.", "/bindings/read");
    }
}

public sealed partial class ServiceRuntime
{
    /// <summary>Authorize the operation, load only the admitted partition, then authorize the row before projection.</summary>
    /// <remarks>Grant and scope denials return Forbidden. Missing and inaccessible resources both return NotFound.</remarks>
    public async Task<(ApiResultKind Kind, object? Value)> ReadSubjectAsync(OperationContext context, string operationId, string subject)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        context.ThrowIfCancellationRequested();
        if (!operations.TryGetValue(operationId, out var linked) || linked.Binding is not SubjectReadBinding binding)
            throw new ArgumentException("Expected a subject read operation.", nameof(operationId));
        var scope = await AdmitReadAsync(context, linked.Operation, binding.Tenant).ConfigureAwait(false);
        if (scope is null)
            return (ApiResultKind.Forbidden, null);
        var options = EntityReadOptions.Full.WithPartitionKey(scope.Scope.ResolvePartitionKey());
        var snapshot = await binding.Repository.TryGet(context, subject, options).ConfigureAwait(false);
        if (!await StillAdmittedAsync(context, linked.Operation, scope).ConfigureAwait(false))
            return (ApiResultKind.Forbidden, null);
        if (snapshot is null) return (ApiResultKind.NotFound, null);
        ValidateTransitionSnapshot(binding.Repository, snapshot, subject, options.PartitionKey);
        // An admitted caller must not learn whether an inaccessible subject exists.
        if (scope.Revision is not null && authorization is IdentityServiceInvocationAuthorization policy
            ? !policy.Owns(snapshot, scope.Scope.Id)
            : !await authorization.AuthorizeResourceAsync(context, linked.Operation, snapshot).ConfigureAwait(false))
            return (ApiResultKind.NotFound, null);
        return (ApiResultKind.Success, binding.Read.Project(snapshot) ?? throw new InvalidOperationException("The read projection returned null."));
    }
}
