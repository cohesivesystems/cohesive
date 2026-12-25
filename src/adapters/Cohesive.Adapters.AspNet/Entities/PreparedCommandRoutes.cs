using System.Text.Json;
using Cohesive.Prelude;
using Cohesive.Storage;
using Cohesive.Model;
using Cohesive.Storage.Processes;
using Cohesive.Transitions.IR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Entities;

/// <summary>Explicit opt-in POST routes for a command already bound to storage and authorization.</summary>
public static class PreparedCommandRoutes
{
    /// <summary>Bind an enum-outcome command with typed receipt state and exhaustive rejection mappings.</summary>
    /// <typeparam name="TEntity">Stored entity.</typeparam>
    /// <typeparam name="TInput">JSON command body or Unit for a bodyless route.</typeparam>
    /// <typeparam name="TOutcome">Closed decision codes.</typeparam>
    /// <param name="routes">Endpoint group.</param>
    /// <param name="command">Prepared, authorized direct command.</param>
    /// <param name="operationKey">Stable per invocation, reused on concurrency retries.</param>
    /// <param name="onApplied">Projects the committed or replayed snapshot and outcome.</param>
    /// <param name="codePrefix">Public problem code namespace.</param>
    /// <param name="onRejected">Classifies all outcomes at registration.</param>
    /// <param name="pattern">Route with an id parameter. Required for Unit.</param>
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
        return routes.MapCommand(command, operationKey, Project(command, onApplied, (_, outcome) => reject(outcome)),
            pattern, retryConflicts);
    }

    /// <summary>Map a bodyless POST to a parameterless command. Only the route supplies the subject.</summary>
    /// <typeparam name="TEntity">Stored entity.</typeparam>
    /// <typeparam name="TOutcome">Typed command outcome.</typeparam>
    /// <param name="routes">Endpoint group.</param>
    /// <param name="pattern">Route containing an id parameter.</param>
    /// <param name="command">Prepared, authorized command.</param>
    /// <param name="operationKey">Read or generate the invocation key once per HTTP request.</param>
    /// <param name="onApplied">Project the committed or replayed snapshot and outcome.</param>
    /// <param name="onRejected">Project the subject ID and typed rejection, including idempotent refusals.</param>
    /// <param name="retryConflicts">Maximum additional attempts for conditional write conflicts.</param>
    /// <returns>The mapped POST without request body metadata.</returns>
    /// <exception cref="ArgumentException">An argument is missing or the retry count is negative.</exception>
    public static RouteHandlerBuilder MapCommand<TEntity, TOutcome>(this IEndpointRouteBuilder routes,
        string pattern, PreparedEntityCommand<TEntity, Unit, TOutcome> command,
        Func<HttpContext, string> operationKey, Func<TEntity, TOutcome, IResult> onApplied,
        Func<string, TOutcome, IResult> onRejected, int retryConflicts = 0) where TEntity : notnull
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(operationKey);
        ArgumentNullException.ThrowIfNull(onApplied);
        ArgumentNullException.ThrowIfNull(onRejected);
        ArgumentOutOfRangeException.ThrowIfNegative(retryConflicts);
        return MapBodyless(routes, pattern, command, operationKey, Project(command, onApplied, onRejected), retryConflicts);
    }

    static Func<string, TInput, EntityTransitionExecutionResult, IResult> Project<TEntity, TInput, TOutcome>(
        PreparedEntityCommand<TEntity, TInput, TOutcome> command, Func<TEntity, TOutcome, IResult> onApplied,
        Func<string, TOutcome, IResult> onRejected) where TEntity : notnull
    {
        var state = ObservationMaterializer.For<TEntity>(command.EntityDefinition.StateShape).Compile();
        return (id, _, result) =>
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
                TransitionDecisionKind.AdmissionRejected or TransitionDecisionKind.DomainRejected => onRejected(id, outcome),
                _ => Results.Problem()
            };
        };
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
        if (typeof(TInput) == typeof(Unit))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
            return MapBodyless(routes, pattern, command, _ => operationKey(default!), respond, retryConflicts);
        }
        return routes.MapPost(pattern ?? "/{id}/" + JsonNamingPolicy.KebabCaseLower.ConvertName(typeof(TInput).Name),
            (HttpContext http, string id, [Microsoft.AspNetCore.Mvc.FromBody] TInput input) =>
                input is null ? Task.FromResult(Results.BadRequest()) :
                    Execute(http, id, input, operationKey(input), command, respond, retryConflicts));
    }

    // Both entry points bind only Unit here. No body parameter or JSON metadata reaches ASP.NET.
    static RouteHandlerBuilder MapBodyless<TEntity, TInput, TOutcome>(IEndpointRouteBuilder routes,
        string pattern, PreparedEntityCommand<TEntity, TInput, TOutcome> command,
        Func<HttpContext, string> operationKey, Func<string, TInput, EntityTransitionExecutionResult, IResult> respond,
        int retryConflicts) where TEntity : notnull =>
        routes.MapPost(pattern, (HttpContext http, [Microsoft.AspNetCore.Mvc.FromRoute] string id) =>
            Execute(http, id, default!, operationKey(http), command, respond, retryConflicts));

    static async Task<IResult> Execute<TEntity, TInput, TOutcome>(HttpContext http, string id, TInput input,
        string key, PreparedEntityCommand<TEntity, TInput, TOutcome> command,
        Func<string, TInput, EntityTransitionExecutionResult, IResult> respond, int retryConflicts) where TEntity : notnull
    {
        if (string.IsNullOrWhiteSpace(key)) return Results.BadRequest();
        var context = http.RequestServices.GetService<OperationContext>()
            ?? OperationContext.Create(principal: http.User, cancellationToken: http.RequestAborted);
        for (var attempt = 0; ; attempt++)
        {
            var result = await command.ExecuteAsync(id, input, key, context).ConfigureAwait(false);
            if (attempt >= retryConflicts || result.Operation?.Disposition != EntityTransitionOperationDisposition.ConcurrencyConflict)
                return respond(id, input, result);
        }
    }
}
