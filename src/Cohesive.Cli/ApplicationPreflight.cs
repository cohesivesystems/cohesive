using System.Text.Json;

namespace Cohesive.Cli;

/// <summary>One named check. Status is passed, failed, or skipped because an earlier prerequisite failed.</summary>
public sealed record PreflightResult(string Name, string Status, string? Code = null, string? Message = null);

/// <summary>Application-owned, ordered checks for a trusted host. Register only side-effect-free probes.</summary>
/// <remarks>Use the same bindings and validators as production. No service or database is discovered implicitly.
/// Prepare on one thread. Execute before host startup, migrations or worker dispatch.</remarks>
public sealed class ApplicationPreflight
{
    /// <summary>Dedicated application argument passed by cohesive check.</summary>
    public const string Argument = "--cohesive-check";

    /// <summary>Prefix identifying the single versioned JSON report among host log lines.</summary>
    public const string ReportPrefix = "cohesive.check/v1 ";

    sealed record Step(string Name, Func<CancellationToken, Task> Validate, string? Requires);
    readonly List<Step> steps = [];

    /// <summary>Add a named probe, optionally dependent on one earlier step.</summary>
    /// <exception cref="ArgumentException">Name is empty, repeated or the prerequisite is unknown.</exception>
    public ApplicationPreflight Add(string name, Func<CancellationToken, Task> validate, string? requires = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(validate);
        if (steps.Any(step => step.Name == name))
            throw new ArgumentException($"Duplicate check '{name}'.", nameof(name));
        if (requires is not null && !steps.Any(step => step.Name == requires))
            throw new ArgumentException($"Unknown prerequisite '{requires}' for '{name}'.", nameof(requires));
        steps.Add(new(name, validate, requires));
        return this;
    }

    /// <summary>Run all independent checks. Retain typed preparation codes and suppress unexpected exception details.</summary>
    /// <exception cref="InvalidOperationException">No checks were declared.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled evaluation.</exception>
    public async Task<IReadOnlyList<PreflightResult>> EvaluateAsync(CancellationToken cancellationToken = default)
    {
        if (steps.Count == 0)
            throw new InvalidOperationException("Declare at least one preflight check.");
        var results = new List<PreflightResult>(steps.Count);
        var passed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (step.Requires is { } prerequisite && !passed.Contains(prerequisite))
            {
                results.Add(new(step.Name, "skipped", "check.prerequisite", $"Requires '{prerequisite}'."));
                continue;
            }
            try
            {
                await step.Validate(cancellationToken).ConfigureAwait(false);
                passed.Add(step.Name);
                results.Add(new(step.Name, "passed"));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                var code = ex is PreparationException preparation ? preparation.Code : ex.GetType().Name;
                var message = ex is PreparationException or ArgumentException or NotSupportedException
                    ? ex.Message : "Check the host configuration and dependency availability.";
                results.Add(new(step.Name, "failed", code, message));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return results.AsReadOnly();
    }

    /// <summary>Emit the application report and return its process exit code. Pass it through unchanged.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var results = await EvaluateAsync(cancellationToken).ConfigureAwait(false);
        Console.WriteLine(ReportPrefix + JsonSerializer.Serialize(results, JsonSerializerOptions.Web));
        return results.All(result => result.Status == "passed") ? 0 : 1;
    }
}
