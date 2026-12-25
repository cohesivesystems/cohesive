namespace Cohesive.Prelude;

/// <summary>A stable diagnostic emitted by an SDK validator. The message must be safe to report.</summary>
public interface IPreparationDiagnostic
{
    /// <summary>Machine-readable identity independent of the message.</summary>
    string Code { get; }
    /// <summary>Actionable description without runtime secrets.</summary>
    string Message { get; }
}

/// <summary>An invalid binding argument with a stable preparation diagnostic.</summary>
public sealed class PreparationArgumentException(string code, string message, string parameter)
    : ArgumentException(message, parameter), IPreparationDiagnostic
{
    /// <inheritdoc/>
    public string Code { get; } = code;
}

/// <summary>Common boundary for failed preparation, with stable phase and diagnostic identity.</summary>
/// <param name="phase">Preparation phase that failed.</param>
/// <param name="code">Stable machine-readable failure code.</param>
/// <param name="message">Human-readable explanation; derived types retain original compiler evidence.</param>
/// <param name="innerException">Original failure retained in the standard exception chain.</param>
public abstract class PreparationException(string phase, string code, string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException), IPreparationDiagnostic
{
    /// <summary>Failed preparation phase.</summary>
    public string Phase { get; } = phase;
    /// <summary>Stable preparation failure code.</summary>
    public string Code { get; } = code;
}
