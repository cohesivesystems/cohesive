using Cohesive.Cli;
using Cohesive.Prelude;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

/// <summary>Runs checks on a dedicated invocation before starting the HTTP host.</summary>
public static class WebApplicationPreflightExtensions
{
    /// <summary>Run only for the exact CLI argument. On that path dispose the host, set the exit code and return true.</summary>
    /// <remarks>Return from the application when true. Use only side-effect-free registration and validation callbacks.</remarks>
    /// <param name="app">Built host, before migrations, normal endpoint mapping or hosted services.</param>
    /// <param name="args">Application command line.</param>
    /// <param name="configure">Declare expected services independently of registrations present in the container.</param>
    /// <param name="cancellationToken">Cancels evaluation.</param>
    /// <exception cref="InvalidOperationException">No checks were declared.</exception>
    public static async Task<bool> RunPreflightAsync(this WebApplication app, string[] args,
        Action<WebApplicationPreflight> configure, CancellationToken cancellationToken = default)
    {
        if (args is not [ApplicationPreflight.Argument])
            return false;
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(configure);
        await using (app)
        {
            var plan = new WebApplicationPreflight(app);
            configure(plan);
            Environment.ExitCode = await plan.Checks.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        return true;
    }
}

/// <summary>Single-use preflight plan for a host. Mapping uses the same API path as startup.</summary>
public sealed class WebApplicationPreflight
{
    readonly WebApplication app;

    /// <summary>Build once. On a check invocation, include registration failures in the report and return null.</summary>
    /// <remarks>Put service construction inside build. Registration and validation must be side-effect-free.
    /// On ordinary invocations the caller owns the application and build failures propagate unchanged.</remarks>
    public static async Task<WebApplication?> BuildAsync(string[] args, Func<WebApplication> build,
        Action<WebApplicationPreflight> configure, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(build);
        ArgumentNullException.ThrowIfNull(configure);
        if (args is not [ApplicationPreflight.Argument])
            return build();

        cancellationToken.ThrowIfCancellationRequested();
        WebApplication app;
        try { app = build(); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            Environment.ExitCode = ApplicationPreflight.ReportRegistrationFailure(error);
            return null;
        }
        await app.RunPreflightAsync(args, configure, cancellationToken).ConfigureAwait(false);
        return null;
    }


    /// <summary>Build a plan against an unstarted application. The caller owns the host.</summary>
    public WebApplicationPreflight(WebApplication app)
    {
        this.app = app ?? throw new ArgumentNullException(nameof(app));
        foreach (var check in app.Services.GetServices<HostPreparationCheck>())
            Checks.Add(check.Name, _ =>
            {
                check.Validate();
                return Task.CompletedTask;
            });
    }

    /// <summary>Underlying plan for adding custom steps or evaluating without writing a CLI report.</summary>
    public ApplicationPreflight Checks { get; } = new();

    /// <summary>Prepare and map one expected service group, reporting a missing registration by binding type.</summary>
    public WebApplicationPreflight Service<TBindings>(string name) where TBindings : ApiBindingModel
    {
        Checks.Add(name, ct => ServiceApiDependencyInjection.MapServicesCore<TBindings>(app, preflight: true, ct));
        return this;
    }

    /// <summary>Resolve an expected service during evaluation and validate it without starting the host.</summary>
    public WebApplicationPreflight Validate<T>(string name, Func<T, CancellationToken, Task> validate) where T : class
    {
        ArgumentNullException.ThrowIfNull(validate);
        Checks.Add(name, ct => validate(app.Services.GetService<T>() ?? throw new MissingRegistration(typeof(T)), ct));
        return this;
    }

    /// <summary>Resolve each expected keyed worker and separately check its schema on the same instance.</summary>
    /// <remarks>Each key names a step. Its dependent key.schema step skips only if that worker could not bind.</remarks>
    /// <exception cref="ArgumentException">No keys were given or a step name is invalid or repeated.</exception>
    public WebApplicationPreflight Workers<T>(IReadOnlyList<string> keys, Func<T, CancellationToken, Task> schema) where T : class
    {
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(schema);
        if (keys.Count == 0)
            throw new ArgumentException("Specify at least one expected worker.", nameof(keys));
        foreach (var key in keys)
        {
            T? worker = null;
            Checks.Add(key, _ =>
            {
                worker = app.Services.GetKeyedService<T>(key) ?? throw new MissingRegistration(typeof(T), key);
                return Task.CompletedTask;
            }).Add(key + ".schema", ct => schema(worker!, ct), requires: key);
        }
        return this;
    }
}

internal sealed class MissingRegistration(Type service, string? key = null)
    : PreparationException("registration", "services.missingRegistration",
        key is null ? $"Register {service.Name} before building the host." : $"Register {service.Name} with key '{key}'.");
