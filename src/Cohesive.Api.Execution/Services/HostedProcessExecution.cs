using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Processes.Execution;

namespace Cohesive.Api.Execution.Services;

/// <summary>A typed projection over the original service decision, diagnostics and trace.</summary>
public sealed class HostedProcessExecution<TResult>
{
    internal HostedProcessExecution(ServiceOperationResult<EphemeralProcessResult> execution) => Response = execution;

    /// <summary>The original low-level response, including any rejection or execution evidence.</summary>
    public ServiceOperationResult<EphemeralProcessResult> Response { get; }

    /// <summary>Returns the declared output only for an admitted, successfully completed invocation.</summary>
    /// <exception cref="InvalidOperationException">The service rejected the call or the output is unavailable.</exception>
    /// <exception cref="OperationCanceledException">The process was cancelled.</exception>
    /// <exception cref="JsonException">The disclosed output is incompatible with the declared type.</exception>
    public TResult RequireResult()
    {
        var decision = Response.Outcome?.Decision;
        if (Response.Kind == ApiResultKind.Success)
            return (decision?.State.Terminal).RequireOutput<TResult>();
        if (decision?.Disposition == ProcessActivationDisposition.Cancelled)
            throw new OperationCanceledException("The process was cancelled.");
        var reason = decision is null ? Response.Kind.ToString() : $"{Response.Kind} ({decision.Disposition})";
        throw new InvalidOperationException($"The service returned {reason}.");
    }
}

/// <summary>Reads disclosed process outputs from either live or retained terminal evidence.</summary>
public static class ProcessOutputExtensions
{
    static readonly JsonSerializerOptions Options = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        // Generated Process expressions disclose enum constants by name, as in the HTTP terminal projection.
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Decodes a completed output without substituting a default for missing or redacted values.</summary>
    public static TResult RequireOutput<TResult>(this ExecutionTerminalOutcome? terminal)
    {
        if (terminal is null || terminal.Kind == ExecutionTerminalOutcomeKind.None)
            throw new InvalidOperationException("The process has not completed.");
        if (terminal.Kind == ExecutionTerminalOutcomeKind.Cancelled)
            throw new OperationCanceledException("The process was cancelled.");
        if (terminal.Kind != ExecutionTerminalOutcomeKind.Completed)
            throw new InvalidOperationException($"The process ended with {terminal.Kind}.");
        if (terminal.Detail?.Value?.Value is not { } output || output.Kind == ObservationValueKind.Null)
            throw new InvalidOperationException("The process returned no disclosed output.");
        return output.Deserialize<TResult>(Options) ?? throw new JsonException("The process output decoded to null.");
    }
}
