using Cohesive.Prelude;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cohesive.Adapters.AspNet;

/// <summary>Named endpoint metadata allowing a read from an independent source during startup.</summary>
public sealed class StartupReadPolicy
{
    readonly Func<bool> available;

    /// <param name="name">Display name for endpoint inspection.</param>
    /// <param name="available">Thread-safe local test of whether this read can run without
    /// any pending startup dependencies. The endpoint remains responsible for using that source.</param>
    public StartupReadPolicy(string name, Func<bool> available)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(available);
        Name = name;
        this.available = available;
    }

    /// <summary>Display name of this read policy.</summary>
    public string Name { get; }

    /// <summary>Check the independent source at request time without performing I/O.</summary>
    public bool IsAvailable => available();
}

/// <summary>Gate requests on hosted startup work while preserving the rest of the HTTP pipeline.</summary>
public static class StartupReadinessExtensions
{
    /// <summary>Return an empty 503 until all hosted <see cref="IStartupReadiness"/> contributors
    /// finish, unless a selected read has an available independent source.</summary>
    /// <remarks>Install after routing and authorization. Resolves the host's singleton services
    /// once during pipeline construction. At least one contributor must be registered.</remarks>
    public static IApplicationBuilder UseStartupReadiness(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.Use(next =>
        {
            var gates = app.ApplicationServices.GetServices<IHostedService>().OfType<IStartupReadiness>().ToArray();
            if (gates.Length == 0)
                throw new InvalidOperationException("UseStartupReadiness requires a hosted service implementing IStartupReadiness.");

            return context =>
            {
                foreach (var gate in gates)
                {
                    if (gate.IsStartupReady) continue;
                    var method = context.Request.Method;
                    if ((HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) &&
                        context.GetEndpoint()?.Metadata.GetMetadata<StartupReadPolicy>()?.IsAvailable == true)
                        break;

                    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return Task.CompletedTask;
                }
                return next(context);
            };
        });
    }

    /// <summary>Allow a GET or HEAD endpoint to run while startup is pending if its independent
    /// source is available. This never bypasses authentication or authorization.</summary>
    public static TBuilder AllowDuringStartup<TBuilder>(this TBuilder endpoint, StartupReadPolicy policy)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(policy);
        endpoint.WithMetadata(policy);
        endpoint.Finally(builder =>
        {
            var methods = builder.Metadata.OfType<IHttpMethodMetadata>().LastOrDefault()?.HttpMethods;
            if (methods is not { Count: > 0 } || methods.Any(m => !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m)))
                throw new InvalidOperationException($"Startup read policy '{policy.Name}' requires a GET or HEAD endpoint.");
            if (builder.Metadata.OfType<StartupReadPolicy>().Count() != 1)
                throw new InvalidOperationException($"Endpoint '{builder.DisplayName}' requires exactly one startup read policy.");
        });
        return endpoint;
    }
}
