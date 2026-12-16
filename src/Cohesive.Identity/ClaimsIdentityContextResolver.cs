using System.Security.Claims;

namespace Cohesive.Identity;

/// <summary>Maps one host-authenticated identity to explicit permissions at one fixed resource scope.</summary>
/// <remarks>
/// The host validates the credential and selects the trusted authentication scheme. Never union claims
/// across identities. Each permission claim is one exact capability. Neither headers nor requested
/// scopes can change the host scope. Use a directory resolver for multi-scope or delegated access.
/// </remarks>
public sealed class ClaimsIdentityContextResolver : IIdentityContextResolver
{
    readonly ScopeRef scope;
    /// <summary>Keep the authenticated site selection even without permission claims. Adds no grants.</summary>
    public bool SelectScopeWithoutGrants { get; init; }

    readonly string subjectClaim;
    readonly string scopeClaim;
    readonly string permissionClaim;

    /// <summary>Declare the trusted resource scope and the exact claim names supplied by the host.</summary>
    public ClaimsIdentityContextResolver(ScopeRef scope, string scopeClaim, string permissionClaim = "permission",
        string subjectClaim = ClaimTypes.NameIdentifier)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeClaim);
        ArgumentException.ThrowIfNullOrWhiteSpace(permissionClaim);
        ArgumentException.ThrowIfNullOrWhiteSpace(subjectClaim);
        if (scopeClaim == subjectClaim || scopeClaim == permissionClaim || permissionClaim == subjectClaim)
            throw new ArgumentException("Subject, scope and permission claims must be distinct.");
        this.scope = scope;
        this.scopeClaim = scopeClaim;
        this.permissionClaim = permissionClaim;
        this.subjectClaim = subjectClaim;
    }

    /// <inheritdoc />
    public ValueTask<IdentityContext> ResolveAsync(IdentityContextResolutionRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        ClaimsIdentity? identity = null;
        foreach (var candidate in request.Principal.Identities)
        {
            if (!candidate.IsAuthenticated) continue;
            if (identity is not null) return Anonymous();
            identity = candidate;
        }
        if (identity is null) return Anonymous();

        string? subject = null;
        string? site = null;
        var permissions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in identity.Claims)
        {
            if (claim.Type == subjectClaim)
            {
                if (subject is not null) return Anonymous();
                subject = claim.Value;
            }
            else if (claim.Type == scopeClaim)
            {
                if (site is not null) return Anonymous();
                site = claim.Value;
            }
            else if (claim.Type == permissionClaim && !string.IsNullOrWhiteSpace(claim.Value))
                permissions.Add(claim.Value);
        }
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(site)) return Anonymous();

        var actor = new PrincipalRef(subject, PrincipalKind.User);
        if (site != scope.Id || (!SelectScopeWithoutGrants && permissions.Count == 0))
            return ValueTask.FromResult(new IdentityContext(actor, Grants: []));
        return ValueTask.FromResult(new IdentityContext(actor,
            EffectiveScope: new([scope], ScopeSelectionMode.Single, ScopeSelectionSource.Ambient),
            Grants: permissions.Count == 0 ? [] : [new(actor, scope, [.. permissions.Order(StringComparer.Ordinal)], "claims")]));
    }

    static ValueTask<IdentityContext> Anonymous() =>
        ValueTask.FromResult(new IdentityContext(new("anonymous", PrincipalKind.Anonymous), Grants: []));
}
