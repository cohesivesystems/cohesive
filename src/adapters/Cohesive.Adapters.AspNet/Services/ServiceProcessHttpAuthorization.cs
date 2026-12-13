using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

// Host-local policy names avoid collisions between services that use the same requirement IDs.
// The canonical operation remains authoritative; no permissions are inferred from transport input.
/// <summary>ASP.NET policies for an accepted process and its result endpoint.</summary>
public static class ServiceProcessHttpAuthorization
{
    /// <summary>Registers separate admission and read policies using the service's own authorization.</summary>
    /// <remarks>Use the returned resolver only with this pair and the same authorization on its runtime.
    /// Initialize the trusted request OperationContext before authorization. The host remains responsible
    /// for authentication and challenge/forbid handling. No claims are synthesized or replaced.</remarks>
    /// <returns>The resolver to pass to MapServiceAcceptedProcess.</returns>
    public static AspNetAuthorizationPolicyResolver AddAcceptedProcessAuthorization<TRequest, TResult, TReceipt>(
        this IServiceCollection services,
        ServiceAcceptedProcessApi<TRequest, TResult, TReceipt> pair, IServiceInvocationAuthorization authorization) where TRequest : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(pair);
        ArgumentNullException.ThrowIfNull(authorization);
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
