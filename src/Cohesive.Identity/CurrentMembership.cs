using System.Collections.Immutable;

namespace Cohesive.Identity;

/// <summary>Effective capabilities for one active user at one active logical scope.</summary>
/// <remarks>Revision must change on every edit, including removal and recreation. Never reuse it.</remarks>
public sealed record CurrentMembership(long Revision, ImmutableArray<string> Capabilities);

/// <summary>Strongly consistent point lookup over the authoritative effective membership.</summary>
public interface ICurrentMembershipDirectory
{
    /// <summary>Return null for established absence or inactivity. Never merge or cache grants.</summary>
    /// <exception cref="MembershipUnavailableException">The lookup failed or was ambiguous.</exception>
    ValueTask<CurrentMembership?> FindAsync(PrincipalRef actor, ScopeRef scope, CancellationToken cancellationToken);
}

/// <summary>Membership could not be established. Retrying requires a fresh decision.</summary>
public sealed class MembershipUnavailableException(Exception? cause = null)
    : Exception("Current membership could not be established.", cause);

/// <summary>Permission was absent when the transaction attempted to acquire it.</summary>
public sealed class MembershipDeniedException() : UnauthorizedAccessException("Current membership denied admission.");
