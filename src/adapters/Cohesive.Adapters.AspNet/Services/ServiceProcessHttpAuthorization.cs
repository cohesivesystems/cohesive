using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Cohesive.Adapters.AspNet.Services;

// Host-local policy names avoid collisions between services that use the same requirement IDs.
// The canonical operation remains authoritative; no permissions are inferred from transport input.
internal static class ServiceProcessHttpAuthorization
{
    internal static AspNetAuthorizationPolicyResolver Register<TRequest, TResult, TReceipt>(IServiceCollection services,
        ServiceAcceptedProcessApi<TRequest, TResult, TReceipt> pair, IServiceInvocationAuthorization authorization) where TRequest : class
    {
        var operations = pair.Declaration.GetDefinition<ServiceDefinition>().Operations;
        var start = operations.Single(operation => operation.Id == pair.StartOperationId);
        var result = operations.Single(operation => operation.Id == pair.ResultOperationId);
        var admitStart = Register(services, pair.Start, start, authorization);
        var admitResult = Register(services, pair.Result, result, authorization);
        return (operation, requirement) => admitStart(operation, requirement) ?? admitResult(operation, requirement);
    }

    internal static AspNetAuthorizationPolicyResolver Register(IServiceCollection services, ApiEndpoint endpoint,
        ServiceOperation operation, IServiceInvocationAuthorization authorization)
    {
        var name = "cohesive.process/" + Guid.NewGuid().ToString("N");
        services.AddAuthorization();
        services.AddSingleton<IConfigureOptions<AuthorizationOptions>>(new AdmissionPolicy(name, operation, authorization));
        if (OperationContextApplicationBuilderExtensions.HasFixedIdentity(services))
            UseFixedIdentity(services);
        return (candidate, _) => candidate.Id == endpoint.Id ? name : null;
    }

    sealed class AdmissionPolicy(string name, ServiceOperation operation, IServiceInvocationAuthorization authorization)
        : IConfigureOptions<AuthorizationOptions>
    {
        public void Configure(AuthorizationOptions options) => options.AddPolicy(name,
            policy => policy.AddRequirements(new AdmissionRequirement(operation, authorization)));
    }

    sealed class AdmissionRequirement(ServiceOperation operation, IServiceInvocationAuthorization authorization)
        : AssertionRequirement(async context => context.Resource is HttpContext http &&
            await authorization.AdmitAsync(http.RequestServices.GetRequiredService<OperationContext>(), operation)
                .ConfigureAwait(false) is not null);

    // A fixed identity has no authentication scheme of its own. Preserve an explicit
    // host result handler, and delegate unrelated policies and configured challenges.
    internal static void UseFixedIdentity(IServiceCollection services)
    {
        if (!services.Any(item => !item.IsKeyedService && item.ImplementationInstance is AdmissionPolicy))
            return;
        var current = services.LastOrDefault(d => !d.IsKeyedService && d.ServiceType == typeof(IAuthorizationMiddlewareResultHandler));
        if (current?.ImplementationType == typeof(AuthorizationMiddlewareResultHandler))
            services[services.IndexOf(current)] = ServiceDescriptor.Transient<IAuthorizationMiddlewareResultHandler, FixedIdentityResultHandler>();
    }

    sealed class FixedIdentityResultHandler : IAuthorizationMiddlewareResultHandler
    {
        readonly AuthorizationMiddlewareResultHandler standard = new();

        public Task HandleAsync(RequestDelegate next, HttpContext http, AuthorizationPolicy policy,
            PolicyAuthorizationResult result) =>
            result.Challenged && policy.AuthenticationSchemes.Count == 0 &&
                policy.Requirements.Any(requirement => requirement is AdmissionRequirement)
                ? ChallengeAsync(next, http, policy, result)
                : standard.HandleAsync(next, http, policy, result);

        async Task ChallengeAsync(RequestDelegate next, HttpContext http, AuthorizationPolicy policy,
            PolicyAuthorizationResult result)
        {
            var schemes = http.RequestServices.GetService<IAuthenticationSchemeProvider>();
            if (schemes is null || await schemes.GetDefaultChallengeSchemeAsync().ConfigureAwait(false) is null)
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
            else
                await standard.HandleAsync(next, http, policy, result).ConfigureAwait(false);
        }
    }
}
