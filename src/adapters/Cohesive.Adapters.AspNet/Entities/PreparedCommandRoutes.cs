using System.Text.Json;
using Cohesive.Prelude;
using Cohesive.Storage;
using Cohesive.Model;
using Cohesive.Storage.Processes;
using Cohesive.Transitions.IR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Cohesive.Adapters.AspNet.Entities;

/// <summary>Explicit opt-in JSON route for a command already bound to storage and authorization.</summary>
public static class PreparedCommandRoutes
{
    /// <summary>Bind an enum-outcome command with typed receipt state and exhaustive rejection mappings.</summary>
    /// <typeparam name="TEntity">Stored entity.</typeparam>
    /// <typeparam name="TInput">JSON command body.</typeparam>
    /// <typeparam name="TOutcome">Closed decision codes.</typeparam>
    /// <param name="routes">Endpoint group.</param>
    /// <param name="command">Prepared, authorized direct command.</param>
    /// <param name="operationKey">Stable per invocation, reused on concurrency retries.</param>
    /// <param name="onApplied">Projects the committed or replayed snapshot and outcome.</param>
    /// <param name="codePrefix">Public problem code namespace.</param>
    /// <param name="onRejected">Classifies all outcomes at registration.</param>
    /// <param name="pattern">Optional route with an id parameter.</param>
    /// <param name="retryConflicts">Maximum additional attempts after a conditional write conflict.</param>
    /// <returns>The mapped POST route.</returns>
    /// <exception cref="ArgumentException">Required arguments or outcome classifications are invalid.</exception>
    public static RouteHandlerBuilder MapCommand<TEntity, TInput, TOutcome>(this IEndpointRouteBuilder routes,
        PreparedEntityCommand<TEntity, TInput, TOutcome> command, Func<TInput, string> operationKey,
        Func<TEntity, TOutcome, IResult> onApplied, string codePrefix,
        Action<TransitionRejectionResponses<TOutcome>> onRejected,
        string? pattern = null, int retryConflicts = 0) where TEntity : notnull where TOutcome : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(onApplied);
        ArgumentException.ThrowIfNullOrWhiteSpace(codePrefix);
        ArgumentNullException.ThrowIfNull(onRejected);
        var responses = new TransitionRejectionResponses<TOutcome>();
        onRejected(responses);
        var reject = responses.Build(codePrefix);
        var state = ObservationMaterializer.For<TEntity>(command.EntityDefinition.StateShape).Compile();
        return routes.MapCommand(command, operationKey, (_, _, result) =>
        {
            if (result.Operation?.Disposition is EntityTransitionOperationDisposition.ConcurrencyConflict
                or EntityTransitionOperationDisposition.IdentityConflict)
                return Results.Conflict();
            if (result.Receipt is not { } receipt)
                return result.Result.Failure?.Code switch
                {
                    ProcessTransitionOperationAdapterDiagnosticCodes.SubjectMissing => Results.NotFound(),
                    EntityTransitionOperationDiagnosticCodes.AuthorizationDenied => Results.StatusCode(403),
                    _ => Results.Problem()
                };
            var outcome = result.Result.RequireValue<TOutcome>();
            return receipt.Commit.DecisionKind switch
            {
                TransitionDecisionKind.Applied or TransitionDecisionKind.NoChange =>
                    onApplied(state.Materialize(receipt.Entity.Entity.Observation), outcome),
                TransitionDecisionKind.AdmissionRejected or TransitionDecisionKind.DomainRejected => reject(outcome),
                _ => Results.Problem()
            };
        }, pattern, retryConflicts);
    }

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
