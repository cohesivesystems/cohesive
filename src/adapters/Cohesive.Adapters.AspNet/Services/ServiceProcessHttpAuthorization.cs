using Cohesive.Api;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

// Host-local policy names avoid collisions between services that use the same requirement IDs.
// The canonical operation remains authoritative; no permissions are inferred from transport input.
internal static class ServiceProcessHttpAuthorization
{
    // Resolve both operations before publishing either route. A shared requirement ID may select
    // different policies on admission and polling. Only policy names are retained, never decisions.
    internal static AspNetAuthorizationPolicyResolver? Prepare<TRequest, TResult, TReceipt>(
        ServiceAcceptedProcessApi<TRequest, TResult, TReceipt> pair, AspNetAuthorizationPolicyResolver? resolver)
        where TRequest : class
    {
        var start = pair.Start.Operation;
        var result = pair.Result.Operation;
        if (start.AuthorizationRequirements.Count == 0 && result.AuthorizationRequirements.Count == 0) return null;

        Dictionary<(ApiOperation, ApiAuthorizationRequirement), string> names = [];
        Resolve(start);
        Resolve(result);
        return (operation, requirement) => names.GetValueOrDefault((operation, requirement));

        void Resolve(ApiOperation operation)
        {
            foreach (var requirement in operation.AuthorizationRequirements)
            {
                var name = resolver?.Invoke(operation, requirement);
                if (string.IsNullOrWhiteSpace(name))
                    throw ServiceImplementationPlan.Error("services.api.authorizationPolicyMissing",
                        $"Operation '{operation.Id}' requires an ASP.NET policy for '{requirement.Id}'. " +
                        "Supply authorizationPolicyResolver for the linked command and result.");
                names.Add((operation, requirement), name.Trim());
            }
        }
    }

    internal static AspNetAuthorizationPolicyResolver Register<TRequest, TResult, TReceipt>(IServiceCollection services,
        ServiceAcceptedProcessApi<TRequest, TResult, TReceipt> pair, IServiceInvocationAuthorization authorization) where TRequest : class
    {
        var operations = pair.Declaration.GetDefinition<ServiceDefinition>().Operations;
        var start = operations.Single(operation => operation.Id == pair.StartOperationId);
        var result = operations.Single(operation => operation.Id == pair.ResultOperationId);
        var prefix = "cohesive.process/" + Guid.NewGuid().ToString("N");
        var startPolicy = prefix + "/start";
        var resultPolicy = prefix + "/result";
        services.AddAuthorization(options =>
        {
            options.AddPolicy(startPolicy, policy => policy.RequireAssertion(context => Admit(context.Resource, start)));
            options.AddPolicy(resultPolicy, policy => policy.RequireAssertion(context => Admit(context.Resource, result)));
        });
        return (operation, _) => operation.Id == pair.Start.Id ? startPolicy
            : operation.Id == pair.Result.Id ? resultPolicy : null;

        async Task<bool> Admit(object? resource, ServiceOperation operation) => resource is HttpContext http
            && await authorization.AdmitAsync(http.RequestServices.GetRequiredService<OperationContext>(), operation).ConfigureAwait(false) is not null;
    }
}
