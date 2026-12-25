using Cohesive.Api.Services;
using Cohesive.Identity;
using Cohesive.Model;
using Cohesive.Storage;
using Cohesive.Transitions.Model;

namespace Cohesive.Api.Execution.Services;

/// <summary>Single-scope service policy over normalized, explicit identity grants and a logical ownership field.</summary>
/// <remarks>
/// With a directory, only current user membership supplies capabilities. Use an enlisted atomic
/// service for writes. Without a directory, every declared requirement is a capability that must be explicitly granted to the actor in the selected scope.
/// Scope selection is not a grant. Expired grants, ambiguous placement, anonymous actors and delegation are denied.
/// Delegation requires a separately qualified authority policy. Grant resolution is owned by the host's identity
/// boundary; this policy neither parses credentials nor upgrades ambient scopes to permissions.
/// </remarks>
public sealed class IdentityServiceInvocationAuthorization : IServiceInvocationAuthorization
{
    /// <summary>Declares the scope kind and entity field carrying logical scope ownership.</summary>
    /// <exception cref="ArgumentException">A required identity is empty.</exception>
    public IdentityServiceInvocationAuthorization(string scopeKind, FieldName ownershipField, ICurrentMembershipDirectory? directory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scopeKind);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownershipField.Value);
        ScopeKind = scopeKind;
        OwnershipField = ownershipField;
        Directory = directory;
    }

    /// <summary>Authoritative membership provider, or null for explicit context grants.</summary>
    public ICurrentMembershipDirectory? Directory { get; }

    /// <summary>Normalized scope family this policy admits.</summary>
    public string ScopeKind { get; }
    /// <summary>Logical ownership field; independent of repository partition layout.</summary>
    public FieldName OwnershipField { get; }

    internal void RequireCompatible(IServiceInvocationAuthorization other)
    {
        if (other is not IdentityServiceInvocationAuthorization policy ||
            !ReferenceEquals(policy.Directory, Directory) || policy.ScopeKind != ScopeKind || policy.OwnershipField != OwnershipField)
            throw new ArgumentException("The binding must use the declared directory, scope kind and ownership field.", nameof(other));
    }

    /// <inheritdoc />
    /// <exception cref="ServiceBindingValidationException">The logical owner is absent or cannot hold a string.</exception>
    public void ValidateResource(ServiceOperation operation, EntityDefinition entity)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(entity);
        var field = entity.Shape.Fields.FirstOrDefault(f => f.Name.Value == OwnershipField.Value);
        if (field is { Cardinality: FieldCardinality.Single, Type: ScalarTypeRef { Kind: ScalarTypeKind.String } })
            return;

        throw ServiceBindingValidationException.Error(ServiceBindingDiagnosticCodes.OwnershipFieldInvalid,
            $"Operation '{operation.Id}' requires entity '{entity.Name}' to declare a single string ownership field " +
            $"'{OwnershipField.Value}' with exact logical spelling. Check the entity field name, including JSON aliases.",
            "/bindings/authorization/ownershipField");
    }

    /// <inheritdoc />
    public async ValueTask<ScopeRef?> AdmitAsync(OperationContext context, ServiceOperation operation) =>
        (await ResolveAsync(context, operation, Directory).ConfigureAwait(false)).Scope;

    /// <inheritdoc />
    public async ValueTask<bool> AuthorizeResourceAsync(OperationContext context, ServiceOperation operation, EntitySnapshot snapshot) =>
        await AdmitAsync(context, operation).ConfigureAwait(false) is { } scope && Owns(snapshot, scope.Id);

    internal bool Owns(EntitySnapshot snapshot, string tenant) =>
        snapshot.Entity.Observation.Fields.TryGetValue(OwnershipField.Value, out var owner)
            && owner.Kind == ObservationValueKind.String && owner.GetString() == tenant;

    internal ValueTask<(ScopeRef? Scope, long? Revision)> ResolveAsync(OperationContext context,
        ServiceOperation operation, ICurrentMembershipDirectory? directory)
        => ResolveGrantsAsync(context, ScopeKind, operation.AuthorizationRequirements.Select(r => r.Id), directory);

    internal static async ValueTask<(ScopeRef? Scope, long? Revision)> ResolveGrantsAsync(OperationContext context,
        string scopeKind, IEnumerable<string> capabilities, ICurrentMembershipDirectory? directory)
    {
        context.ThrowIfCancellationRequested();
        var identity = context.GetIdentityContextOrDefault();
        if (identity is null || identity.Actor.Kind == PrincipalKind.Anonymous || string.IsNullOrWhiteSpace(identity.Actor.Id)
            || identity.Subject is not null || !identity.TryGetSingleEffectiveScope(scopeKind, out var selected))
            return default;
        if (directory is not null)
        {
            if (identity.Actor.Kind != PrincipalKind.User) return default;
            var membership = await directory.FindAsync(identity.Actor, selected!, context.CancellationToken).ConfigureAwait(false);
            if (membership is null || membership.Capabilities.IsDefaultOrEmpty ||
                capabilities.Any(r => !membership.Capabilities.Contains(r, StringComparer.Ordinal)))
                return default;
            return (selected, membership.Revision);
        }
        if (identity.Grants.IsDefaultOrEmpty) return default;
        var grants = identity.Grants.Where(grant => grant.Grantee.Id == identity.Actor.Id
            && grant.Grantee.Kind == identity.Actor.Kind && grant.Scope.Kind == scopeKind && grant.Scope.Id == selected!.Id
            && (grant.ExpiresAtUtc is null || grant.ExpiresAtUtc > context.UtcNow)).ToArray();
        if (grants.Length == 0 || grants.Select(grant => grant.Scope.ResolvePartitionKey()).Distinct(StringComparer.Ordinal).Count() != 1
            || capabilities.Any(requirement => !grants.Any(grant =>
                !grant.Capabilities.IsDefault && grant.Capabilities.Contains(requirement, StringComparer.Ordinal))))
            return default;
        return (grants[0].Scope, null);
    }
}
