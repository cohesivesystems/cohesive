using Cohesive.Processes.Execution;

namespace Cohesive.Api.Execution.Services;

/// <summary>Typed access to a single atomic process decision.</summary>
/// <typeparam name="TResult">Declared result.</typeparam>
public sealed class AtomicProcessExecution<TResult>
{
    /// <summary>Wrap an atomic executor decision without decoding its output.</summary>
    /// <param name="execution">Protected atomic attempt and evidence.</param>
    /// <exception cref="ArgumentNullException">The execution is null.</exception>
    public AtomicProcessExecution(EphemeralProcessResult execution) =>
        Execution = execution ?? throw new ArgumentNullException(nameof(execution));

    /// <summary>Original terminal decision and protected operation evidence.</summary>
    public EphemeralProcessResult Execution { get; }

    /// <summary>True only for a failed attempt with a strict transition refusal. Handled TryTransition outcomes are ordinary results.</summary>
    public bool IsTransitionRejected => FailedWith(ProcessExecutionDiagnosticCodes.AtomicTransitionRejected);

    /// <summary>
    /// True when an atomic singleton read found zero or multiple rows and rolled back the transaction. Check before
    /// RequireResult(). Authorization and byte-limit failures are separate faults.
    /// </summary>
    public bool IsCardinalityMismatch => FailedWith(ProcessExecutionDiagnosticCodes.AtomicCardinalityMismatch);

    /// <summary>A required reaction refused the publication and the entire attempt rolled back.</summary>
    public bool IsAdmissionRejected => FailedWith(ProcessExecutionDiagnosticCodes.AtomicAdmissionRejected);

    /// <summary>The target of a strict atomic transition was absent.</summary>
    public bool IsSubjectMissing => FailedWith(ProcessExecutionDiagnosticCodes.AtomicSubjectMissing);

    bool FailedWith(string code) => Execution.Decision.Disposition == ProcessActivationDisposition.Failed
        && Execution.Evidence.CompletedOperations.Values.Any(operation => operation.Failure?.Code == code);

    /// <summary>Decode the disclosed result after commit. Decoding failure does not undo the commit.</summary>
    /// <returns>The typed terminal output.</returns>
    /// <exception cref="InvalidOperationException">The attempt failed or no output was disclosed.</exception>
    /// <exception cref="OperationCanceledException">The process was cancelled.</exception>
    /// <exception cref="System.Text.Json.JsonException">Output is incompatible with the declared result.</exception>
    public TResult RequireResult() => Execution.Decision.State.Terminal.RequireOutput<TResult>();
}
