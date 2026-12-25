using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Cohesive.Execution;
using Cohesive.Model.Expressions;
using Cohesive.Model.Serialization;
using Cohesive.Transitions.Compilation;
using Cohesive.Transitions.IR;

namespace Cohesive.Transitions.Execution;

/// <summary>Stable diagnostics emitted by Transition reference interpretation.</summary>
public static class TransitionExecutionDiagnosticCodes
{
    /// <summary>The activation input or observation does not satisfy its compiled semantic contract.</summary>
    public const string ActivationInvalid = "transitions.execution.activation.invalid";

    /// <summary>A required finite observation was not supplied.</summary>
    public const string ObservationUnavailable = "transitions.execution.observation.unavailable";

    /// <summary>A required finite observation is explicitly indeterminate.</summary>
    public const string ObservationUnknown = "transitions.execution.observation.unknown";

    /// <summary>A pure expression could not be evaluated from the supplied evidence.</summary>
    public const string ExpressionEvaluationFailed = "transitions.execution.expression.failed";

    /// <summary>A dynamically produced value violates its statically compiled contract.</summary>
    public const string ResultContractViolated = "transitions.execution.result.contractViolated";

    /// <summary>An accepted candidate state violates an authored invariant.</summary>
    public const string InvariantViolated = "transitions.execution.invariant.violated";

    /// <summary>An authored NoChange path changed candidate aggregate state.</summary>
    public const string NoChangeModifiedState = "transitions.execution.noChange.modifiedState";

    /// <summary>The entity matches zero or multiple machine states.</summary>
    public const string MachineClassificationInvalid = "transitions.execution.machine.classificationInvalid";
    /// <summary>The initialized subject classified outside the machine's declared initial state.</summary>
    public const string MachineInitialStateRequired = "transitions.execution.machine.initialStateRequired";
    /// <summary>An operation declared preservation but changed its machine state.</summary>
    public const string MachinePreservationViolated = "transitions.execution.machine.preservationViolated";

    /// <summary>Multiple sibling edges are enabled for the requested Machine action.</summary>
    public const string MachineAdmissionAmbiguous = "transitions.execution.machine.admissionAmbiguous";

    /// <summary>A linked Machine edge failed to establish its target configuration.</summary>
    public const string MachineTargetViolated = "transitions.execution.machine.targetViolated";

    /// <summary>Compiled Machine-derived evidence required by a MoveMachine node is unavailable.</summary>
    public const string MachineLinkUnavailable = "transitions.execution.machine.linkUnavailable";

    /// <summary>Compiled control flow reached no terminal outcome.</summary>
    public const string OutcomeUnavailable = "transitions.execution.outcome.unavailable";

    /// <summary>Fresh commit-time evidence omitted an actual observation read.</summary>
    public const string CommitObservationUnavailable = "transitions.execution.commitObservation.unavailable";

    /// <summary>Fresh commit-time evidence explicitly reported an actual observation read as indeterminate.</summary>
    public const string CommitObservationUnknown = "transitions.execution.commitObservation.unknown";

    /// <summary>The supplied subject state does not match the Transition's present-versus-absent semantics.</summary>
    public const string SubjectStateInvalid = "transitions.execution.subject.stateInvalid";
}

/// <summary>
/// Deterministic, non-committing reference interpretation of a compiled canonical Transition plan.
/// </summary>
/// <remarks>
/// Full-state and sparse evaluation are input adapters over one execution core. The interpreter performs no I/O,
/// invokes no services or delegates, and mutates no caller-owned state. Its sparse patch, emission intents,
/// guarantee demands, conflicts, and evidence are returned as data for an external commit interpretation.
/// </remarks>
public static class TransitionReferenceInterpreter
{
    /// <summary>Decides one direct Transition activation from explicit finite evidence.</summary>
    /// <param name="plan">Successfully compiled exact Transition plan.</param>
    /// <param name="activation">Typed input plus full or sparse aggregate observation.</param>
    /// <returns>A complete deterministic, non-committing Transition decision.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="plan"/> or <paramref name="activation"/> is <see langword="null"/>.
    /// </exception>
    public static TransitionDecision Decide(
        CompiledTransitionPlan plan,
        TransitionActivation activation)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(activation);
        return new Engine(plan, activation, subjectAbsent: false).Run();
    }

    /// <summary>Decides one activation for an authoritatively absent aggregate subject.</summary>
    /// <param name="plan">Successfully compiled exact creation Transition plan.</param>
    /// <param name="activationId">Caller-supplied stable activation identity.</param>
    /// <param name="input">Typed invocation input used to derive the complete initial observation.</param>
    /// <returns>A complete deterministic decision retaining initial-observation evidence.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="plan"/> or <paramref name="input"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="activationId"/> is default.</exception>
    public static TransitionDecision DecideCreation(
        CompiledTransitionPlan plan,
        ActivationId activationId,
        PortableValue input)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(input);
        return new Engine(
            plan,
            new(
                activationId,
                input,
                TransitionObservationFrame.Sparse([])),
            subjectAbsent: true).Run();
    }

    /// <summary>Decides an activation from one complete coherent aggregate state.</summary>
    /// <param name="plan">Successfully compiled exact Transition plan.</param>
    /// <param name="activationId">Caller-supplied stable activation identity.</param>
    /// <param name="input">Typed invocation input.</param>
    /// <param name="state">Concrete complete aggregate state.</param>
    /// <param name="commitState">Optional fresh complete state used only for commit-coherence validation.</param>
    /// <returns>A complete deterministic, non-committing Transition decision.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="plan"/>, <paramref name="input"/>, or <paramref name="state"/> is
    /// <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">An identity or full-state frame is invalid.</exception>
    public static TransitionDecision DecideFullState(
        CompiledTransitionPlan plan,
        ActivationId activationId,
        PortableValue input,
        PortableValue state,
        PortableValue? commitState = null) => Decide(
        plan,
        new(
            activationId,
            input,
            TransitionObservationFrame.Full(state),
            commitState is null ? null : TransitionObservationFrame.Full(commitState)));

    /// <summary>Decides an activation from explicitly supplied sparse aggregate observations.</summary>
    /// <param name="plan">Successfully compiled exact Transition plan.</param>
    /// <param name="activationId">Caller-supplied stable activation identity.</param>
    /// <param name="input">Typed invocation input.</param>
    /// <param name="observations">Exact finite observation entries.</param>
    /// <param name="commitObservations">Optional fresh entries used only for commit-coherence validation.</param>
    /// <returns>A complete deterministic, non-committing Transition decision.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="plan"/>, <paramref name="input"/>, or <paramref name="observations"/> is
    /// <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException">An identity or sparse frame is invalid.</exception>
    public static TransitionDecision DecideSparse(
        CompiledTransitionPlan plan,
        ActivationId activationId,
        PortableValue input,
        IEnumerable<TransitionObservationEntry> observations,
        IEnumerable<TransitionObservationEntry>? commitObservations = null) => Decide(
        plan,
        new(
            activationId,
            input,
            TransitionObservationFrame.Sparse(observations),
            commitObservations is null ? null : TransitionObservationFrame.Sparse(commitObservations)));

    sealed class Engine : PortableExpressionEvaluationContext
    {
        readonly CompiledTransitionPlan plan;
        readonly TransitionActivation activation;
        readonly bool subjectAbsent;
        static readonly PortableExpressionReferenceEvaluator evaluator = new(
            TransitionExpressionLanguage.Capabilities,
            interpreterName: "Transition reference interpreter");
        readonly Dictionary<ValueBindingId, PortableExpressionValue> bindings = [];
        ExecutionNodeId evaluationNode;
        bool evaluatingCandidate;
        Dictionary<ValueBindingId, PortableExpressionValue> evaluationScope;
        // Bounded by plan lifetime and a short prefix. Only metadata goes here,
        // never the activation, input, observed values, writes or emitted payloads.
        const int SharedPositions = 16;
        static readonly ConditionalWeakTable<CompiledTransitionPlan, TransitionTraceEvent?[]> metadata = new();
        readonly TransitionTraceEvent?[] templates;
        readonly ImmutableArray<TransitionTraceEvent>.Builder trace;

        // A creation can return without a read, patch, emission or movement. Only
        // the path that produces one needs storage. Trace every occurrence separately.
        Dictionary<FieldPath, PortableExpressionValue>? candidateIndex;
        OrderedDictionary<TransitionObservationAccess, PortableValue>? observedReads;
        List<TransitionExecutedPatch>? changedPatches;
        List<TransitionEmissionIntent>? emissions;
        List<(EmitTransitionNode Emit, Dictionary<ValueBindingId, PortableExpressionValue> Scope,
            ValueContract Contract, int Position)>? deferredEmissions;
        List<TransitionMachineMovement>? movements;
        List<(ExecutionNodeId Node, TransitionMachineEdgeLink Link, Dictionary<ValueBindingId, PortableExpressionValue> Scope)>? machineTargets;
        Dictionary<FieldPath, ValueContract>? additionalObservationContracts;
        TransitionObservationFrame observation;

        public Engine(
            CompiledTransitionPlan plan,
            TransitionActivation activation,
            bool subjectAbsent)
        {
            this.plan = plan;
            templates = metadata.GetValue(plan, static _ => new TransitionTraceEvent?[SharedPositions]);
            // A simple creation records initialization and its outcome. When full,
            // the builder can transfer the array directly to the decision.
            trace = ImmutableArray.CreateBuilder<TransitionTraceEvent>(subjectAbsent ? 2 : 4);
            this.activation = activation;
            this.subjectAbsent = subjectAbsent;
            observation = activation.Observation;
            evaluationScope = bindings;
        }

        public TransitionDecision Run()
        {
            try
            {
                var activationFailure = ValidateActivation();
                if (activationFailure is not null)
                    return Failure(TransitionDecisionKind.InfrastructureFailure, activationFailure);

                if (subjectAbsent)
                    InitializeSubject();

                var initialMachineState = ClassifyMachine(candidateState: false);
                if (subjectAbsent && plan.Definition.MachineBinding is { } machine && initialMachineState != machine.Initial)
                    throw Invalid(TransitionExecutionDiagnosticCodes.MachineInitialStateRequired,
                        $"Creation must start in '{machine.Initial}', but the initializer produced '{initialMachineState}'.",
                        plan.Definition.SubjectCreation!.Id);

                foreach (var precondition in plan.Definition.Preconditions)
                {
                    var admitted = EvaluateBoolean(
                        precondition.Predicate,
                        precondition.Id,
                        candidateState: false,
                        operation: "Transition admission predicate");
                    AddMetadata(
                        TransitionTraceEventKind.AdmissionEvaluated,
                        precondition.Id,
                        detail: admitted ? "true" : "false");
                    if (!admitted)
                    {
                        var rejection = EvaluateTyped(
                            precondition.Rejection,
                            plan.Definition.Outcome,
                            precondition.Id,
                            candidateState: false);
                        AddMetadata(
                            TransitionTraceEventKind.OutcomeReturned,
                            precondition.Id,
                            detail: TransitionDecisionKind.AdmissionRejected.ToString());
                        return Complete(
                            TransitionDecisionKind.AdmissionRejected,
                            rejection,
                            retainedPatches: [],
                            retainedEmissions: [],
                            retainedMovements: []);
                    }
                }

                var terminal = ExecuteSequence(plan.Definition.Body, bindings);
                if (terminal is null)
                {
                    throw Invalid(
                        TransitionExecutionDiagnosticCodes.OutcomeUnavailable,
                        "Compiled Transition control flow completed without a terminal outcome.",
                        plan.Definition.Body.Id);
                }

                if (terminal.Kind == TransitionDecisionKind.AdmissionRejected)
                {
                    return Complete(
                        terminal.Kind,
                        terminal.Outcome,
                        retainedPatches: [],
                        retainedEmissions: [],
                        retainedMovements: []);
                }

                if (terminal.Kind == TransitionDecisionKind.DomainRejected)
                {
                    return Complete(
                        terminal.Kind,
                        terminal.Outcome,
                        retainedPatches: [],
                        retainedEmissions: emissions is null ? [] : [.. emissions],
                        retainedMovements: []);
                }

                RecomputeAffectedDerivedFields();
                ValidateInvariants();
                ValidateMachineTargets();
                var finalMachineState = ClassifyMachine(candidateState: true);
                if (plan.Definition.MachineEffect == EntityMachineEffect.Preserve && initialMachineState != finalMachineState)
                    throw Invalid(TransitionExecutionDiagnosticCodes.MachinePreservationViolated,
                        "The operation declared preservation but changed the entity machine classification.", plan.Definition.Body.Id);

                var kind = terminal.Kind;
                if (kind == TransitionDecisionKind.NoChange && changedPatches is not null)
                {
                    throw Invalid(
                        TransitionExecutionDiagnosticCodes.NoChangeModifiedState,
                        "An authored NoChange outcome changed candidate aggregate state.",
                        terminal.Node);
                }
                if (kind == TransitionDecisionKind.Applied
                    && changedPatches is null
                    && movements is null
                    && !subjectAbsent)
                {
                    kind = TransitionDecisionKind.NoChange;
                    // Receipt evidence describes the realized decision, including no-op normalization,
                    // rather than retaining the authored Applied category after it has changed.
                    var outcomeIndex = trace.Count - 1;
                    while (trace[outcomeIndex].Kind != TransitionTraceEventKind.OutcomeReturned)
                        outcomeIndex--;
                    trace[outcomeIndex] = new(trace[outcomeIndex].Sequence, TransitionTraceEventKind.OutcomeReturned,
                        terminal.Node, detail: kind.ToString());
                }

                if (deferredEmissions is not null)
                {
                    foreach (var pending in deferredEmissions)
                    {
                        var intent = Materialize(pending.Emit, pending.Scope, pending.Contract);
                        (emissions ??= []).Insert(pending.Position, intent);
                    }
                }

                return Complete(
                    kind,
                    terminal.Outcome,
                    retainedPatches: changedPatches is null ? [] : [.. changedPatches],
                    retainedEmissions: emissions is null ? [] : [.. emissions],
                    retainedMovements: movements is null ? [] : [.. movements]);
            }
            catch (TransitionRuntimeDecisionException exception)
            {
                return Failure(exception.Kind, exception.Diagnostic);
            }
            catch (PortableExpressionEvaluationException exception)
            {
                if (exception.SourceDiagnostic is not null)
                    return Failure(TransitionDecisionKind.InfrastructureFailure, exception.SourceDiagnostic);
                var code = exception.Error == PortableExpressionEvaluationError.RuntimeInputUnavailable
                    ? exception.ValueState == PortableValueState.Unknown
                        ? TransitionExecutionDiagnosticCodes.ObservationUnknown
                        : TransitionExecutionDiagnosticCodes.ObservationUnavailable
                    : TransitionExecutionDiagnosticCodes.ExpressionEvaluationFailed;
                return Failure(
                    TransitionDecisionKind.InfrastructureFailure,
                    Diagnostic(code, exception.Message, node: null, stage: "referenceInterpretation"));
            }
            catch (Exception exception) when (exception is InvalidOperationException
                                               or OverflowException
                                               or DivideByZeroException)
            {
                return Failure(
                    TransitionDecisionKind.InfrastructureFailure,
                    Diagnostic(
                        TransitionExecutionDiagnosticCodes.ExpressionEvaluationFailed,
                        exception.Message,
                        node: null,
                        stage: "referenceInterpretation"));
            }
        }

        void InitializeSubject()
        {
            var creation = plan.Definition.SubjectCreation
                ?? throw new InvalidOperationException("Creation execution requires canonical subject-creation semantics.");
            var initial = EvaluateTyped(
                creation.InitialObservation,
                plan.Definition.Observation,
                creation.Id,
                candidateState: false,
                bindings);
            observation = TransitionObservationFrame.Full(initial);
            AddTrace(
                TransitionTraceEventKind.SubjectInitialized,
                creation.Id,
                after: initial);
        }

        Terminal? ExecuteSequence(
            SequenceTransitionNode sequence,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            foreach (var node in sequence.Steps)
            {
                var terminal = ExecuteNode(node, scope);
                if (terminal is not null)
                    return terminal;
            }
            return null;
        }

        Terminal? ExecuteNode(
            TransitionNode node,
            Dictionary<ValueBindingId, PortableExpressionValue> scope) => node switch
            {
                SequenceTransitionNode sequence => ExecuteSequence(sequence, new(scope)),
                LetTransitionNode let => ExecuteLet(let, scope),
                ChoiceTransitionNode choice => ExecuteChoice(choice, scope),
                MatchTransitionNode match => ExecuteMatch(match, scope),
                UpdateTransitionNode update => ExecuteUpdate(update, scope),
                EmitTransitionNode emit => ExecuteEmit(emit, scope),
                MoveMachineTransitionNode movement => ExecuteMachineMovement(movement, scope),
                OutcomeTransitionNode outcome => ExecuteOutcome(outcome, scope),
                _ => throw Invalid(
                    TransitionExecutionDiagnosticCodes.ExpressionEvaluationFailed,
                    $"Transition node '{node.GetType().Name}' is unsupported.",
                    node.Id)
            };

        Terminal? ExecuteLet(
            LetTransitionNode let,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var value = Evaluate(let.Value, let.Id, candidateState: false, scope);
            CheckTyped(value, let.Contract, let.Id);
            scope.Add(let.Binding, value);
            AddTrace(TransitionTraceEventKind.BindingCreated, let.Id, detail: let.Binding.Value);
            return null;
        }

        Terminal? ExecuteChoice(
            ChoiceTransitionNode choice,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            foreach (var choiceCase in choice.Cases)
            {
                if (!EvaluateBoolean(
                        choiceCase.Predicate,
                        choiceCase.Id,
                        candidateState: false,
                        operation: "Choice predicate",
                        scope))
                {
                    continue;
                }

                AddTrace(
                    TransitionTraceEventKind.CaseSelected,
                    choice.Id,
                    selectedCase: choiceCase.Id);
                return ExecuteSequence(choiceCase.Body, new(scope));
            }

            if (choice.Fallback is not null)
            {
                AddTrace(
                    TransitionTraceEventKind.CaseSelected,
                    choice.Id,
                    selectedCase: choice.Fallback.Id);
                return ExecuteSequence(choice.Fallback.Body, new(scope));
            }

            throw Invalid(
                TransitionExecutionDiagnosticCodes.OutcomeUnavailable,
                $"Choice '{choice.Id.Value}' selected no case and has no fallback.",
                choice.Id);
        }

        Terminal? ExecuteMatch(
            MatchTransitionNode match,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var value = Evaluate(match.Value, match.Id, candidateState: false, scope);
            CheckTyped(value, match.Contract, match.Id);
            foreach (var matchCase in match.Cases)
            {
                if (!RuntimeEquals(value, PortableExpressionValue.FromPortable(matchCase.Pattern)))
                    continue;

                AddTrace(
                    TransitionTraceEventKind.CaseSelected,
                    match.Id,
                    selectedCase: matchCase.Id);
                return ExecuteSequence(matchCase.Body, new(scope));
            }

            if (match.Fallback is not null)
            {
                AddTrace(
                    TransitionTraceEventKind.CaseSelected,
                    match.Id,
                    selectedCase: match.Fallback.Id);
                return ExecuteSequence(match.Fallback.Body, new(scope));
            }

            throw Invalid(
                TransitionExecutionDiagnosticCodes.OutcomeUnavailable,
                $"Match '{match.Id.Value}' selected no case and has no fallback.",
                match.Id);
        }

        Terminal? ExecuteUpdate(
            UpdateTransitionNode update,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var contract = ResolveObservationContract(update.Path);
            var before = ReadCandidate(update.Path, update.Id);
            RequireKnownPriorValue(before, update.Path, update.Id);
            var executed = update.Operation switch
            {
                SetTransitionPatch set => ExecuteSet(update, set, contract, before, scope),
                RemoveTransitionPatch => ExecuteRemove(update, contract, before),
                IncrementTransitionPatch increment => ExecuteIncrement(update, increment, contract, before, scope),
                AddToSetTransitionPatch add => ExecuteAddToSet(update, add, contract, before, scope),
                AppendTransitionPatch append => ExecuteAppend(update, append, contract, before, scope),
                UpsertOwnedChildTransitionPatch upsert => ExecuteOwnedChildUpsert(
                    update,
                    upsert,
                    contract,
                    before,
                    scope),
                RemoveOwnedChildTransitionPatch remove => ExecuteOwnedChildRemoval(
                    update,
                    remove,
                    contract,
                    before,
                    scope),
                _ => throw Invalid(
                    TransitionExecutionDiagnosticCodes.ExpressionEvaluationFailed,
                    $"Patch operation '{update.Operation.GetType().Name}' is unsupported.",
                    update.Id)
            };
            RecordPatch(executed, TransitionTraceEventKind.PatchExecuted);
            return null;
        }

        TransitionExecutedPatch ExecuteSet(
            UpdateTransitionNode update,
            SetTransitionPatch operation,
            ValueContract contract,
            PortableExpressionValue before,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var after = EvaluateTyped(operation.Value, contract, update.Id, candidateState: false, scope);
            return new(
                update.Id,
                update.Path,
                new EvaluatedSetTransitionPatch(after),
                before.ToPortable(contract),
                after);
        }

        static TransitionExecutedPatch ExecuteRemove(
            UpdateTransitionNode update,
            ValueContract contract,
            PortableExpressionValue before)
        {
            var after = PortableValue.Absent(contract);
            return new(
                update.Id,
                update.Path,
                new EvaluatedRemoveTransitionPatch(),
                before.ToPortable(contract),
                after);
        }

        TransitionExecutedPatch ExecuteIncrement(
            UpdateTransitionNode update,
            IncrementTransitionPatch operation,
            ValueContract contract,
            PortableExpressionValue before,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var amount = EvaluateTyped(operation.Amount, contract, update.Id, candidateState: false, scope);
            ObservationValue result;
            try
            {
                result = ObservationValueSemantics.Add(
                    before.RequireConcrete("Increment patch target"),
                    PortableExpressionValue.FromPortable(amount).RequireConcrete("Increment patch amount"));
            }
            catch (Exception exception) when (exception is InvalidOperationException or OverflowException)
            {
                throw Infrastructure(
                    TransitionExecutionDiagnosticCodes.ExpressionEvaluationFailed,
                    $"Increment patch '{update.Id.Value}' failed: {exception.Message}",
                    update.Id);
            }
            var after = ValidateTyped(PortableExpressionValue.Concrete(result), contract, update.Id);
            return new(
                update.Id,
                update.Path,
                new EvaluatedIncrementTransitionPatch(amount),
                before.ToPortable(contract),
                after);
        }

        TransitionExecutedPatch ExecuteAddToSet(
            UpdateTransitionNode update,
            AddToSetTransitionPatch operation,
            ValueContract contract,
            PortableExpressionValue before,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var elementContract = ElementContract(contract);
            var value = EvaluateTyped(operation.Value, elementContract, update.Id, candidateState: false, scope);
            var source = RequireArray(before, "AddToSet patch target");
            var candidateValue = PortableExpressionValue.FromPortable(value).RequireObservation("AddToSet patch value");
            var changed = !source.Any(item => ObservationValueSemantics.Equals(item, candidateValue));
            var result = changed ? Append(source, candidateValue) : source.ToArray();
            var after = ValidateTyped(
                PortableExpressionValue.Concrete(ObservationValue.FromArray(result)),
                contract,
                update.Id);
            return new(
                update.Id,
                update.Path,
                new EvaluatedAddToSetTransitionPatch(value),
                before.ToPortable(contract),
                after);
        }

        TransitionExecutedPatch ExecuteAppend(
            UpdateTransitionNode update,
            AppendTransitionPatch operation,
            ValueContract contract,
            PortableExpressionValue before,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var elementContract = ElementContract(contract);
            var value = EvaluateTyped(operation.Value, elementContract, update.Id, candidateState: false, scope);
            var result = Append(
                RequireArray(before, "Append patch target"),
                PortableExpressionValue.FromPortable(value).RequireObservation("Append patch value"));
            var after = ValidateTyped(
                PortableExpressionValue.Concrete(ObservationValue.FromArray(result)),
                contract,
                update.Id);
            return new(
                update.Id,
                update.Path,
                new EvaluatedAppendTransitionPatch(value),
                before.ToPortable(contract),
                after);
        }

        TransitionExecutedPatch ExecuteOwnedChildUpsert(
            UpdateTransitionNode update,
            UpsertOwnedChildTransitionPatch operation,
            ValueContract contract,
            PortableExpressionValue before,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var elementContract = ElementContract(contract);
            var identityContract = ResolveRelativeContract(elementContract, operation.IdentityPath);
            var identity = EvaluateTyped(
                operation.Identity,
                identityContract,
                update.Id,
                candidateState: false,
                scope);
            var value = EvaluateTyped(
                operation.Value,
                elementContract,
                update.Id,
                candidateState: false,
                scope);
            var source = RequireArray(before, "owned-child upsert target");
            var identityValue = PortableExpressionValue.FromPortable(identity);
            var replacementValue = PortableExpressionValue.FromPortable(value);
            var replacementIdentity = replacementValue.Project(operation.IdentityPath);
            if (!RuntimeEquals(replacementIdentity, identityValue))
            {
                throw Invalid(
                    TransitionExecutionDiagnosticCodes.ResultContractViolated,
                    $"Owned-child replacement identity at '{operation.IdentityPath}' does not equal "
                    + $"the selected identity for '{update.Path}'.",
                    update.Id);
            }
            var replacement = replacementValue.RequireObservation("owned-child upsert value");
            var result = source.ToArray();
            var found = false;
            for (var index = 0; index < result.Length; index++)
            {
                var childIdentity = PortableExpressionValue.FromObservation(result[index]).Project(operation.IdentityPath);
                if (!RuntimeEquals(childIdentity, identityValue))
                    continue;
                if (found)
                {
                    throw Invalid(
                        TransitionExecutionDiagnosticCodes.ResultContractViolated,
                        $"Owned-child identity '{identity}' occurs more than once at '{update.Path}'.",
                        update.Id);
                }
                result[index] = replacement;
                found = true;
            }
            if (!found)
                result = Append(result, replacement);
            var after = ValidateTyped(
                PortableExpressionValue.Concrete(ObservationValue.FromArray(result)),
                contract,
                update.Id);
            return new(
                update.Id,
                update.Path,
                new EvaluatedUpsertOwnedChildTransitionPatch(operation.IdentityPath, identity, value),
                before.ToPortable(contract),
                after);
        }

        TransitionExecutedPatch ExecuteOwnedChildRemoval(
            UpdateTransitionNode update,
            RemoveOwnedChildTransitionPatch operation,
            ValueContract contract,
            PortableExpressionValue before,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var elementContract = ElementContract(contract);
            var identityContract = ResolveRelativeContract(elementContract, operation.IdentityPath);
            var identity = EvaluateTyped(
                operation.Identity,
                identityContract,
                update.Id,
                candidateState: false,
                scope);
            var source = RequireArray(before, "owned-child removal target");
            var identityValue = PortableExpressionValue.FromPortable(identity);
            List<ObservationValue> result = new(source.Count);
            var found = false;
            foreach (var child in source)
            {
                if (RuntimeEquals(
                        PortableExpressionValue.FromObservation(child).Project(operation.IdentityPath),
                        identityValue))
                {
                    if (found)
                    {
                        throw Invalid(
                            TransitionExecutionDiagnosticCodes.ResultContractViolated,
                            $"Owned-child identity '{identity}' occurs more than once at '{update.Path}'.",
                            update.Id);
                    }
                    found = true;
                    continue;
                }
                result.Add(child);
            }
            var after = ValidateTyped(
                PortableExpressionValue.Concrete(ObservationValue.FromArray([.. result])),
                contract,
                update.Id);
            return new(
                update.Id,
                update.Path,
                new EvaluatedRemoveOwnedChildTransitionPatch(operation.IdentityPath, identity),
                before.ToPortable(contract),
                after);
        }

        Terminal? ExecuteEmit(
            EmitTransitionNode emit,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var site = plan.Analysis.ExpressionSites.First(s =>
                s.Node == emit.Id && s.Kind == TransitionExpressionSiteKind.EmissionPayload);
            var contract = site.Analysis.KnownResult ?? new ValueContract();
            if (site.RequiresFinalState)
            {
                // The lexical scope only grows with immutable, uniquely named bindings.
                // Keep the original position among any immediately evaluated emissions.
                deferredEmissions ??= [];
                deferredEmissions.Add((emit, scope, contract, (emissions?.Count ?? 0) + deferredEmissions.Count));
            }
            else
                (emissions ??= []).Add(Materialize(emit, scope, contract));
            return null;
        }

        TransitionEmissionIntent Materialize(EmitTransitionNode emit,
            Dictionary<ValueBindingId, PortableExpressionValue> scope, ValueContract contract)
        {
            var payload = EvaluateTyped(emit.Payload, contract, emit.Id, candidateState: false, scope);
            AddTrace(TransitionTraceEventKind.EmissionProduced, emit.Id, contract: emit.Contract);
            return new(emit.Id, emit.Contract, payload);
        }

        Terminal? ExecuteMachineMovement(
            MoveMachineTransitionNode movement,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            var link = plan.MachineEdges.FirstOrDefault(candidateLink =>
                candidateLink.Machine == movement.Machine && candidateLink.Edge == movement.Edge)
                ?? throw Invalid(
                    TransitionExecutionDiagnosticCodes.MachineLinkUnavailable,
                    $"Compiled Machine edge '{movement.Edge.Value}' is unavailable.",
                    movement.Id);

            var evaluation = EvaluationContextFor(movement.Id, candidateState: false, scope);
            var admitted = PortableExpressionReferenceEvaluator.RequireBoolean(
                evaluator.Evaluate(link.SourceConfiguration, evaluation), "Machine source configuration");
            if (admitted && !link.AdmissionGuards.IsEmpty)
            {
                var enabled = 0;
                var selected = false;
                for (var index = 0; index < link.AdmissionGuards.Length; index++)
                {
                    if (!PortableExpressionReferenceEvaluator.RequireBoolean(
                            evaluator.Evaluate(link.AdmissionGuards[index], evaluation), "Machine admission guard")) continue;
                    if (++enabled > 1)
                        throw Invalid(TransitionExecutionDiagnosticCodes.MachineAdmissionAmbiguous,
                            $"Machine '{movement.Machine.DefinitionId.Value}' has multiple enabled edges for the action of '{movement.Edge.Value}'.",
                            movement.Id);
                    selected = index == link.SelectedGuardIndex;
                }
                admitted = selected;
            }
            if (!admitted)
            {
                var rejection = EvaluateTyped(
                    movement.Rejection,
                    plan.Definition.Outcome,
                    movement.Id,
                    candidateState: false,
                    scope);
                AddMetadata(
                    TransitionTraceEventKind.OutcomeReturned,
                    movement.Id,
                    detail: TransitionDecisionKind.AdmissionRejected.ToString());
                return new(TransitionDecisionKind.AdmissionRejected, rejection, movement.Id);
            }

            ImmutableArray<TransitionExecutedPatch>.Builder assignments =
                ImmutableArray.CreateBuilder<TransitionExecutedPatch>(link.Assignments.Length);
            foreach (var assignment in link.Assignments)
            {
                var before = ReadCandidate(assignment.Path, movement.Id);
                RequireKnownPriorValue(before, assignment.Path, movement.Id);
                var executed = new TransitionExecutedPatch(
                    movement.Id,
                    assignment.Path,
                    new EvaluatedSetTransitionPatch(assignment.Value),
                    before.ToPortable(assignment.Value.Contract),
                    assignment.Value);
                assignments.Add(executed);
                RecordPatch(executed, TransitionTraceEventKind.PatchExecuted);
            }

            (machineTargets ??= []).Add((movement.Id, link, scope));
            (movements ??= []).Add(new(
                movement.Id,
                movement.Machine,
                movement.Edge,
                assignments.MoveToImmutable()));
            AddTrace(
                TransitionTraceEventKind.MachineMoved,
                movement.Id,
                contract: movement.Machine,
                edge: movement.Edge);
            return null;
        }

        Terminal ExecuteOutcome(
            OutcomeTransitionNode outcome,
            Dictionary<ValueBindingId, PortableExpressionValue> scope)
        {
            // Keep expression capability checks and runtime validation on every return.
            var result = Evaluate(outcome.Value, outcome.Id, candidateState: false, scope);
            plan.LiteralOutcomes.TryGetValue(outcome.Value, out var literal);
            var value = ValidateTyped(result, plan.Definition.Outcome, outcome.Id, literal);
            var kind = outcome.Disposition switch
            {
                TransitionOutcomeDisposition.Applied => TransitionDecisionKind.Applied,
                TransitionOutcomeDisposition.NoChange => TransitionDecisionKind.NoChange,
                TransitionOutcomeDisposition.DomainRejected => TransitionDecisionKind.DomainRejected,
                _ => throw Invalid(
                    TransitionExecutionDiagnosticCodes.OutcomeUnavailable,
                    $"Outcome '{outcome.Id.Value}' has no supported disposition.",
                    outcome.Id)
            };
            AddMetadata(TransitionTraceEventKind.OutcomeReturned, outcome.Id, detail: kind.ToString());
            return new(kind, value, outcome.Id);
        }

        void RecomputeAffectedDerivedFields()
        {
            if (plan.DerivedFields.IsEmpty || changedPatches is null)
                return;

            HashSet<FieldPath> changed = [.. changedPatches.Select(static patch => patch.Path)];
            foreach (var derived in plan.DerivedFields)
            {
                if (!derived.DirectDependencies.Any(dependency => changed.Any(path => path.Overlaps(dependency))))
                    continue;

                var before = ReadCandidate(derived.Path, derived.Node);
                RequireKnownPriorValue(before, derived.Path, derived.Node);
                var after = EvaluateTyped(
                    derived.Expression,
                    derived.Contract,
                    derived.Node,
                    candidateState: true,
                    bindings);
                var executed = new TransitionExecutedPatch(
                    derived.Node,
                    derived.Path,
                    new EvaluatedSetTransitionPatch(after),
                    before.ToPortable(derived.Contract),
                    after);
                if (executed.Changed)
                    changed.Add(executed.Path);
                RecordPatch(executed, TransitionTraceEventKind.DerivedFieldRecomputed);
            }
        }

        string? ClassifyMachine(bool candidateState)
        {
            if (plan.Definition.MachineBinding is not { } binding) return null;
            try
            {
                return binding.Classify(evaluator, EvaluationContextFor(plan.Definition.Body.Id, candidateState, scope: null));
            }
            catch (InvalidOperationException error) when (error is not TransitionRuntimeDecisionException)
            {
                throw Invalid(TransitionExecutionDiagnosticCodes.MachineClassificationInvalid, error.Message, plan.Definition.Body.Id);
            }
        }

        void ValidateMachineTargets()
        {
            if (machineTargets is null)
                return;
            foreach (var target in machineTargets)
            {
                if (!EvaluateBoolean(target.Link.TargetConfiguration, target.Node, candidateState: true,
                        operation: "Machine final target", target.Scope))
                {
                    throw Invalid(TransitionExecutionDiagnosticCodes.MachineTargetViolated,
                        $"Machine edge '{target.Link.Edge.Value}' did not establish its target in the final candidate.", target.Node);
                }
            }
        }

        void ValidateInvariants()
        {
            foreach (var invariant in plan.Definition.Invariants)
            {
                var holds = EvaluateBoolean(
                    invariant.Predicate,
                    invariant.Id,
                    candidateState: true,
                    operation: "Transition invariant",
                    bindings);
                AddMetadata(
                    TransitionTraceEventKind.InvariantEvaluated,
                    invariant.Id,
                    detail: holds ? "true" : "false");
                if (!holds)
                {
                    throw Invalid(
                        TransitionExecutionDiagnosticCodes.InvariantViolated,
                        $"Transition invariant '{invariant.Id.Value}' does not hold for the candidate state.",
                        invariant.Id);
                }
            }
        }

        PortableExpressionValue Evaluate(
            Expr expression,
            ExecutionNodeId node,
            bool candidateState,
            Dictionary<ValueBindingId, PortableExpressionValue>? scope = null) =>
            evaluator.Evaluate(expression, EvaluationContextFor(node, candidateState, scope));

        PortableExpressionEvaluationContext EvaluationContextFor(ExecutionNodeId node, bool candidateState,
            Dictionary<ValueBindingId, PortableExpressionValue>? scope)
        {
            // Evaluation is synchronous. Only this decision owns these resolvers, and
            // each expression completes before the next node selects its scope.
            evaluationNode = node;
            evaluatingCandidate = candidateState;
            evaluationScope = scope ?? bindings;
            return this;
        }

        bool EvaluateBoolean(
            Expr expression,
            ExecutionNodeId node,
            bool candidateState,
            string operation,
            Dictionary<ValueBindingId, PortableExpressionValue>? scope = null) =>
            PortableExpressionReferenceEvaluator.RequireBoolean(
                Evaluate(expression, node, candidateState, scope),
                operation);

        PortableValue EvaluateTyped(
            Expr expression,
            ValueContract contract,
            ExecutionNodeId node,
            bool candidateState,
            Dictionary<ValueBindingId, PortableExpressionValue>? scope = null) =>
            ValidateTyped(Evaluate(expression, node, candidateState, scope), contract, node);

        // Parameters, let bindings and match inputs stay in the evaluator. Only concrete
        // observations bypass wrapping. Other states keep the ordinary terminal diagnostics.
        void CheckTyped(PortableExpressionValue value, ValueContract contract, ExecutionNodeId node)
        {
            if (value.State == PortableValueState.Concrete)
                RequireValid(PortableExecutionValidator.ValidateConcrete(contract, value.Observation, plan.ShapeGraph), node);
            else
                _ = ValidateTyped(value, contract, node);
        }

        PortableValue ValidateTyped(
            PortableExpressionValue value,
            ValueContract contract,
            ExecutionNodeId node,
            PortableValue? literal = null)
        {
            if (value.State == PortableValueState.Failed && value.Failure is not null)
            {
                throw new TransitionRuntimeDecisionException(
                    TransitionDecisionKind.InfrastructureFailure,
                    value.Failure);
            }
            if (value.State is PortableValueState.Missing or PortableValueState.Unknown)
            {
                throw Infrastructure(
                    value.State == PortableValueState.Unknown
                        ? TransitionExecutionDiagnosticCodes.ObservationUnknown
                        : TransitionExecutionDiagnosticCodes.ObservationUnavailable,
                    $"Node '{node.Value}' produced non-terminal value state '{value.State}'.",
                    node);
            }

            var portable = literal ?? value.ToPortable(contract);
            RequireValid(PortableExecutionValidator.Validate(portable, plan.ShapeGraph), node);
            return portable;
        }

        static void RequireValid(DocumentValidationResult validation, ExecutionNodeId node)
        {
            if (!validation.IsValid)
            {
                throw Invalid(
                    TransitionExecutionDiagnosticCodes.ResultContractViolated,
                    $"Node '{node.Value}' produced a value outside its compiled contract: "
                    + string.Join("; ", validation.Diagnostics.Select(static diagnostic => diagnostic.Message)),
                    node);
            }
        }

        public override PortableExpressionValue ResolveBinding(ValueBindingId binding)
        {
            if (binding == TransitionBindingIds.After)
                return ReadCandidateWhole(evaluationNode);
            if (binding == TransitionBindingIds.Before)
                return ReadOriginal(TransitionObservationAccess.Whole, evaluationNode);
            if (binding == TransitionBindingIds.Observation)
                return evaluatingCandidate
                    ? ReadCandidateWhole(evaluationNode)
                    : ReadOriginal(access: TransitionObservationAccess.Whole, evaluationNode);
            // The compiler reserves Input. Like Observation, it is never a local binding.
            if (binding == TransitionBindingIds.Input)
                return PortableExpressionValue.FromPortable(activation.Input);
            if (evaluationScope.TryGetValue(binding, out var value))
                return value;
            return PortableExpressionValue.Absent;
        }

        public override PortableExpressionValue ResolveField(ValueBindingId? binding, FieldPath path)
        {
            var selected = binding ?? TransitionBindingIds.Observation;
            if (selected == TransitionBindingIds.After)
                return ReadCandidate(path, evaluationNode);
            if (selected == TransitionBindingIds.Before)
                return ReadOriginal(TransitionObservationAccess.At(path), evaluationNode);
            if (selected == TransitionBindingIds.Observation)
                return evaluatingCandidate
                    ? ReadCandidate(path, evaluationNode)
                    : ReadOriginal(TransitionObservationAccess.At(path), evaluationNode);
            if (selected == TransitionBindingIds.Input)
                return PortableExpressionValue.FromPortable(activation.Input).Project(path);
            if (evaluationScope.TryGetValue(selected, out var value))
                return value.Project(path);
            return PortableExpressionValue.Absent;
        }

        public override PortableExpressionValue ResolveParameter(string parameter)
        {
            // Metadata belongs to the compiled plan; values and validation remain invocation-local.
            if (!plan.Parameters.TryGetValue(parameter, out var prepared))
            {
                var path = FieldPath.FromField(parameter);
                prepared = (path, ResolveRelativeContract(plan.Definition.Input, path), new($"input/{parameter}"));
            }
            var value = PortableExpressionValue.FromPortable(activation.Input).Project(prepared.Path);
            CheckTyped(value, prepared.Contract, prepared.Node);
            return value;
        }

        PortableExpressionValue ReadCandidate(FieldPath path, ExecutionNodeId node)
        {
            // The commit list already holds the candidate until a no-op or a
            // reconstruction needs an index. Bound linear lookup to short patches.
            const int scanLimit = 4;
            if (candidateIndex is null)
            {
                if (changedPatches is null)
                    return ReadOriginal(TransitionObservationAccess.At(path), node);
                if (changedPatches.Count > scanLimit)
                    return ReadIndexedCandidate(path, node);
                for (var i = changedPatches.Count - 1; i >= 0; i--)
                {
                    var patch = changedPatches[i];
                    if (patch.Path == path)
                        return PortableExpressionValue.FromPortable(patch.After);
                    if (patch.Path.Segments.Length != path.Segments.Length && patch.Path.Overlaps(path))
                        return ReadIndexedCandidate(path, node);
                }
                return ReadOriginal(TransitionObservationAccess.At(path), node);
            }
            return ReadIndexedCandidate(path, node);
        }

        PortableExpressionValue ReadIndexedCandidate(FieldPath path, ExecutionNodeId node)
        {
            var candidate = IndexCandidate();
            if (candidate.TryGetValue(path, out var exact))
                return exact;

            // One pass finds the nearest written ancestor (keys are unique, so lengths cannot tie) and
            // whether any descendant was written; only descendant reconstruction needs ordering.
            KeyValuePair<FieldPath, PortableExpressionValue>? ancestor = null;
            var hasDescendant = false;
            foreach (var entry in candidate)
            {
                if (IsPrefix(entry.Key, path))
                {
                    if (ancestor is not { } nearest || entry.Key.Segments.Length > nearest.Key.Segments.Length)
                        ancestor = entry;
                }
                else if (IsPrefix(path, entry.Key))
                    hasDescendant = true;
            }
            if (ancestor is { } written)
                return written.Value.Project(Suffix(path, written.Key.Segments.Length));

            var original = ReadOriginal(TransitionObservationAccess.At(path), node);
            if (!hasDescendant)
                return original;

            var descendants = candidate
                .Where(entry => IsPrefix(path, entry.Key))
                .OrderBy(static entry => entry.Key, TransitionStructuralOrdering.FieldPaths)
                .ToArray();
            var aggregate = original.RequireObservation("candidate-state reconstruction");
            foreach (var descendant in descendants)
            {
                aggregate = aggregate.WithField(
                    Suffix(descendant.Key, path.Segments.Length),
                    descendant.Value.RequireObservation("candidate-state reconstruction"));
            }
            return PortableExpressionValue.FromObservation(aggregate);
        }

        PortableExpressionValue ReadCandidateWhole(ExecutionNodeId node)
        {
            var original = ReadOriginal(TransitionObservationAccess.Whole, node);
            var aggregate = original.RequireObservation("candidate-state reconstruction");
            if (candidateIndex is null && changedPatches is null)
                return PortableExpressionValue.FromObservation(aggregate);
            foreach (var entry in IndexCandidate().OrderBy(
                         static entry => entry.Key,
                         TransitionStructuralOrdering.FieldPaths))
                aggregate = aggregate.WithField(entry.Key, entry.Value.RequireObservation("candidate-state reconstruction"));
            return PortableExpressionValue.FromObservation(aggregate);
        }

        Dictionary<FieldPath, PortableExpressionValue> IndexCandidate()
        {
            if (candidateIndex is not null)
                return candidateIndex;

            candidateIndex = new(changedPatches?.Count ?? 0);
            if (changedPatches is not null)
                foreach (var patch in changedPatches)
                    candidateIndex[patch.Path] = PortableExpressionValue.FromPortable(patch.After);
            return candidateIndex;
        }

        PortableExpressionValue ReadOriginal(
            TransitionObservationAccess access,
            ExecutionNodeId node)
        {
            // Only the immutable original frame is shared within this decision. Candidate
            // writes stay separate and fresh commit evidence must always be resolved anew.
            if (observedReads is null || !observedReads.TryGetValue(access, out var portable))
            {
                if (!TryResolveFrame(observation, access, out portable))
                {
                    throw Infrastructure(
                        TransitionExecutionDiagnosticCodes.ObservationUnavailable,
                        $"Required aggregate observation '{access}' was not supplied.",
                        node);
                }
                (observedReads ??= []).Add(access, portable);
            }

            AddMetadata(TransitionTraceEventKind.ObservationRead, node, access: access);
            return PortableExpressionValue.FromPortable(portable);
        }

        bool TryResolveFrame(
            TransitionObservationFrame frame,
            TransitionObservationAccess access,
            out PortableValue value)
        {
            var contract = access.Path is { } path
                ? ResolveObservationContract(path)
                : plan.Definition.Observation;
            if (frame.TryGetExact(access, out var exact))
            {
                value = Recontract(exact, contract);
                return true;
            }

            if (access.Path is not { } requested)
            {
                value = null!;
                return false;
            }

            if (frame.TryGetExact(TransitionObservationAccess.Whole, out var whole))
            {
                value = PortableExpressionValue.FromPortable(whole).Project(requested).ToPortable(contract);
                return true;
            }

            var covering = frame.Entries
                .Where(entry => entry.Access.Path is { } supplied && IsPrefix(supplied, requested))
                .OrderByDescending(static entry => entry.Access.Path!.Value.Segments.Length)
                .FirstOrDefault();
            if (covering is null)
            {
                value = null!;
                return false;
            }

            value = PortableExpressionValue.FromPortable(covering.Value)
                .Project(Suffix(requested, covering.Access.Path!.Value.Segments.Length))
                .ToPortable(contract);
            return true;
        }

        TransitionDecision Complete(
            TransitionDecisionKind kind,
            PortableValue? outcome,
            ImmutableArray<TransitionExecutedPatch> retainedPatches,
            ImmutableArray<TransitionEmissionIntent> retainedEmissions,
            ImmutableArray<TransitionMachineMovement> retainedMovements)
        {
            var subjectCreationCommitted = subjectAbsent && kind == TransitionDecisionKind.Applied;
            var commitRequired = subjectCreationCommitted
                || !retainedPatches.IsDefaultOrEmpty
                || !retainedEmissions.IsDefaultOrEmpty
                || !retainedMovements.IsDefaultOrEmpty;
            var demands = new TransitionGuaranteeDemands(
                commitRequired,
                atomicPatchAndEmissions: commitRequired
                    && (subjectCreationCommitted || !retainedPatches.IsDefaultOrEmpty)
                    && !retainedEmissions.IsDefaultOrEmpty,
                commitRequired && !subjectAbsent && observedReads is not null ? [.. observedReads.Keys] : []);

            if (commitRequired && activation.CommitObservation is not null && observedReads is not null)
            {
                List<TransitionObservationConflict> conflicts = [];
                foreach (var (access, expected) in observedReads)
                {
                    if (!TryResolveFrame(activation.CommitObservation, access, out var fresh))
                    {
                        return Failure(
                            TransitionDecisionKind.InfrastructureFailure,
                            Diagnostic(
                                TransitionExecutionDiagnosticCodes.CommitObservationUnavailable,
                                $"Fresh commit evidence omitted actual read '{access}'.",
                                node: null,
                                stage: "commitValidation"));
                    }
                    if (fresh.State == PortableValueState.Unknown)
                    {
                        return Failure(
                            TransitionDecisionKind.InfrastructureFailure,
                            Diagnostic(
                                TransitionExecutionDiagnosticCodes.CommitObservationUnknown,
                                $"Fresh commit evidence reported actual read '{access}' as Unknown.",
                                node: null,
                                stage: "commitValidation"));
                    }
                    if (fresh.State == PortableValueState.Failed && fresh.Failure is not null)
                    {
                        return Failure(
                            TransitionDecisionKind.InfrastructureFailure,
                            fresh.Failure);
                    }
                    if (expected != fresh)
                        conflicts.Add(new(access, expected, fresh));
                }

                if (conflicts.Count > 0)
                {
                    return new(
                        TransitionDecisionKind.Conflict,
                        outcome: null,
                        patch: [],
                        emissions: [],
                        machineMovements: [],
                        new(
                            commitRequired: false,
                            atomicPatchAndEmissions: false,
                            concurrencyObservations: [.. observedReads.Keys]),
                        conflicts: [.. conflicts],
                        diagnostics: [],
                        Evidence());
                }
            }

            return new(
                kind,
                outcome,
                retainedPatches,
                retainedEmissions,
                retainedMovements,
                demands,
                conflicts: [],
                diagnostics: [],
                Evidence());
        }

        TransitionDecision Failure(
            TransitionDecisionKind kind,
            DocumentValidationDiagnostic diagnostic) => new(
            kind,
            outcome: null,
            patch: [],
            emissions: [],
            machineMovements: [],
            new(
                commitRequired: false,
                atomicPatchAndEmissions: false,
                concurrencyObservations: []),
            conflicts: [],
            diagnostics: [diagnostic],
            Evidence());

        TransitionExecutionEvidence Evidence() => new(
            plan.DefinitionReference,
            activation.Id,
            trace.DrainToImmutable(), plan.Definition.MachineBinding);

        DocumentValidationDiagnostic? ValidateActivation()
        {
            if (subjectAbsent != (plan.Definition.SubjectCreation is not null))
            {
                return Diagnostic(
                    TransitionExecutionDiagnosticCodes.SubjectStateInvalid,
                    subjectAbsent
                        ? "The Transition requires an existing aggregate subject and cannot initialize an absent subject."
                        : "The Transition requires an absent aggregate subject and cannot run against existing state.",
                    node: plan.Definition.SubjectCreation?.Id,
                    stage: "activationValidation",
                    location: "/activation/subject");
            }
            if (activation.Input.Contract != plan.Definition.Input)
            {
                return Diagnostic(
                    TransitionExecutionDiagnosticCodes.ActivationInvalid,
                    "Activation input contract does not equal the compiled Transition input contract.",
                    node: null,
                    stage: "activationValidation");
            }
            var inputValidation = PortableExecutionValidator.Validate(activation.Input, plan.ShapeGraph);
            if (!inputValidation.IsValid)
                return inputValidation.Diagnostics[0];

            if (subjectAbsent)
            {
                if (activation.CommitObservation is not null)
                {
                    return Diagnostic(
                        TransitionExecutionDiagnosticCodes.SubjectStateInvalid,
                        "An absent-subject creation activation cannot supply existing commit observation evidence.",
                        node: plan.Definition.SubjectCreation?.Id,
                        stage: "activationValidation",
                        location: "/activation/commitObservation");
                }
                return null;
            }

            var observationFailure = ValidateFrame(observation, "observation");
            if (observationFailure is not null)
                return observationFailure;
            return activation.CommitObservation is null
                ? null
                : ValidateFrame(activation.CommitObservation, "commitObservation");
        }

        DocumentValidationDiagnostic? ValidateFrame(
            TransitionObservationFrame frame,
            string location)
        {
            foreach (var entry in frame.Entries)
            {
                ValueContract expected;
                try
                {
                    expected = entry.Access.Path is { } path
                        ? ResolveObservationContract(path)
                        : plan.Definition.Observation;
                }
                catch (TransitionRuntimeDecisionException exception)
                {
                    return Diagnostic(
                        TransitionExecutionDiagnosticCodes.ActivationInvalid,
                        $"Observation '{entry.Access}' is not a valid compiled aggregate access: "
                        + exception.Message,
                        node: null,
                        stage: "activationValidation",
                        location);
                }
                if (entry.Value.Contract != expected)
                {
                    return Diagnostic(
                        TransitionExecutionDiagnosticCodes.ActivationInvalid,
                        $"Observation '{entry.Access}' does not carry its exact compiled contract.",
                        node: null,
                        stage: "activationValidation",
                        location);
                }
                var validation = PortableExecutionValidator.Validate(entry.Value, plan.ShapeGraph);
                if (!validation.IsValid)
                    return validation.Diagnostics[0];
            }
            return null;
        }

        ValueContract ResolveObservationContract(FieldPath path)
        {
            if (plan.ObservationContracts.TryGetValue(path, out var contract))
                return contract;

            // Caller-supplied covering or extra observations may lie outside the compiler catalog.
            // Retain invocation-local caching for those paths without allocating it on the common path.
            additionalObservationContracts ??= [];
            if (!additionalObservationContracts.TryGetValue(path, out contract))
            {
                contract = ResolveRelativeContract(plan.Definition.Observation, path);
                additionalObservationContracts.Add(path, contract);
            }
            return contract;
        }

        ValueContract ResolveRelativeContract(ValueContract root, FieldPath path) =>
            plan.ResolveRelativeContract(root, path, out var error)
                ?? throw Invalid(TransitionExecutionDiagnosticCodes.ResultContractViolated,
                    error!, new("contract/resolution"));

        ValueContract? FindExpressionContract(
            ExecutionNodeId node,
            TransitionExpressionSiteKind kind) => plan.Analysis.ExpressionSites
            .FirstOrDefault(site => site.Node == node && site.Kind == kind)
            ?.Analysis.KnownResult;

        static ValueContract ElementContract(ValueContract collection) => new(
            collection.Type,
            collection.Shape,
            cardinality: FieldCardinality.Single,
            presence: FieldPresence.Required,
            nullability: collection.Nullability);

        static PortableValue Recontract(PortableValue value, ValueContract contract) =>
            PortableExpressionValue.FromPortable(value).ToPortable(contract);

        static void RequireKnownPriorValue(
            PortableExpressionValue value,
            FieldPath path,
            ExecutionNodeId node)
        {
            if (value.State == PortableValueState.Failed && value.Failure is not null)
            {
                throw new TransitionRuntimeDecisionException(
                    TransitionDecisionKind.InfrastructureFailure,
                    value.Failure);
            }
            if (value.State is PortableValueState.Missing or PortableValueState.Unknown)
            {
                throw Infrastructure(
                    value.State == PortableValueState.Unknown
                        ? TransitionExecutionDiagnosticCodes.ObservationUnknown
                        : TransitionExecutionDiagnosticCodes.ObservationUnavailable,
                    $"Patch target '{path}' has non-comparable prior value state '{value.State}'.",
                    node);
            }
        }

        static IReadOnlyList<ObservationValue> RequireArray(
            PortableExpressionValue value,
            string operation)
        {
            var observation = value.RequireConcrete(operation);
            if (observation.Kind != ObservationValueKind.Array || observation.Array.IsDefault)
            {
                throw PortableExpressionReferenceEvaluator.Failure(
                    PortableExpressionEvaluationError.InvalidOperand,
                    $"Operation '{operation}' requires an array, but received '{observation.Kind}'.");
            }
            return observation.Array;
        }

        static ObservationValue[] Append(
            IReadOnlyList<ObservationValue> source,
            ObservationValue value)
        {
            var result = new ObservationValue[source.Count + 1];
            for (var index = 0; index < source.Count; index++)
                result[index] = source[index];
            result[^1] = value;
            return result;
        }

        static bool RuntimeEquals(PortableExpressionValue left, PortableExpressionValue right)
        {
            if (left.State != right.State)
                return false;
            return left.State != PortableValueState.Concrete
                || ObservationValueSemantics.Equals(left.Observation, right.Observation);
        }

        static bool IsPrefix(FieldPath prefix, FieldPath path)
        {
            if (prefix.Segments.Length > path.Segments.Length)
                return false;
            for (var index = 0; index < prefix.Segments.Length; index++)
            {
                if (prefix.Segments[index] != path.Segments[index])
                    return false;
            }
            return true;
        }

        static FieldPath Suffix(FieldPath path, int skipped) =>
            new([.. path.Segments.Skip(skipped)]);

        void RecordPatch(TransitionExecutedPatch patch, TransitionTraceEventKind kind)
        {
            // Even an unchanged write must satisfy later candidate reads without
            // adding another original read. It cannot live in the commit list.
            var changed = patch.Changed;
            if (!changed || candidateIndex is not null)
                IndexCandidate()[patch.Path] = PortableExpressionValue.FromPortable(patch.After);
            if (changed)
                (changedPatches ??= []).Add(patch);
            AddTrace(kind, patch.Node, path: patch.Path, before: patch.Before, after: patch.After, changed: changed);
        }

        // Sequence is the slot index. A different branch, read path or predicate
        // result always gets its own event. A race can only cost an extra allocation.
        void AddMetadata(TransitionTraceEventKind kind, ExecutionNodeId node,
            TransitionObservationAccess? access = null, string? detail = null)
        {
            var sequence = trace.Count;
            var prior = sequence < templates.Length ? Volatile.Read(ref templates[sequence]) : null;
            if (prior is not null && prior.Kind == kind && prior.Node == node
                && prior.Access == access && prior.Detail == detail)
            {
                trace.Add(prior);
                return;
            }

            var item = new TransitionTraceEvent(sequence, kind, node, access, detail: detail);
            if (prior is null && sequence < templates.Length)
                Interlocked.CompareExchange(ref templates[sequence], item, null);
            trace.Add(item);
        }

        void AddTrace(
            TransitionTraceEventKind kind,
            ExecutionNodeId node,
            FieldPath? path = null,
            ExecutionNodeId? selectedCase = null,
            PortableValue? before = null,
            PortableValue? after = null,
            bool? changed = null,
            ExecutionDefinitionReference? contract = null,
            ExecutionNodeId? edge = null,
            string? detail = null) => trace.Add(new(
            trace.Count,
            kind,
            node,
            access: null,
            path,
            selectedCase,
            before,
            after,
            changed,
            contract,
            edge,
            detail));

        static TransitionRuntimeDecisionException Invalid(
            string code,
            string message,
            ExecutionNodeId node) => new(
            TransitionDecisionKind.InvalidDefinition,
            Diagnostic(code, message, node, "referenceInterpretation"));

        static TransitionRuntimeDecisionException Infrastructure(
            string code,
            string message,
            ExecutionNodeId node) => new(
            TransitionDecisionKind.InfrastructureFailure,
            Diagnostic(code, message, node, "referenceInterpretation"));

        static DocumentValidationDiagnostic Diagnostic(
            string code,
            string message,
            ExecutionNodeId? node,
            string stage,
            string? location = null) => new(
            code,
            DiagnosticSeverity.Error,
            message,
            location,
            Evidence: new(
                stage: stage,
                subject: node?.Value));

        sealed record Terminal(
            TransitionDecisionKind Kind,
            PortableValue Outcome,
            ExecutionNodeId Node);
    }

    sealed class TransitionRuntimeDecisionException(
        TransitionDecisionKind kind,
        DocumentValidationDiagnostic diagnostic)
        : InvalidOperationException(diagnostic.Message)
    {
        public TransitionDecisionKind Kind { get; } = kind;

        public DocumentValidationDiagnostic Diagnostic { get; } = diagnostic;
    }
}
