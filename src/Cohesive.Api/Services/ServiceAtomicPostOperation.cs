using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Cohesive.Execution;
using Cohesive.Model;

namespace Cohesive.Api.Services;

/// <summary>A bodyless subject POST with named terminal decisions, shared refusal policy and a host read after commit.</summary>
public sealed record ServiceAtomicPostOperation : ServiceOperation
{
    /// <summary>Creates a deterministic response table. Hosts must also verify complete coverage against the bound enum.</summary>
    /// <param name="id">Operation name.</param>
    /// <param name="process">Exact atomic process.</param>
    /// <param name="execution">Ephemeral terminal budget.</param>
    /// <param name="route">Absolute path containing one required id segment.</param>
    /// <param name="missing">Optional absent decision.</param>
    /// <param name="conflict">Committed refusal decision.</param>
    /// <param name="conflictCode">JSON code for refusal and recognized rollbacks.</param>
    /// <param name="projection">Stable host read binding.</param>
    /// <param name="projected">Decisions invoking the read.</param>
    /// <param name="projectionStatuses">Allowed HTTP statuses from the read.</param>
    /// <param name="authorizationRequirements">Required host admission policy.</param>
    /// <exception cref="ArgumentException">Invalid route, lifetime, policy or conflicting response declarations.</exception>
    [JsonConstructor]
    public ServiceAtomicPostOperation(string id, ExecutionDefinitionReference process, ServiceProcessExecution execution,
        string route, string? missing, string conflict, string conflictCode, string projection,
        ImmutableArray<string> projected, ImmutableArray<int> projectionStatuses,
        ImmutableArray<ApiAuthorizationRequirement> authorizationRequirements) : base(id, authorizationRequirements)
    {
        ArgumentNullException.ThrowIfNull(process);
        ArgumentException.ThrowIfNullOrWhiteSpace(route);
        ArgumentException.ThrowIfNullOrWhiteSpace(conflict);
        ArgumentException.ThrowIfNullOrWhiteSpace(conflictCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(projection);
        if (execution is not { Lifetime: ProcessExecutionLifetime.Ephemeral, Completion: ServiceProcessCompletion.Terminal }
            || AuthorizationRequirements.Length != 1)
            throw new ArgumentException("Require ephemeral terminal execution and one admission policy.");
        if (!route.StartsWith('/') || route.Split('/').Count(x => x == "{id}") != 1
            || route.Replace("{id}", "").IndexOfAny(['{', '}', '?', '#']) >= 0)
            throw new ArgumentException("Expected one {id} path segment.", nameof(route));
        if (projected.IsDefaultOrEmpty || projected.Any(string.IsNullOrWhiteSpace)
            || projected.Distinct().Count() != projected.Length || projected.Contains(conflict)
            || missing != null && (string.IsNullOrWhiteSpace(missing) || missing == conflict || projected.Contains(missing)))
            throw new ArgumentException("Each decision must have one response.", nameof(projected));
        if (projectionStatuses.IsDefaultOrEmpty || !projectionStatuses.Contains(200)
            || projectionStatuses.Any(x => x is < 200 or > 599)
            || projectionStatuses.Distinct().Count() != projectionStatuses.Length)
            throw new ArgumentException("Expected distinct response statuses including 200.", nameof(projectionStatuses));
        Process = process;
        Execution = execution;
        Route = route;
        Missing = missing;
        Conflict = conflict;
        ConflictCode = conflictCode;
        Projection = projection;
        Projected = [.. projected.Order(StringComparer.Ordinal)];
        ProjectionStatuses = [.. projectionStatuses.Order()];
    }

    /// <summary>HTTP verb.</summary>
    public string Method => "POST";
    /// <summary>Subject path.</summary>
    public string Route { get; }
    /// <summary>Exact transactional behavior.</summary>
    public ExecutionDefinitionReference Process { get; }
    /// <summary>Invocation policy.</summary>
    public ServiceProcessExecution Execution { get; }
    /// <summary>No request identity.</summary>
    public int UnauthenticatedStatus => 401;
    /// <summary>Invalid route value.</summary>
    public int InvalidSubjectStatus => 400;
    /// <summary>Admission denied.</summary>
    public int ForbiddenStatus => 403;
    /// <summary>Absent outcome if applicable.</summary>
    public string? Missing { get; }
    /// <summary>Absent subject.</summary>
    public int MissingStatus => 404;
    /// <summary>Committed refusal.</summary>
    public string Conflict { get; }
    /// <summary>JSON code shared by all conflicts.</summary>
    public string ConflictCode { get; }
    /// <summary>Committed refusal status.</summary>
    public int ConflictStatus => 409;
    /// <summary>Transition rollback.</summary>
    public int TransitionRejectedStatus => ConflictStatus;
    /// <summary>Singleton query rollback.</summary>
    public int CardinalityMismatchStatus => ConflictStatus;
    /// <summary>Post-commit host read name.</summary>
    public string Projection { get; }
    /// <summary>Decisions selecting the read.</summary>
    public ImmutableArray<string> Projected { get; }
    /// <summary>Allowed read responses.</summary>
    public ImmutableArray<int> ProjectionStatuses { get; }

    /// <inheritdoc/>
    public bool Equals(ServiceAtomicPostOperation? other) => other != null && base.Equals(other)
        && Process == other.Process && Execution == other.Execution && Route == other.Route
        && Missing == other.Missing && Conflict == other.Conflict && ConflictCode == other.ConflictCode
        && Projection == other.Projection && Projected.SequenceEqual(other.Projected)
        && ProjectionStatuses.SequenceEqual(other.ProjectionStatuses);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Process, Execution, Route,
        Missing, Conflict, ConflictCode, Projection);
}
