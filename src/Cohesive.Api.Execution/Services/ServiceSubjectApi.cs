using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.Authoring;
using Cohesive.Processes.Execution;

namespace Cohesive.Api.Execution.Services;

/// <summary>A persistence target that can realize a whole Process in one transaction.</summary>
public interface IAtomicServicePersistence : IServicePersistence
{
    /// <summary>Whether binding verifies and enlists the current membership authority in the command transaction.</summary>
    bool SupportsCurrentMembership => false;

    /// <summary>Prepare the exact model with its generated dependencies and locked resource checks.</summary>
    IAtomicProcessBinding BindAtomic<TInput, TResult>(ProcessModel<TInput, TResult> model,
        InteractionAuthorityScope scope, ServiceProcessOperation operation, IServiceInvocationAuthorization authorization,
        ParticipantGrant? participant = null);
}

/// <summary>Declares success and refusal alternatives for a terminal result.</summary>
public sealed class SubjectOutcomes<T> where T : struct, Enum
{
    internal SubjectOutcomes() { }
    internal Dictionary<T, ApiResultKind> Rules { get; } = [];

    internal SubjectConflict? ConflictBody { get; private set; }

    /// <summary>Read the typed subject view after commit (200). May include replay outcomes.</summary>
    /// <param name="value">A successful terminal decision.</param>
    /// <param name="others">Additional decisions that disclose the same view.</param>
    /// <returns>This response table for subsequent rules.</returns>
    /// <exception cref="ArgumentException">A decision is mapped more than once.</exception>
    public SubjectOutcomes<T> Ok(T value, params T[] others)
    {
        Add(value, ApiResultKind.Success);
        foreach (var other in others) Add(other, ApiResultKind.Success);
        return this;
    }

    /// <summary>Use one coded 409 for all conflicts, strict transition rollbacks and singleton cardinality failures.</summary>
    /// <param name="value">The business conflict decision.</param>
    /// <param name="code">Nonblank public code shared by every 409 in the group.</param>
    /// <returns>This response table for subsequent rules.</returns>
    /// <exception cref="ArgumentException">Duplicate decision, empty code or mismatched conflict codes.</exception>
    public SubjectOutcomes<T> Conflict(T value, string code)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (ConflictBody is not null && ConflictBody.Code != code)
            throw new ArgumentException("Specify one public conflict code for the command group.", nameof(code));
        Add(value, ApiResultKind.Conflict);
        ConflictBody = new(code);
        return this;
    }

    /// <summary>The request intent was recorded (202).</summary>
    public SubjectOutcomes<T> Accepted(T value) => Add(value, ApiResultKind.Accepted);
    /// <summary>The command completed (204).</summary>
    public SubjectOutcomes<T> NoContent(T value) => Add(value, ApiResultKind.NoContent);
    /// <summary>The subject is absent (404).</summary>
    public SubjectOutcomes<T> NotFound(T value) => Add(value, ApiResultKind.NotFound);
    /// <summary>Map a business authorization refusal to an empty 403.</summary>
    public SubjectOutcomes<T> Forbidden(T value) => Add(value, ApiResultKind.Forbidden);
    /// <summary>Map an application conflict to an empty 409.</summary>
    public SubjectOutcomes<T> Conflict(T value) => Add(value, ApiResultKind.Conflict);
    /// <summary>A request precondition failed (412).</summary>
    public SubjectOutcomes<T> PreconditionFailed(T value) => Add(value, ApiResultKind.PreconditionFailed);

    SubjectOutcomes<T> Add(T value, ApiResultKind kind)
    {
        if (!Rules.TryAdd(value, kind))
            throw new ArgumentException($"Outcome '{value}' already maps to {Rules[value]}.", nameof(value));
        return this;
    }
}

/// <summary>Attaches HTTP subject selection to a generated finite Process.</summary>
public static class ServiceSubjectExtensions
{
    /// <summary>Share the write policy and a five-second command timeout. Atomic isolation comes from each Process.</summary>
    /// <typeparam name="T">Terminal decision enum.</typeparam>
    /// <param name="service">Source service declaration.</param>
    /// <param name="write">Required capability inherited by commands.</param>
    /// <param name="respond">Exhaustive outcome rules, frozen immediately.</param>
    /// <param name="read">Optional default grant for separate read routes.</param>
    /// <param name="access">Shared scope and ownership policy, if known.</param>
    /// <param name="inputs">Optional validators for request bodies.</param>
    /// <returns>An immutable builder for this subject group.</returns>
    /// <exception cref="ArgumentNullException">Service, write grant or response declaration is null.</exception>
    public static ServiceSubjectBuilder<T> Subjects<T>(this ServiceBuilder service, ApiAuthorizationRequirement write,
        Action<SubjectOutcomes<T>> respond, ApiAuthorizationRequirement? read = null,
        IdentityServiceInvocationAuthorization? access = null, IInputValidator? inputs = null) where T : struct, Enum =>
        new(service, write, TimeSpan.FromSeconds(5), respond, read, access, inputs);

    /// <summary>Share a command grant, timeout and exhaustive response mapping within one service.</summary>
    /// <remarks>Accepted (202) and NoContent (204) can share an enum. Return explicit enum members so each
    /// Process declares its own successes. Ok (200) and Accepted (202) can share one operation.
    /// Only Ok invokes the post-commit view. NoContent (204) must stand alone on its operation.
    /// Reads inherit read unless overridden. Access supplies the ownership field for entity lists and
    /// the policy for binding the group. Inputs prepares typed HTTP body validators when each POST is declared.</remarks>
    public static ServiceSubjectBuilder<T> Subjects<T>(this ServiceBuilder service, ApiAuthorizationRequirement write,
        TimeSpan timeout, Action<SubjectOutcomes<T>> respond, ApiAuthorizationRequirement? read = null,
        IdentityServiceInvocationAuthorization? access = null, IInputValidator? inputs = null) where T : struct, Enum =>
        new(service, write, timeout, respond, read, access, inputs);

    /// <summary>Use the named route parameter as the sole input. Freeze all terminal outcomes at declaration.</summary>
    public static ServiceSubjectApi<T> PostSubject<T>(this ServiceProcessEndpointBuilder<string, T> operation,
        string route, Action<SubjectOutcomes<T>> respond, string subject = "id") where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(respond);
        var outcomes = new SubjectOutcomes<T>();
        respond(outcomes);
        var http = new HttpBinding("POST", route, [new(subject, HttpParameterSource.Route, typeof(string))], body: null);
        var projection = ServiceApiProjection.ProjectSubjectResponses<string, string, T>(operation.Declaration, operation.OperationId,
            operation.Model.Definition, http, outcomes.Rules, null, conflict: outcomes.ConflictBody);
        operation.Include(projection.Endpoint);
        return new(operation, projection);
    }
}

internal interface IAtomicCommandModel
{
    ExecutionDefinitionDocument Document { get; }
    void ValidateRejectionHandling();
}

/// <summary>One inspectable HTTP projection and the exact generated model needed to bind it.</summary>
public sealed class ServiceSubjectApi<T> where T : struct, Enum
{
    // A group may contain different input contracts. Keep each generated model typed through binding.
    interface ICommand : IAtomicCommandModel
    {
        Cohesive.Processes.IR.ProcessDefinition Definition { get; }
        ServiceDependencies Dependencies();
        IAtomicProcessBinding Bind(IAtomicServicePersistence storage, InteractionAuthorityScope scope,
            ServiceProcessOperation operation, IServiceInvocationAuthorization authorization, ParticipantGrant? participant);
    }

    sealed class Command<TInput>(ProcessModel<TInput, T> process) : ICommand
    {
        public ExecutionDefinitionDocument Document => process.Definition.Document;
        public void ValidateRejectionHandling() => process.ValidateRejectionHandling();
        public Cohesive.Processes.IR.ProcessDefinition Definition => process.Definition.Definition;
        public ServiceDependencies Dependencies() => new ServiceDependencies().Process(process);
        public IAtomicProcessBinding Bind(IAtomicServicePersistence storage, InteractionAuthorityScope scope,
            ServiceProcessOperation operation, IServiceInvocationAuthorization authorization, ParticipantGrant? participant)
        {
            if (participant is not null && !process.Dependencies.Any(d => d.Reference == participant.Transition))
                throw new ArgumentException("The selected participant transition is not part of this Process.", nameof(participant));
            return storage.BindAtomic(process, scope, operation, authorization, participant);
        }
    }

    readonly ICommand model;
    internal IAtomicCommandModel CommandModel => model;

    internal ServiceSubjectApi(ServiceProcessEndpointBuilder<string, T> operation, SubjectProcessResponses<T> responses)
        : this(operation.Declaration, operation.OperationId, new Command<string>(operation.Model), responses) { }

    internal static ServiceSubjectApi<T> Create<TInput>(ExecutionDefinitionDocument declaration, string id,
        ProcessModel<TInput, T> process, SubjectProcessResponses<T> responses, ParticipantGrant? participant = null) =>
        new(declaration, id, new Command<TInput>(process), responses) { Participant = participant };

    /// <summary>Additional grant required on a locked subject during this command.</summary>
    public ParticipantGrant? Participant { get; private init; }

    ServiceSubjectApi(ExecutionDefinitionDocument declaration, string id, ICommand process, SubjectProcessResponses<T> responses)
    {
        Declaration = declaration;
        OperationId = id;
        model = process;
        Operation = (ServiceProcessOperation)declaration.GetDefinition<ServiceDefinition>().Operations.Single(o => o.Id == id);
        Responses = responses;
    }

    /// <summary>The canonical finite service document.</summary>
    public ExecutionDefinitionDocument Declaration { get; }
    /// <summary>The single selected operation.</summary>
    public string OperationId { get; }
    /// <summary>The exact operation selected for authorization and execution.</summary>
    public ServiceProcessOperation Operation { get; }

    ICommand AtomicModel => model.Definition.AtomicIsolation is not null ? model
        : throw ServiceBindingValidationException.Error(ServiceBindingDiagnosticCodes.ExecutionMismatch,
            $"Operation '{OperationId}' declares no atomic scope. Supply a prepared runtime.", "/bindings/process");

    internal (ServiceDependencies Dependencies, Cohesive.Processes.IR.ProcessDefinition Definition) Requirements() =>
        (AtomicModel.Dependencies(), model.Definition);

    /// <summary>HTTP metadata and status mapping from the same declaration.</summary>
    public SubjectProcessResponses<T> Responses { get; }

    /// <summary>Prepare the generated atomic model once. Ordinary processes require an explicitly prepared runtime.</summary>
    public ServiceRuntime BindAtomic(IServicePersistence storage, InteractionAuthorityScope scope, IServiceInvocationAuthorization authorization) =>
        new(Declaration, [PrepareAtomic(storage, scope, authorization)], authorization);

    internal ServiceEphemeralProcessBinding PrepareAtomic(IServicePersistence storage, InteractionAuthorityScope scope,
        IServiceInvocationAuthorization authorization)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(authorization);
        var process = AtomicModel;
        if (storage is not IAtomicServicePersistence target)
            throw ServiceBindingValidationException.Error("services.binding.atomicityUnsupported",
                $"Operation '{OperationId}' requires a transactional persistence target.", "/bindings/process");
        if (authorization is IdentityServiceInvocationAuthorization { Directory: not null } && !target.SupportsCurrentMembership)
            throw ServiceBindingValidationException.Error("services.binding.membershipUnsupported",
                "Atomic commands require a transactionally enlisted membership directory.", "/bindings/process");
        if (Participant is not null && authorization is not IdentityServiceInvocationAuthorization { Directory: not null })
            throw new NotSupportedException("A participant grant requires an enlisted current membership directory.");
        var binding = process.Bind(target, scope, Operation, authorization, Participant);
        if (binding.Scope != scope)
            throw ServiceBindingValidationException.Error("services.binding.scopeMismatch",
                "Atomic persistence returned a different authority or tenant.", "/bindings/process");
        return new ServiceEphemeralProcessBinding(OperationId, binding) { RequiresActor = Responses.RequiresActor };
    }
}
