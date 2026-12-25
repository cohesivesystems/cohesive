using Cohesive.Api.Execution.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

/// <summary>HTTP controls for application-authorized staged imports.</summary>
public static class ImportHttp
{
    sealed record ImportRate(int RowsPerSecond);

    /// <summary>Map GET status, PUT rate and POST pause/resume for a registered import.</summary>
    /// <typeparam name="T">Input type identifying the singleton worker.</typeparam>
    /// <param name="routes">Application or existing route group.</param>
    /// <param name="pattern">Import path with a required {batch} parameter.</param>
    /// <returns>Group for application policy and endpoint conventions.</returns>
    /// <exception cref="ArgumentException">Missing required batch parameter.</exception>
    /// <exception cref="InvalidOperationException">Import not registered.</exception>
    public static RouteGroupBuilder MapImport<T>(this IEndpointRouteBuilder routes, string pattern)
    {
        if (RoutePatternFactory.Parse(pattern).GetParameter("batch") is not { IsOptional: false })
            throw new ArgumentException("Expected a required {batch} route parameter.", nameof(pattern));
        var jobs = routes.ServiceProvider.GetRequiredService<IStagedImport<T>>();
        var group = routes.MapGroup(pattern);
        group.MapGet("", async (string batch, CancellationToken ct) => Reply(await jobs.StatusAsync(batch, ct)));
        group.MapPut("", async (string batch, ImportRate rate, CancellationToken ct) =>
            rate.RowsPerSecond < 1 || rate.RowsPerSecond > jobs.MaximumRate
                ? Results.BadRequest()
                : Reply(await jobs.StartOrUpdateAsync(batch, rate.RowsPerSecond, ct)));
        group.MapPost("/pause", async (string batch, CancellationToken ct) =>
            Reply(await jobs.SetPausedAsync(batch, true, ct)));
        group.MapPost("/resume", async (string batch, CancellationToken ct) =>
            Reply(await jobs.SetPausedAsync(batch, false, ct)));
        return group;
    }

    static IResult Reply(StagedImportStatus? status) => status == null ? Results.NotFound() : Results.Ok(status);
}
