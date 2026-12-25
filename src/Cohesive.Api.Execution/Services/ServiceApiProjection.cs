using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.IR;
using Cohesive.Identity;

namespace Cohesive.Api.Execution.Services;

/// <summary>Projects portable service declarations without constructing execution or repository bindings.</summary>
public static class ServiceApiProjection
{
    /// <summary>Derives a result endpoint's identity, authorization and outcome contracts from its service document.</summary>
    /// <remarks>The response view belongs to the medium. Exact Process/Transition/entity binding validation still
    /// occurs when constructing the runtime. This projection resolves no dispatcher, plan or repository.
    /// Scope policies attach host-owned scope selection at the medium boundary; they do not replace service authorization.</remarks>
    /// <exception cref="ArgumentException">The document, operation family or HTTP body is invalid.</exception>
    public static ApiEndpoint ProjectCommittedEntityResult<TResponse>(ExecutionDefinitionDocument declaration,
        string operationId, HttpBinding? http = null, IReadOnlyList<ApiScopePolicy>? scopePolicies = null)
        => ProjectDeclaredResult<TResponse, ServiceProcessEntityResultOperation>(declaration, operationId, http, scopePolicies);

    /// <summary>Projects independently authorized terminal-value reads without resolving execution infrastructure.</summary>
    /// <remarks>The medium supplies its response view. Runtime reads still validate the retained value against
    /// the exact Process result contract. Scope-selection metadata does not grant access.</remarks>
    /// <exception cref="ArgumentException">The declaration, selected operation, or HTTP body is invalid.</exception>
    public static ApiEndpoint ProjectProcessResult<TResponse>(ExecutionDefinitionDocument declaration,
        string operationId, HttpBinding? http = null, IReadOnlyList<ApiScopePolicy>? scopePolicies = null)
        => ProjectDeclaredResult<TResponse, ServiceProcessResultOperation>(declaration, operationId, http, scopePolicies);

    /// <summary>Projects native Process entry/control contracts directly from a portable service declaration.</summary>
    /// <remarks>Runtime construction is deferred. The exact native request and result contracts remain authoritative;
    /// supplied scope policies attach host scope selection without granting authorization.</remarks>
    /// <exception cref="ArgumentException">The operation family or native request/body contract is invalid.</exception>
    public static ApiEndpoint ProjectProcess<TRequest>(ExecutionDefinitionDocument declaration, string operationId,
        HttpBinding? http = null, IReadOnlyList<ApiScopePolicy>? scopePolicies = null) where TRequest : class
    {
        var declared = GetOperation(declaration, operationId);
        if (declared is ServiceProcessOperation process) ServiceProcessBinding.ValidateExecution(process);
        var native = declared switch
        {
            ServiceProcessOperation => ServiceRuntime.NativeProcessOperation(ProcessStartWireNames.Start),
            ServiceProcessControlOperation control => ServiceRuntime.NativeLifecycleOperation(control.Action),
            _ => throw new ArgumentException("The operation is not a Process entry or lifecycle control.", nameof(operationId))
        };
        if (native.RequestType != typeof(TRequest) || http?.Body is { } body && body.BodyType != native.RequestType)
            throw new ArgumentException("The request and HTTP body must exactly project the native Process command contract.");
        return CreateProcess(declaration, declared, native, typeof(TRequest), http, scopePolicies);
    }

    /// <summary>Attaches a typed medium request to a declared Process start while retaining native admission outcomes.</summary>
    /// <remarks>The medium projects caller-owned retry identities and domain input. The runtime validates that input
    /// against the exact Process contract and derives trusted authority; this request type is not a new Process contract.</remarks>
    /// <exception cref="ArgumentException">The operation is not a start or the HTTP body differs from the request type.</exception>
    public static ApiEndpoint ProjectProcessInput<TRequest>(ExecutionDefinitionDocument declaration, string operationId,
        HttpBinding? http = null, IReadOnlyList<ApiScopePolicy>? scopePolicies = null) where TRequest : class
    {
        var declared = GetOperation(declaration, operationId);
        if (declared is not ServiceProcessOperation process)
            throw new ArgumentException("Domain input projection requires a declared Process start.", nameof(operationId));
        ServiceProcessBinding.ValidateExecution(process);
        if (http?.Body is { } body && body.BodyType != typeof(TRequest))
            throw new ArgumentException("The HTTP body must match the medium request type.", nameof(http));
        return CreateProcess(declaration, declared, ServiceRuntime.NativeProcessOperation(ProcessStartWireNames.Start),
            typeof(TRequest), http, scopePolicies);
    }

    /// <summary>Projects an HTTP command that starts a Process and offers a bounded committed-entity response.</summary>
    /// <remarks>This is a medium composition of two independently authorized operations, not a new workflow.
    /// The start and result must reference the same exact Process. Start authorization remains endpoint admission;
    /// the result operation must authorize disclosure separately when invoked. The pending response belongs to
    /// the medium and must preserve the admitted execution identity for later result retrieval.
    /// This projection alone performs no start, wait, result read or infrastructure resolution.</remarks>
    /// <exception cref="ArgumentException">Operation families, exact Process references or request body disagree.</exception>
    public static ApiEndpoint ProjectProcessEntityCommand<TRequest, TResponse, TPending>(
        ExecutionDefinitionDocument declaration, string startOperationId, string resultOperationId,
        HttpBinding? http = null, IReadOnlyList<ApiScopePolicy>? scopePolicies = null) where TRequest : class
    {
        var start = ProjectProcessInput<TRequest>(declaration, startOperationId, http, scopePolicies);
        if (GetOperation(declaration, resultOperationId) is not ServiceProcessEntityResultOperation result)
            throw new ArgumentException("The response operation must read a committed entity.", nameof(resultOperationId));
        var entry = (ServiceProcessOperation)GetOperation(declaration, startOperationId);
        if (entry.Execution is not null)
            throw new ArgumentException("An explicit admission-only operation cannot be projected as terminal entity completion.", nameof(startOperationId));
        if (entry.Process != result.Process)
            throw new ArgumentException("Start and result must reference the same exact Process definition, revision and fingerprint.",
                nameof(resultOperationId));
        var response = ProjectCommittedEntityResult<TResponse>(declaration, resultOperationId);
        var operation = new ApiOperation(startOperationId, ApiOperationKind.Command, typeof(TRequest), typeof(TResponse),
            id: start.Operation.Id, authorizationRequirements: entry.AuthorizationRequirements,
            scopePolicies: scopePolicies,
            results: response.Operation.Results.Select(item => item.Kind == ApiResultKind.Accepted
                ? new ApiResultDefinition(ApiResultKind.Accepted, typeof(TPending)) : item).ToArray());
        if (http is not null) operation = operation.WithHttp(http);
        return new ApiDefinition([operation]).Endpoints[0];
    }

    static ApiEndpoint CreateProcess(ExecutionDefinitionDocument declaration, ServiceOperation declared, ApiOperation native,
        Type requestType, HttpBinding? http, IReadOnlyList<ApiScopePolicy>? scopePolicies)
    {
        var operationId = declared.Id;
        var reference = declaration.Reference;
        var nativeResults = declared is ServiceProcessOperation { Execution.Completion: ServiceProcessCompletion.Admission }
            ? native.Results.Select(result => result.Kind == ApiResultKind.Success
                ? new ApiResultDefinition(ApiResultKind.Accepted, result.BodyType, result.IsPrimary,
                    description: "The Process was admitted to its declared execution lifetime; terminal completion is not promised.")
                : result).ToArray()
            : native.Results;
        var results = nativeResults.ToList();
        if (!results.Any(result => result.Kind == ApiResultKind.ValidationFailed && result.BodyType == typeof(ExecutionApiProblem)))
            results.Add(new(ApiResultKind.ValidationFailed, typeof(ExecutionApiProblem), id: "admissionValidationFailed"));
        var operation = new ApiOperation(operationId, native.Kind, requestType, native.ResponseType,
            id: new(OperationIdentity(reference, operationId)),
            summary: native.Summary, description: native.Description, tags: native.Tags,
            results: results,
            scopePolicies: scopePolicies ?? native.ScopePolicies,
            authorizationRequirements: declared.AuthorizationRequirements,
            semanticReferences: native.SemanticReferences);
        if (http is not null) operation = operation.WithHttp(http);
        return new ApiDefinition([operation]).Endpoints[0];
    }

    /// <summary>Projects a declared query with typed medium input/output and independent admission failures.</summary>
    /// <remarks>The native query owns parameters, output demand and evaluation diagnostics. The response projection
    /// receives the complete outcome, including failed evaluations. Scope selection does not grant access.</remarks>
    public static ApiEndpoint ProjectQuery<TRequest, TResponse>(ExecutionDefinitionDocument declaration, string operationId,
        HttpBinding? http = null, IReadOnlyList<ApiScopePolicy>? scopePolicies = null) where TRequest : class
    {
        if (GetOperation(declaration, operationId) is not ServiceQueryOperation query)
            throw new ArgumentException("The operation is not a declared query.", nameof(operationId));
        if (http?.Body is { } body && body.BodyType != typeof(TRequest))
            throw new ArgumentException("The HTTP body must match the medium request type.", nameof(http));
        var reference = declaration.Reference;
        var operation = new ApiOperation(operationId, ApiOperationKind.Query, typeof(TRequest), typeof(TResponse),
            id: new(OperationIdentity(reference, operationId)), scopePolicies: scopePolicies,
            authorizationRequirements: query.AuthorizationRequirements,
            results: [new(ApiResultKind.Success, typeof(TResponse), isPrimary: true),
                new(ApiResultKind.ValidationFailed, typeof(TResponse), id: "queryEvaluationFailed"),
                new(ApiResultKind.ValidationFailed, typeof(ApiValidationProblem), id: "admissionValidationFailed"),
                new(ApiResultKind.Forbidden, typeof(ApiProblem))]);
        if (http is not null) operation = operation.WithHttp(http);
        return new ApiDefinition([operation]).Endpoints[0];
    }

    /// <summary>Projects terminal ephemeral invocation from the exact typed Process contracts without resolving a runtime.</summary>
    /// <exception cref="ArgumentException">The definition, policy or body contract does not match.</exception>
    public static ServiceProcessEndpoint<TInput, TOutput> ProjectEphemeralProcess<TInput, TOutput>(ExecutionDefinitionDocument declaration,
        string operationId, Cohesive.Processes.Authoring.Process<TInput, TOutput> process, HttpBinding? http = null,
        IReadOnlyList<ApiScopePolicy>? scopePolicies = null)
    {
        return ProjectEphemeralProcess<TInput, TOutput, TInput, TOutput>(declaration, operationId, process, http, scopePolicies);
    }

    /// <summary>Projects an ephemeral Process with independent medium request and response contracts.</summary>
    /// <remarks>The Process remains the execution authority. The adapter must supply pure mappings between
    /// the medium contracts and the exact Process input and public output; these mappings cannot orchestrate work.</remarks>
    /// <param name="declaration">Canonical service declaration.</param>
    /// <param name="operationId">Declared ephemeral terminal operation.</param>
    /// <param name="process">Exact typed Process referenced by the operation.</param>
    /// <param name="http">Optional HTTP binding whose body must match the medium request.</param>
    /// <param name="scopePolicies">Optional medium scope policies.</param>
    /// <returns>The endpoint derived from the declared operation and medium contracts.</returns>
    /// <exception cref="ArgumentException">The operation, Process, or HTTP body is incompatible.</exception>
    /// <exception cref="ServiceBindingValidationException">The declaration or Process is invalid.</exception>
    public static ServiceProcessEndpoint<TRequest, TResponse> ProjectEphemeralProcess<TRequest, TResponse, TInput, TOutput>(
        ExecutionDefinitionDocument declaration, string operationId,
        Cohesive.Processes.Authoring.Process<TInput, TOutput> process, HttpBinding? http = null,
        IReadOnlyList<ApiScopePolicy>? scopePolicies = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!process.IsValid) throw new ServiceBindingValidationException(process.Validation);
        if (GetOperation(declaration, operationId) is not ServiceProcessOperation operation
            || operation.Process != process.Reference
            || operation.Execution is not { Lifetime: ProcessExecutionLifetime.Ephemeral, Completion: ServiceProcessCompletion.Terminal })
            throw new ArgumentException("Terminal projection requires the exact ephemeral Process declaration.", nameof(operationId));
        if (http?.Body is { } body && body.BodyType != typeof(TRequest))
            throw new ArgumentException("HTTP input must match the medium request contract.", nameof(http));
        var projected = new ApiOperation(operation.Id, ApiOperationKind.Command, typeof(TRequest), typeof(TResponse),
            id: new(OperationIdentity(declaration.Reference, operationId)),
            authorizationRequirements: operation.AuthorizationRequirements, scopePolicies: scopePolicies,
            results: [new(ApiResultKind.Success, typeof(TResponse), isPrimary: true),
                new(ApiResultKind.Forbidden, typeof(ApiProblem)),
                new(ApiResultKind.NotFound, typeof(ApiProblem)),
                new(ApiResultKind.Conflict, typeof(ApiProblem)),
                new(ApiResultKind.PreconditionFailed, typeof(ApiProblem)),
                new(ApiResultKind.ValidationFailed, typeof(ApiValidationProblem)),
                new(ApiResultKind.DomainError, typeof(ApiProblem)),
                new(ApiResultKind.InfrastructureError, typeof(ApiProblem))]);
        if (http is not null) projected = projected.WithHttp(http);
        return new ServiceProcessEndpoint<TRequest, TResponse>(projected, declaration, process.Reference, operationId);
    }

    /// <summary>Declare empty HTTP alternatives from every terminal enum value of a subject command.</summary>
    /// <remarks>The semantic result kinds supply both the route metadata and the runtime status table.
    /// Mixed maps require statically identifiable returns. A typed 200 can share an operation with an empty 202.
    /// This does not start a durable worker. Accepted means the application recorded the request.</remarks>
    public static SubjectProcessResponses<TOutcome> ProjectSubjectResponses<TOutcome>(
        ExecutionDefinitionDocument declaration, string operationId,
        Cohesive.Processes.Authoring.Process<string, TOutcome> process, HttpBinding http,
        IReadOnlyDictionary<TOutcome, ApiResultKind> outcomes) where TOutcome : struct, Enum =>
        ProjectSubjectResponses<string, string, TOutcome>(declaration, operationId, process, http, outcomes, null);

    internal static SubjectProcessResponses<TOutcome> ProjectSubjectResponses<TBody, TInput, TOutcome>(
        ExecutionDefinitionDocument declaration, string operationId,
        Cohesive.Processes.Authoring.Process<TInput, TOutcome> process, HttpBinding http,
        IReadOnlyDictionary<TOutcome, ApiResultKind> outcomes, Func<string, TBody, TInput>? input,
        Func<TBody, bool>? validate = null,
        Func<SubjectRouteValues, PrincipalRef, TBody, TInput>? asActor = null,
        SubjectProjection? projection = null, SubjectConflict? conflict = null)
        where TOutcome : struct, Enum where TBody : notnull where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(outcomes);
        if ((http.Body is null) != (input is null && asActor is null) || http.Query is not null || http.Method != "POST"
            || (asActor is null && http.Parameters.Count != 1)
            || http.Parameters.Any(p => p.Source != HttpParameterSource.Route || p.IsOptional || p.Type != typeof(string)))
            throw new ArgumentException("Expected a subject POST with a matching body projection.", nameof(http));
        var original = ProjectEphemeralProcess<TBody, TOutcome, TInput, TOutcome>(
            declaration, operationId, process, http).Operation;
        if (GetOperation(declaration, operationId) is ServiceProcessOperation { ResultClassifier: not null })
            throw new ArgumentException("The enum mapping must be the only classifier for this operation.", nameof(operationId));
        var frozen = new Dictionary<TOutcome, ApiResultKind>(outcomes);
        if (!Enum.GetValues<TOutcome>().ToHashSet().SetEquals(frozen.Keys))
            throw new Prelude.PreparationArgumentException("services.outcomeCoverage",
                $"Operation '{operationId}' must map every {typeof(TOutcome).Name} value and no others. " +
                $"Missing [{string.Join(", ", Enum.GetValues<TOutcome>().Except(frozen.Keys))}], " +
                $"undefined [{string.Join(", ", frozen.Keys.Except(Enum.GetValues<TOutcome>()))}].", nameof(outcomes));
        var kinds = frozen.Values.Distinct().Order().ToArray();
        if (kinds.Any(k => k is not (ApiResultKind.Success or ApiResultKind.Accepted or ApiResultKind.NoContent or
            ApiResultKind.NotFound or ApiResultKind.Forbidden or ApiResultKind.Conflict or ApiResultKind.PreconditionFailed)))
            throw new Prelude.PreparationArgumentException("services.unsupportedSubjectOutcome",
                $"Operation '{operationId}' maps [{string.Join(", ", kinds)}]. Use Ok, Accepted or NoContent with " +
                "NotFound, Forbidden, Conflict or PreconditionFailed.", nameof(outcomes));
        var successes = SelectSubjectSuccesses(operationId, process.Definition, frozen);
        kinds = kinds.Where(k => !IsSubjectSuccess(k) || successes.Contains(k)).ToArray();
        // A typed view owns the response type even when a different branch just acknowledges work.
        var primary = successes.Contains(ApiResultKind.Success) ? ApiResultKind.Success : successes.Single();

        if ((primary == ApiResultKind.Success) != (projection is not null))
            throw new Prelude.PreparationArgumentException("services.subjectProjection",
                $"Operation '{operationId}' requires both an Ok outcome and a typed post-commit view, or neither.", nameof(projection));
        if (projection is not null && Enum.GetNames<TOutcome>().Length != frozen.Count)
            throw new Prelude.PreparationArgumentException("services.outcomeCoverage",
                $"Operation '{operationId}' needs distinct enum values for projected outcomes.", nameof(outcomes));
        if (projection is not null)
            kinds = [.. kinds.Union([ApiResultKind.NotFound, ApiResultKind.Conflict]).Order()];

        var responses = kinds.Select(kind =>
        {
            var type = kind switch
            {
                ApiResultKind.Success => projection!.View,
                ApiResultKind.Conflict when conflict is not null => typeof(SubjectConflict),
                _ => typeof(void)
            };
            return new ApiResultDefinition(kind, type, isPrimary: kind == primary,
                http: new(ApiHttpResultConventions.DefaultStatusCode(kind, type), type == typeof(void) ? null : "application/json"));
        }).ToArray();
        var problems = original.Results.Where(r => !kinds.Contains(r.Kind)).Where(r => r.Kind is ApiResultKind.Forbidden or ApiResultKind.ValidationFailed
            or ApiResultKind.DomainError or ApiResultKind.InfrastructureError);
        var operation = new ApiOperation(original.Name, original.Kind, original.RequestType, projection?.View ?? typeof(void),
            http, original.Id, authorizationRequirements: original.AuthorizationRequirements,
            results: [.. responses, .. problems]);
        var alternatives = responses.ToDictionary(r => r.Kind);
        return new(new ApiEndpoint(operation), frozen.Where(pair => alternatives.ContainsKey(pair.Value))
            .ToDictionary(pair => pair.Key, pair => alternatives[pair.Value]),
            input is null ? static (id, _) => id : (id, body) => input(id, (TBody)body!),
            validate is null ? null : body => body is TBody typed && validate(typed),
            asActor is null ? null : (route, actor, body) => asActor(route, actor, (TBody)body!), projection, conflict);
    }

    static bool IsSubjectSuccess(ApiResultKind kind) => kind is ApiResultKind.Success or ApiResultKind.Accepted or ApiResultKind.NoContent;

    // The group maps the whole enum. Each route still needs one primary result. Only specialize
    // mixed success tables and retain refusals, which may also be issued by service authorization.
    static HashSet<ApiResultKind> SelectSubjectSuccesses<T>(string operationId, ProcessDefinition process,
        IReadOnlyDictionary<T, ApiResultKind> outcomes) where T : struct, Enum
    {
        var mapped = outcomes.Values.Where(IsSubjectSuccess).ToHashSet();
        if (mapped.Count == 1) return mapped;
        if (mapped.Count == 0) throw Conflict("No success mapping was declared.");

        var declared = outcomes.ToDictionary(pair => ObservationValue.FromObject(pair.Key), pair => pair.Value);
        var successes = new HashSet<ApiResultKind>();
        foreach (var terminal in process.Nodes.OfType<ReturnProcessNode>())
            Inspect(terminal.Result);
        if (successes.Count == 0) throw Conflict("No return selects a success mapping.");
        if (successes.Count > 1 && successes.Contains(ApiResultKind.NoContent))
            throw Conflict("NoContent (204) must be the only success kind for its operation.");
        return successes;

        void Inspect(Expr result)
        {
            // Never evaluate a condition with sample data. Collect explicit returns from both branches.
            if (result is ConditionalExpr choice)
            {
                Inspect(choice.IfTrue);
                Inspect(choice.IfFalse);
                return;
            }
            var value = result switch
            {
                ConstantExpr constant => constant.Value,
                LiteralExpr literal => literal.Value,
                _ => default
            };
            if (!declared.TryGetValue(value, out var kind))
                throw Conflict("A return value cannot be determined statically.");
            if (IsSubjectSuccess(kind)) successes.Add(kind);
        }

        Prelude.PreparationArgumentException Conflict(string reason) => new("services.subjectSuccessConflict",
            $"Operation '{operationId}' maps {typeof(T).Name}. {reason} " +
            "Return explicit enum members for mixed maps. Only Ok (200) and Accepted (202) can share one operation.",
            nameof(outcomes));
    }

    static ServiceOperation GetOperation(ExecutionDefinitionDocument declaration, string operationId)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var validation = ServiceDefinitionDocuments.ValidateAndProject(declaration, out var definition);
        if (!validation.IsValid) throw new ServiceBindingValidationException(validation);
        if (!declaration.Extensions.IsEmpty)
            throw ServiceBindingValidationException.Error("services.binding.extensionsUnsupported",
                "This service profile does not support semantic extensions.", "/extensions");
        return definition!.Operations.SingleOrDefault(operation => operation.Id == operationId)
            ?? throw new ArgumentException("The operation is not declared.", nameof(operationId));
    }

    static ApiEndpoint ProjectDeclaredResult<TResponse, TOperation>(ExecutionDefinitionDocument declaration,
        string operationId, HttpBinding? http, IReadOnlyList<ApiScopePolicy>? scopePolicies)
        where TOperation : ServiceOperation
    {
        if (GetOperation(declaration, operationId) is not TOperation result)
            throw new ArgumentException("The operation is not a declared Process result read.", nameof(operationId));
        return CreateResult<TResponse>(declaration.Reference, result, http, scopePolicies: scopePolicies);
    }

    internal static string EntityInspectionIdentity(ExecutionDefinitionReference reference, QualifiedShapeId entity) =>
        $"service/{Uri.EscapeDataString(reference.DefinitionId.Value)}/entity/{Uri.EscapeDataString(entity.GraphId.Value)}/{Uri.EscapeDataString(entity.ShapeId.Value)}/inspectTransitions";

    internal static string OperationIdentity(ExecutionDefinitionReference reference, string operationId) =>
        $"service/{Uri.EscapeDataString(reference.DefinitionId.Value)}/operation/{Uri.EscapeDataString(operationId)}";

    internal static ApiEndpoint CreateCommittedEntityResult<TResponse>(ExecutionDefinitionReference reference,
        ServiceProcessEntityResultOperation operation, HttpBinding? http,
        EntityTypeName? entity = null, ExecutionDefinitionReference? transition = null,
        IReadOnlyList<ApiScopePolicy>? scopePolicies = null) =>
        CreateResult<TResponse>(reference, operation, http, entity, transition, scopePolicies);

    static ApiEndpoint CreateResult<TResponse>(ExecutionDefinitionReference reference,
        ServiceOperation operation, HttpBinding? http,
        EntityTypeName? entity = null, ExecutionDefinitionReference? transition = null,
        IReadOnlyList<ApiScopePolicy>? scopePolicies = null)
    {
        if (http?.Body is not null)
            throw new ArgumentException("A Process result read has no request body.", nameof(http));
        var projected = new ApiOperation(operation.Id, ApiOperationKind.Query, typeof(string), typeof(TResponse),
            id: new(OperationIdentity(reference, operation.Id)), entity: entity,
            transitionReference: transition,
            authorizationRequirements: operation.AuthorizationRequirements, scopePolicies: scopePolicies,
            results: [new(ApiResultKind.Success, typeof(TResponse), isPrimary: true),
                new(ApiResultKind.Accepted, typeof(ApiProblem)), new(ApiResultKind.ValidationFailed, typeof(ApiValidationProblem)),
                new(ApiResultKind.Forbidden, typeof(ApiProblem)),
                new(ApiResultKind.Conflict, typeof(ApiProblem)), new(ApiResultKind.PreconditionFailed, typeof(ApiProblem)),
                new(ApiResultKind.NotFound, typeof(ApiProblem)), new(ApiResultKind.DomainError, typeof(ApiProblem)),
                new(ApiResultKind.ExecutionEngineFailed, typeof(ApiProblem)), new(ApiResultKind.ExecutionFailed, typeof(ApiProblem)), new(ApiResultKind.InfrastructureError, typeof(ApiProblem))]);
        if (http is not null) projected = projected.WithHttp(http);
        return new ApiDefinition([projected]).Endpoints[0];
    }
}

/// <summary>Immutable registration-time projection of a subject command.</summary>
public sealed class SubjectProcessResponses<TOutcome> where TOutcome : struct, Enum
{
    readonly Dictionary<TOutcome, ApiResultDefinition> alternatives;

    readonly Func<string, object?, object> bind;
    readonly Func<SubjectRouteValues, PrincipalRef, object?, object>? asActor;
    /// <summary>Whether the binding requires an authenticated principal as an input source.</summary>
    public bool RequiresActor => asActor is not null;

    /// <summary>Bind trusted identity independently of any client-supplied fields.</summary>
    public bool TryBindActor(SubjectRouteValues route, PrincipalRef actor, object? body, out object? input)
    {
        if (asActor is null) throw new InvalidOperationException("This command does not bind an actor.");
        input = null;
        if (validate is not null && !validate(body)) return false;
        input = asActor(route, actor, body) ?? throw new InvalidOperationException("A Process input projection returned null.");
        return true;
    }

    readonly Func<object?, bool>? validate;

    internal SubjectProcessResponses(ApiEndpoint endpoint, Dictionary<TOutcome, ApiResultDefinition> alternatives,
        Func<string, object?, object> bind, Func<object?, bool>? validate,
        Func<SubjectRouteValues, PrincipalRef, object?, object>? asActor, SubjectProjection? projection, SubjectConflict? conflict)
    {
        this.projection = projection;
        RollbackConflict = conflict;
        Endpoint = endpoint;
        this.alternatives = alternatives;
        this.bind = bind;
        this.asActor = asActor;
        this.validate = validate;
    }

    readonly SubjectProjection? projection;

    /// <summary>Declared response for a strict transition or singleton cardinality rollback, when selected.</summary>
    public SubjectConflict? RollbackConflict { get; }

    /// <summary>Project a completed decision. Refusals and empty successes never issue a read.</summary>
    /// <param name="outcome">Decoded terminal decision.</param>
    /// <param name="context">Admitted request context.</param>
    /// <param name="subject">Bound subject key for projected responses.</param>
    /// <returns>Declared HTTP status and optional public body.</returns>
    /// <exception cref="InvalidOperationException">Unknown outcome or null projection result.</exception>
    public async ValueTask<(int Status, object? Body)> ProjectAsync(TOutcome outcome, OperationContext context, string subject)
    {
        var response = Alternative(outcome);
        if (response.Kind != ApiResultKind.Success)
            return (response.Http!.StatusCode, response.Kind == ApiResultKind.Conflict ? RollbackConflict : null);
        var (kind, value) = await projection!.Read(context, subject).ConfigureAwait(false);
        return (ApiHttpResultConventions.DefaultStatusCode(kind, projection.View),
            kind == ApiResultKind.Conflict ? RollbackConflict : value);
    }

    /// <summary>Endpoint with the exact declared results and standard infrastructure failures.</summary>
    public ApiEndpoint Endpoint { get; }

    /// <summary>Prepare the Process input from the route and the declared, already decoded request body.</summary>
    public object BindInput(string subject, object? body) =>
        TryBindInput(subject, body, out var input) ? input :
            throw new ArgumentException("The request body failed validation.", nameof(body));

    /// <summary>Reject invalid decoded bodies before projecting route and body into a Process input.</summary>
    public bool TryBindInput(string subject, object? body,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out object? input)
    {
        if (RequiresActor) throw new InvalidOperationException("Use TryBindActor for this command.");
        if (validate is not null && !validate(body))
        {
            input = null;
            return false;
        }
        input = bind(subject, body) ?? throw new InvalidOperationException("A Process input projection returned null.");
        return true;
    }

    /// <summary>Get the declared HTTP status or fail closed on an invalid enum value.</summary>
    public int Status(TOutcome value) => Alternative(value).Http!.StatusCode;

    ApiResultDefinition Alternative(TOutcome value) => alternatives.TryGetValue(value, out var response)
        ? response : throw new InvalidOperationException("The Process returned an undeclared outcome.");
}
