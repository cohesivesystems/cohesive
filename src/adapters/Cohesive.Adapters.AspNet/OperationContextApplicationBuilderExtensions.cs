using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cohesive.Adapters.AspNet;

/// <summary>
/// Registers and initializes <see cref="OperationContext"/> instances for ASP.NET Core requests.
/// </summary>
/// <remarks>
/// Call <see cref="AddRequestOperationContext(IServiceCollection)"/> during service registration and
/// <see cref="UseRequestOperationContext(IApplicationBuilder)"/> before endpoints or middleware that
/// resolve <see cref="OperationContext"/> from dependency injection.
/// </remarks>
public static class OperationContextApplicationBuilderExtensions
{
    static readonly object RequestOperationContextKey = new();

    /// <summary>Attaches one explicitly supplied identity to every request in this host.</summary>
    /// <param name="services">Host-owned service collection.</param>
    /// <param name="identity">Immutable identity and grants selected by the caller.</param>
    /// <returns>The same collection.</returns>
    /// <remarks>This is not authentication. Intended for explicit local/test hosts or a trusted fixed
    /// service identity. It cannot be combined with request identity resolution or another fixed identity.
    /// No actor, tenant, grant, or permissive default is invented by this registration.</remarks>
    /// <exception cref="ArgumentNullException">Services or identity is null.</exception>
    /// <exception cref="InvalidOperationException">A fixed or resolved identity registration already exists.</exception>
    public static IServiceCollection AddFixedRequestIdentity(this IServiceCollection services,
        Cohesive.Identity.IdentityContext identity)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(identity);
        RequireNoFixedIdentity(services);
        if (services.Any(d => d.ImplementationType == typeof(Identity.RequestIdentityContextEnricher)))
            throw new InvalidOperationException("Fixed and resolved request identities cannot be combined.");
        services.AddSingleton<IHttpOperationContextEnricher>(new FixedIdentityEnricher(identity));
        Services.ServiceProcessHttpAuthorization.UseFixedIdentity(services);
        return services;
    }

    internal static bool HasFixedIdentity(IServiceCollection services) =>
        services.Any(d => !d.IsKeyedService && d.ImplementationInstance is FixedIdentityEnricher);

    internal static void RequireNoFixedIdentity(IServiceCollection services)
    {
        if (HasFixedIdentity(services))
            throw new InvalidOperationException("A fixed request identity is already registered.");
    }

    internal static bool SuppliesIdentity(IHttpOperationContextEnricher enricher) =>
        enricher is FixedIdentityEnricher or Identity.RequestIdentityContextEnricher;

    sealed class FixedIdentityEnricher(Cohesive.Identity.IdentityContext identity) : IHttpOperationContextEnricher
    {
        // Only the fixed host identity is shareable. Never cache a request context.
        internal ImmutableDictionary<string, object?> Items { get; } =
            ImmutableDictionary<string, object?>.Empty.Add(Cohesive.Identity.OperationContextIdentityExtensions.IdentityContextItemKey, identity);

        public ValueTask<OperationContext> EnrichAsync(HttpContext httpContext, OperationContext context) =>
            ValueTask.FromResult(Cohesive.Identity.OperationContextIdentityExtensions.WithIdentityContext(context, identity));
    }

    /// <summary>
    /// Registers request-scoped <see cref="OperationContext"/> access for ASP.NET Core.
    /// </summary>
    /// <param name="services">Service collection to update.</param>
    /// <returns>The same service collection for fluent registration.</returns>
    /// <remarks>
    /// The scoped <see cref="OperationContext"/> is read from the current <see cref="HttpContext"/>.
    /// Requests must pass through <see cref="UseRequestOperationContext(IApplicationBuilder)"/> before
    /// components attempt to resolve the context.
    /// </remarks>
    public static IServiceCollection AddRequestOperationContext(this IServiceCollection services) =>
        services.AddRequestOperationContext(registerHttpContextAccessor: true);

    /// <summary>Registers request operation contexts with optional ambient HTTP access.</summary>
    /// <param name="services">The host's service collection.</param>
    /// <param name="registerHttpContextAccessor">When false, bind the context directly to the request's
    /// service scope. This does not remove an accessor registered by another component.</param>
    /// <returns>The same service collection.</returns>
    /// <remarks>Use false only when consumers resolve <see cref="OperationContext"/> from request services.
    /// Independent service scopes cannot recover the request this way. The ambient
    /// <see cref="IOperationContextAccessor"/> still flows across awaits in either mode.</remarks>
    public static IServiceCollection AddRequestOperationContext(this IServiceCollection services, bool registerHttpContextAccessor)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddCohesiveOperationContext();
        if (registerHttpContextAccessor)
        {
            services.AddHttpContextAccessor();
            services.TryAddScoped(static sp =>
            {
                var http = sp.GetRequiredService<IHttpContextAccessor>().HttpContext
                    ?? throw new InvalidOperationException("OperationContext is only available during an active HTTP request.");
                return Current(http) ?? throw MissingContext();
            });
        }
        else
        {
            services.TryAddScoped<RequestBinding>();
            services.TryAddScoped(static sp => sp.GetRequiredService<RequestBinding>().Context ?? throw MissingContext());
        }
        return services;
    }

    static OperationContext? Current(HttpContext http) =>
        http.Items.TryGetValue(RequestOperationContextKey, out var existing) ? existing as OperationContext : null;

    static InvalidOperationException MissingContext() =>
        new($"{nameof(OperationContext)} has not been initialized for this request. Ensure {nameof(UseRequestOperationContext)} is registered before endpoints that resolve {nameof(OperationContext)}.");

    // A nested ambient push must not change the context returned by request DI.
    // Keep only the enriched value, never the mutable HTTP context.
    sealed class RequestBinding
    {
        OperationContext? current;

        internal OperationContext? Context => Volatile.Read(ref current);

        internal void Bind(OperationContext context)
        {
            var prior = Interlocked.CompareExchange(ref current, context, null);
            if (prior is not null && !ReferenceEquals(prior, context))
                throw new InvalidOperationException("A request service scope cannot be shared across requests.");
        }
    }

    /// <summary>
    /// Adds middleware that creates, enriches, stores, and pushes the request <see cref="OperationContext"/>.
    /// </summary>
    /// <param name="app">Application builder to update.</param>
    /// <returns>The same application builder for fluent middleware registration.</returns>
    /// <remarks>
    /// The middleware seeds the context from the current ASP.NET principal, activity trace context, and
    /// request-aborted cancellation token, then applies registered <see cref="IHttpOperationContextEnricher"/>
    /// services before invoking the next middleware.
    /// </remarks>
    public static IApplicationBuilder UseRequestOperationContext(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<RequestOperationContextMiddleware>();
    }

    // Only install this feature when DefaultHttpContext would synthesize its
    // anonymous user. A later sign-in replaces User without changing the snapshot.
    sealed class AnonymousFeature(OperationContext.AnonymousPrincipal snapshot) : IHttpAuthenticationFeature
    {
        ClaimsPrincipal? replacement;
        OperationContext.AnonymousPrincipal? initial = snapshot;

        public ClaimsPrincipal? User
        {
            get => initial?.Value ?? replacement;
            set
            {
                replacement = value;
                initial = null;
            }
        }
    }

    static async ValueTask<OperationContext> CreateOperationContextAsync(IServiceProvider services, HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(httpContext);
        var factory = services.GetRequiredService<IOperationContextFactory>();
        var enrichers = services.GetServices<IHttpOperationContextEnricher>();
        // The default factory starts with empty items. A sole fixed identity can
        // seed them directly. Custom factories and enricher chains keep their
        // original item comparers, ordering and per-request enrichment.
        if (factory is AmbientOperationContextAccessor ambient &&
            enrichers is IHttpOperationContextEnricher[] and [FixedIdentityEnricher fixedIdentity])
        {
            if (httpContext is DefaultHttpContext && httpContext.Features.Get<IHttpAuthenticationFeature>() is null)
            {
                var snapshot = new OperationContext.AnonymousPrincipal();
                httpContext.Features.Set<IHttpAuthenticationFeature>(new AnonymousFeature(snapshot));
                return ambient.CreateAnonymous(snapshot, Activity.Current?.Context, fixedIdentity.Items, httpContext.RequestAborted);
            }

            return factory.Create(httpContext.User, Activity.Current?.Context, fixedIdentity.Items, httpContext.RequestAborted);
        }

        var context = factory.Create(
            principal: httpContext.User,
            traceContext: Activity.Current?.Context,
            cancellationToken: httpContext.RequestAborted
            );

        foreach (var enricher in enrichers)
            context = await enricher.EnrichAsync(httpContext, context).ConfigureAwait(false);

        return context;
    }

    sealed class RequestOperationContextMiddleware(RequestDelegate next)
    {
        public async Task InvokeAsync(HttpContext httpContext, IOperationContextScopeFactory scopeFactory)
        {
            var operationContext = Current(httpContext)
                ?? await CreateOperationContextAsync(httpContext.RequestServices, httpContext).ConfigureAwait(false);
            httpContext.RequestServices.GetService<RequestBinding>()?.Bind(operationContext);
            httpContext.Items[RequestOperationContextKey] = operationContext;
            var ambient = scopeFactory as AmbientOperationContextAccessor;
            using var scope = ambient is null ? default : ambient.Enter(operationContext);
            using var customScope = ambient is null ? scopeFactory.Push(operationContext) : null;
            try
            {
                await next(httpContext).ConfigureAwait(false);
            }
            catch (Cohesive.Identity.MembershipUnavailableException) when (!httpContext.Response.HasStarted)
            {
                httpContext.Response.Clear();
                httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            }
        }
    }
}

/// <summary>
/// Enriches an ASP.NET request operation context before it is exposed through dependency injection.
/// </summary>
public interface IHttpOperationContextEnricher
{
    /// <summary>
    /// Returns an enriched operation context for the current HTTP request.
    /// </summary>
    /// <param name="httpContext">Current ASP.NET HTTP context.</param>
    /// <param name="context">Operation context built so far.</param>
    /// <returns>The operation context to expose for the request.</returns>
    ValueTask<OperationContext> EnrichAsync(
        HttpContext httpContext,
        OperationContext context
        );
}
