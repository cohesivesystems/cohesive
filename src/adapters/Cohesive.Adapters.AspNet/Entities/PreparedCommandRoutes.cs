using System.Text.Json;
using Cohesive.Prelude;
using Cohesive.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Cohesive.Adapters.AspNet.Entities;

/// <summary>Explicit opt-in JSON route for a command already bound to storage and authorization.</summary>
public static class PreparedCommandRoutes
{
    /// <summary>Map POST under a route group. The command type determines the default route suffix.
    /// Supply an operation key from the request and a public response projection. The host owns authorization.</summary>
    public static RouteHandlerBuilder MapCommand<TEntity, TInput, TOutcome>(this IEndpointRouteBuilder routes,
        PreparedEntityCommand<TEntity, TInput, TOutcome> command, Func<TInput, string> operationKey,
        Func<string, TInput, EntityTransitionExecutionResult, IResult> respond,
        string? pattern = null, int retryConflicts = 0) where TEntity : notnull
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(operationKey);
        ArgumentNullException.ThrowIfNull(respond);
        ArgumentOutOfRangeException.ThrowIfNegative(retryConflicts);
        return routes.MapPost(pattern ?? "/{id}/" + JsonNamingPolicy.KebabCaseLower.ConvertName(typeof(TInput).Name),
            async Task<IResult> (HttpContext http, string id, [Microsoft.AspNetCore.Mvc.FromBody] TInput input) =>
            {
                if (input is null) return Results.BadRequest();
                var key = operationKey(input);
                if (string.IsNullOrWhiteSpace(key)) return Results.BadRequest();
                var context = OperationContext.Create(principal: http.User, cancellationToken: http.RequestAborted);
                for (var attempt = 0; ; attempt++)
                {
                    var result = await command.ExecuteAsync(id, input, key, context).ConfigureAwait(false);
                    if (attempt >= retryConflicts || result.Operation?.Disposition != EntityTransitionOperationDisposition.ConcurrencyConflict)
                        return respond(id, input, result);
                }
            });
    }
}
