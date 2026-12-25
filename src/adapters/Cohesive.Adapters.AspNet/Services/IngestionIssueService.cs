using System.Globalization;
using Cohesive.Api;
using Cohesive.Host.Services;
using Cohesive.Integrations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;

namespace Cohesive.Adapters.AspNet.Services;

/// <summary>Compose a protected point lookup on the issue store of an isolated live consumer.</summary>
public static class IngestionIssueService
{
    sealed record Lookup(ApiEndpoint Endpoint, IngestionLedgerAddress Address,
        Func<IngestionIssueKey, IngestionIssue, object> Project);

    /// <summary>Expose GET under a prefix containing {source}. The suffix is /{recordId}/{revision:long}.
    /// Register a named policy with AddCohesiveAuthorization and map with MapIngestionIssues.</summary>
    public static CursorFeedRegistration ExposeIssues<TResult>(this CursorFeedRegistration feed, string prefix,
        string require, Func<IngestionIssueKey, IngestionIssue, TResult> project) where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        var parameters = RoutePatternFactory.Parse(prefix).Parameters;
        if (parameters.Count != 1 || parameters[0].Name != "source" || parameters[0].IsOptional ||
            parameters[0].IsCatchAll || parameters[0].Default is not null)
            throw new ArgumentException("The prefix requires one {source} parameter.", nameof(prefix));
        var services = feed.Services;
        var address = feed.Address;
        if (!services.Any(d => d.ServiceType == typeof(IngestionIsolationPolicy) && address.Equals(d.ServiceKey)))
            throw new InvalidOperationException("Register an isolated live feed before exposing its issues.");
        var route = prefix.TrimEnd('/') + "/{recordId}/{revision:long}";
        if (services.Any(d => !d.IsKeyedService && d.ImplementationInstance is Lookup lookup &&
            string.Equals(lookup.Endpoint.Operation.Http!.Route, route, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Duplicate issue route '{route}'.");

        var endpoint = new ApiEndpoint<TResult>(new ApiOperation("Read ingestion issue", ApiOperationKind.Query,
            typeof(void), typeof(TResult), id: new("ingestion.issues." + IngestionLedgerDocuments.ScopeId(address).Value),
            authorizationRequirements: [new(require)],
            results: [new(ApiResultKind.Success, typeof(TResult), isPrimary: true),
                new(ApiResultKind.Unauthorized, typeof(void)), new(ApiResultKind.Forbidden, typeof(void)),
                new(ApiResultKind.NotFound, typeof(void))]).WithHttp(new("GET", route,
            [new("source", HttpParameterSource.Route, typeof(string)),
             new("recordId", HttpParameterSource.Route, typeof(string)),
             new("revision", HttpParameterSource.Route, typeof(long))], null)));
        services.AddSingleton(new Lookup(endpoint, address, (key, issue) => project(key, issue)));
        return feed;
    }

    /// <summary>Validate and stage all declared issue lookups before installing the service surface.</summary>
    public static IEndpointRouteBuilder MapIngestionIssues(this IEndpointRouteBuilder routes)
    {
        var lookups = routes.ServiceProvider.GetServices<Lookup>().ToArray();
        if (lookups.Length == 0) return routes;
        var store = routes.ServiceProvider.GetRequiredService<IIngestionIssueStore>();
        var definition = new ApiDefinition(lookups.Select(l => l.Endpoint).ToArray());
        var prepared = new ServiceApiBindings(definition, lookups.Select(lookup =>
            new PreparedApiContribution([lookup.Endpoint], staged =>
                staged.MapApiEndpoint(lookup.Endpoint, (HttpContext http) => ReadAsync(http, lookup, store)), [])
        ).ToArray());
        prepared.Map(routes);
        return routes;
    }

    static async Task<IResult> ReadAsync(HttpContext http, Lookup lookup, IIngestionIssueStore store)
    {
        var values = http.Request.RouteValues;
        if (!string.Equals(values["source"]?.ToString(), lookup.Address.Source, StringComparison.Ordinal) ||
            !long.TryParse(values["revision"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var revision))
            return Results.NotFound();
        IngestionIssueKey key;
        try { key = new(lookup.Address, values["recordId"]?.ToString() ?? "", revision); }
        catch (ArgumentException) { return Results.NotFound(); }
        var issue = await store.FindAsync(key, http.RequestAborted);
        return issue is null ? Results.NotFound() : Results.Ok(lookup.Project(key, issue));
    }
}
