using Cohesive.Api.Services;
using Cohesive.Execution;
using Cohesive.Model;
using Cohesive.Api.Execution.Services;
using Cohesive.Identity;
using Cohesive.Prelude;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

/// <summary>Endpoint metadata for inspection without executing the command.</summary>
/// <param name="Service">Canonical Service declaration.</param>
/// <param name="Process">Exact bound process.</param>
public sealed record AtomicPostDocuments(ExecutionDefinitionDocument Service, ExecutionDefinitionDocument Process) : IExecutionDocumentSource
{
    /// <inheritdoc/>
    public IReadOnlyList<ExecutionDefinitionDocument> ExecutionDocuments => [Service, Process];
}

/// <summary>Direct subject routes for prepared atomic commands owned by an ASP.NET host.</summary>
public static class AtomicHttp
{
    /// <summary>Map a bodyless POST using the enriched request context and one route ID.
    /// Admission precedes invocation. Row and query policies remain the binding's responsibility.</summary>
    /// <typeparam name="T">Closed set of terminal outcomes.</typeparam>
    /// <param name="endpoints">Host routes with request operation context middleware.</param>
    /// <param name="pattern">POST pattern with a required string parameter named id.</param>
    /// <param name="execute">Prepared command invocation.</param>
    /// <param name="admit">Host admission check against the current identity and subject.</param>
    /// <param name="respond">Exhaustive outcome rules, configured once during registration.</param>
    /// <returns>The route for adding endpoint conventions and policies.</returns>
    /// <exception cref="ArgumentException">A required declaration is absent, invalid or incomplete.</exception>
    public static IEndpointConventionBuilder MapAtomicPost<T>(this IEndpointRouteBuilder endpoints, string pattern,
        Func<OperationContext, string, ValueTask<AtomicProcessExecution<T>>> execute,
        Func<OperationContext, string, ValueTask<bool>> admit, Action<AtomicHttpResponses<T>> respond)
        where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(execute);
        ArgumentNullException.ThrowIfNull(admit);
        ArgumentNullException.ThrowIfNull(respond);
        if (RoutePatternFactory.Parse(pattern).Parameters is not [{ Name: "id", IsOptional: false, IsCatchAll: false, Default: null }])
            throw new ArgumentException("An atomic subject route requires exactly one {id}.", nameof(pattern));
        var rules = new AtomicHttpResponses<T>();
        respond(rules);
        var resolve = rules.Freeze();
        return Map(endpoints, pattern, execute, admit, resolve, null);
    }

    /// <summary>
    /// Publish a fingerprinted Service under request admission. A rejected strict Transition or a singleton
    /// cardinality mismatch rolls back and returns HTTP 409 with conflictCode. Returning the conflict enum
    /// normally commits and also returns 409. An explicit process.Fail(conflict) rolls back and propagates
    /// a failed terminal to the host through RequireResult. Only projected outcomes run the post-commit read.
    /// A failed read cannot roll back committed writes.
    /// </summary>
    /// <typeparam name="T">Closed enum without aliases.</typeparam>
    /// <param name="endpoints">Host routes.</param>
    /// <param name="pattern">Absolute POST route with one id segment.</param>
    /// <param name="command">Bound string-input process.</param>
    /// <param name="operation">Stable service operation ID.</param>
    /// <param name="revision">Service revision independent of the process.</param>
    /// <param name="policy">Admission binding ID.</param>
    /// <param name="admit">Request policy implementation.</param>
    /// <param name="missing">Optional absent decision.</param>
    /// <param name="conflict">Business refusal returned as a completed result.</param>
    /// <param name="conflictCode">Error code for refusal and recognized rollbacks.</param>
    /// <param name="projection">Stable post-commit read name.</param>
    /// <param name="read">Host implementation returning an explicit status.</param>
    /// <param name="statuses">Possible read statuses.</param>
    /// <param name="projected">Decisions requiring the read.</param>
    /// <returns>Route with paired Service and Process metadata.</returns>
    /// <exception cref="ArgumentException">Invalid or incomplete declaration.</exception>
    public static IEndpointConventionBuilder MapAtomicPost<T>(this IEndpointRouteBuilder endpoints, string pattern,
        IPreparedAtomicProcess<string, T> command, string operation, string revision, string policy,
        Func<OperationContext, string, ValueTask<bool>> admit, T? missing, T conflict, string conflictCode,
        string projection, Func<string, CancellationToken, Task<IResult>> read, int[] statuses, params T[] projected)
        where T : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(admit);
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(projected);
        var process = command.Document;
        var post = new ServiceAtomicPostOperation(operation, process.Reference,
            new(ProcessExecutionLifetime.Ephemeral, ServiceProcessCompletion.Terminal, command.Timeout),
            pattern, missing?.ToString(), conflict.ToString(), conflictCode, projection,
            [.. projected.Select(x => x.ToString())], [.. statuses], [new(policy)]);
        var names = post.Projected.Append(post.Conflict).ToHashSet(StringComparer.Ordinal);
        if (post.Missing != null) names.Add(post.Missing);
        if (!names.SetEquals(Enum.GetNames<T>()))
            throw new ArgumentException("Map every named enum value exactly once, without aliases.", nameof(projected));
        var document = ServiceDefinitionDocuments.Create(new(operation), new(revision), new([post]),
            process.Metadata.Provenance);
        return Map(endpoints, post.Route, command.ExecuteAsync, admit, Resolve, post)
            .WithMetadata(new AtomicPostDocuments(document, process));

        async Task<IResult> Resolve(AtomicProcessExecution<T> execution, string id, CancellationToken token)
        {
            IResult Refuse(int status) => Results.Json(new { code = post.ConflictCode }, statusCode: status);
            if (execution.IsTransitionRejected) return Refuse(post.TransitionRejectedStatus);
            if (execution.IsCardinalityMismatch) return Refuse(post.CardinalityMismatchStatus);
            var decision = execution.RequireResult().ToString();
            if (decision == post.Missing) return Results.StatusCode(post.MissingStatus);
            if (decision == post.Conflict) return Refuse(post.ConflictStatus);
            if (!post.Projected.Contains(decision)) throw new InvalidOperationException("Unknown terminal result.");
            var result = await read(id, token);
            if (result is not IStatusCodeHttpResult { StatusCode: int status } || !post.ProjectionStatuses.Contains(status))
                throw new InvalidOperationException($"Undeclared HTTP response from '{post.Projection}' after commit.");
            return result;
        }
    }

    static IEndpointConventionBuilder Map<T>(IEndpointRouteBuilder endpoints, string pattern,
        Func<OperationContext, string, ValueTask<AtomicProcessExecution<T>>> execute,
        Func<OperationContext, string, ValueTask<bool>> admit,
        Func<AtomicProcessExecution<T>, string, CancellationToken, Task<IResult>> resolve, ServiceAtomicPostOperation? post)
        where T : struct, Enum
    {
        return endpoints.MapPost(pattern, (RequestDelegate)Invoke);

        async Task Invoke(HttpContext http)
        {
            var context = http.RequestServices.GetRequiredService<OperationContext>();
            if (!context.TryGetIdentityContext(out var identity) || identity is null)
            {
                http.Response.StatusCode = post?.UnauthenticatedStatus ?? StatusCodes.Status401Unauthorized;
                return;
            }
            if (http.Request.RouteValues["id"] is not string id || string.IsNullOrWhiteSpace(id))
            {
                http.Response.StatusCode = post?.InvalidSubjectStatus ?? StatusCodes.Status400BadRequest;
                return;
            }
            if (!await admit(context, id))
            {
                http.Response.StatusCode = post?.ForbiddenStatus ?? StatusCodes.Status403Forbidden;
                return;
            }
            var execution = await execute(context, id);
            var response = await resolve(execution, id, context.CancellationToken);
            await response.ExecuteAsync(http);
        }
    }
}

/// <summary>HTTP projections for committed enum outcomes and explicitly selected rollback causes.</summary>
/// <typeparam name="T">Terminal outcome type.</typeparam>
public sealed class AtomicHttpResponses<T> where T : struct, Enum
{
    readonly Dictionary<T, Func<string, CancellationToken, Task<IResult>>> handlers = [];
    Func<IResult>? rejected;
    Func<IResult>? mismatch;

    internal AtomicHttpResponses() { }

    /// <summary>Return a bodyless 404 for an absent subject.</summary>
    /// <param name="value">Missing outcome.</param>
    /// <returns>The current declarations.</returns>
    /// <exception cref="ArgumentException">Unknown or duplicate value.</exception>
    public AtomicHttpResponses<T> NotFound(T value) => On(value, () => Results.NotFound());

    /// <summary>Map a committed outcome to a fresh response.</summary>
    /// <param name="value">Declared outcome.</param>
    /// <param name="response">Response factory.</param>
    /// <returns>The current declarations.</returns>
    /// <exception cref="ArgumentException">Missing factory, unknown or duplicate value.</exception>
    public AtomicHttpResponses<T> On(T value, Func<IResult> response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return OnSuccess((_, _) => Task.FromResult(response()), value);
    }

    /// <summary>Run one response projection after commit, including on an explicit replay.</summary>
    /// <param name="project">Read by the admitted subject ID and request cancellation token.</param>
    /// <param name="values">One or more terminal values sharing this projection.</param>
    /// <returns>The current declarations.</returns>
    /// <exception cref="ArgumentException">Missing projection, empty, unknown or duplicate values.</exception>
    public AtomicHttpResponses<T> OnSuccess(Func<string, CancellationToken, Task<IResult>> project, params T[] values)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length == 0) throw new ArgumentException("Specify at least one outcome.", nameof(values));
        foreach (var value in values)
            if (!Enum.IsDefined(value) || !handlers.TryAdd(value, project))
                throw new ArgumentException($"Unknown or duplicate outcome '{value}'.", nameof(values));
        return this;
    }

    /// <summary>Handle an unhandled transition refusal after rollback.</summary>
    /// <param name="response">Response factory.</param>
    /// <returns>The current declarations.</returns>
    /// <exception cref="ArgumentException">Missing or repeated factory.</exception>
    public AtomicHttpResponses<T> OnTransitionRejected(Func<IResult> response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (rejected != null) throw new ArgumentException("Transition refusal already mapped.", nameof(response));
        rejected = response;
        return this;
    }

    /// <summary>Handle a failed singleton read after rollback.</summary>
    /// <param name="response">Response factory.</param>
    /// <returns>The current declarations.</returns>
    /// <exception cref="ArgumentException">Missing or repeated factory.</exception>
    public AtomicHttpResponses<T> OnCardinalityMismatch(Func<IResult> response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (mismatch != null) throw new ArgumentException("Cardinality mismatch already mapped.", nameof(response));
        mismatch = response;
        return this;
    }

    internal Func<AtomicProcessExecution<T>, string, CancellationToken, Task<IResult>> Freeze()
    {
        foreach (var value in Enum.GetValues<T>())
            if (!handlers.ContainsKey(value))
                throw new ArgumentException($"Missing atomic HTTP response for '{value}'.");
        var committed = new Dictionary<T, Func<string, CancellationToken, Task<IResult>>>(handlers);
        var refusal = rejected;
        var cardinality = mismatch;
        return (execution, id, token) =>
        {
            if (refusal != null && execution.IsTransitionRejected) return Task.FromResult(refusal());
            if (cardinality != null && execution.IsCardinalityMismatch) return Task.FromResult(cardinality());
            return committed[execution.RequireResult()](id, token);
        };
    }
}
