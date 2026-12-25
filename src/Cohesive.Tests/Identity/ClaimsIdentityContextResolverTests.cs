using System.Security.Claims;
using Cohesive.Identity;

namespace Cohesive.Tests.Identity;

public sealed class ClaimsIdentityContextResolverTests
{
    static readonly ScopeRef Local = new("A", "site", PartitionKey: "physical");
    static readonly ClaimsIdentityContextResolver Resolver = new(Local, "site");

    static ClaimsIdentity User(string site = "A", string? scheme = "trusted") =>
        new([new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim("site", site),
             new Claim("permission", "read"), new Claim("permission", "read")], scheme);

    [Fact]
    public async Task RequestHintsAndUnauthenticatedClaimsCannotWidenAccess()
    {
        var ignored = User(scheme: null);
        ignored.AddClaim(new("permission", "write"));
        var principal = new ClaimsPrincipal(new[] { User(), ignored });
        var result = await Resolver.ResolveAsync(new(principal,
            new("site", ["B"], ScopeSelectionMode.Single, ScopeSelectionSource.RequestHeader)));
        Assert.Equal(Local, result.EffectiveScope!.SingleScope);
        var grant = Assert.Single(result.Grants);
        Assert.Equal(result.Actor, grant.Grantee);
        Assert.Equal(Local, grant.Scope);
        Assert.Equal("read", Assert.Single(grant.Capabilities));
    }

    [Fact]
    public async Task WrongSiteCannotSelectTheHostScopeOrObtainItsGrants()
    {
        var result = await Resolver.ResolveAsync(new(new ClaimsPrincipal(User("a"))));
        Assert.Equal(PrincipalKind.User, result.Actor.Kind);
        Assert.Empty(result.Grants);
        Assert.Null(result.EffectiveScope);
    }

    [Fact]
    public async Task RejectAmbiguousAndIncompletePrincipals()
    {
        var mixed = new ClaimsPrincipal(new[] { User(), User("B") });
        var duplicate = User();
        duplicate.AddClaim(new("site", "B"));
        var subjects = User();
        subjects.AddClaim(new(ClaimTypes.NameIdentifier, "bob"));
        foreach (var principal in new[] { mixed, new ClaimsPrincipal(duplicate), new ClaimsPrincipal(subjects),
            new ClaimsPrincipal(User(" ")), new ClaimsPrincipal(User(scheme: null)), new ClaimsPrincipal() })
        {
            var result = await Resolver.ResolveAsync(new(principal));
            Assert.Equal(PrincipalKind.Anonymous, result.Actor.Kind);
            Assert.Empty(result.Grants);
            Assert.Null(result.EffectiveScope);
        }
    }

    [Fact]
    public async Task CustomNamesMatchExactlyAndNoClaimImplicitlyGrantsAPermission()
    {
        var resolver = new ClaimsIdentityContextResolver(Local, "tenant", "cap", "sub");
        var identity = new ClaimsIdentity([new Claim("sub", "joe"), new Claim("tenant", "A"),
            new Claim("Cap", "write"), new Claim("cap", "one two"), new Claim("cap", " ")], "trusted");
        var request = new IdentityContextResolutionRequest(new ClaimsPrincipal(identity));
        var result = await resolver.ResolveAsync(request);
        Assert.Equal("joe", result.Actor.Id);
        Assert.Equal("one two", Assert.Single(Assert.Single(result.Grants).Capabilities));
        await Assert.ThrowsAsync<OperationCanceledException>(() => resolver.ResolveAsync(request, new(true)).AsTask());
        Assert.Throws<ArgumentException>(() => new ClaimsIdentityContextResolver(Local, "permission"));
    }
}
