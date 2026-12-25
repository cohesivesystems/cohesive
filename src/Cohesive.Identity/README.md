# Cohesive.Identity

Identity context, scope resolution, and canonical entity-query directory helpers for Cohesive applications.

## Install

```bash
dotnet add package Cohesive.Identity
```

## Use When

- You need to resolve operation context, principal identity, and scope references in a Cohesive application.
- You want a canonical, backend-independent identity directory over registered entity sources.
- You want a small in-memory identity directory for local development, tests, or bootstrap flows.
- You need identity-aware API or storage adapters to share the same operation context model.

## Example

```csharp
using Cohesive.Identity;

var directory = InMemoryIdentityDomainRepositoryFactory
    .Create(new InMemoryIdentityDirectoryBuilder()
        .AddScope(new("tenant-a", "tenant", "Tenant A"))
        .AddPrincipal(new("user:alice", PrincipalKind.User, Email: "alice@example.com"))
        .AddScopeGrant("user:alice", "tenant-a", "tenant", ["orders.read"], isDefaultScope: true)
        .Build())
    .CreateDirectory();

var principal = await directory.FindPrincipalAsync(new(Email: "alice@example.com"));
```

`CreateDirectory()` registers the three graph-qualified Identity entity shapes with
`EntityRelationQuerySourceCatalog`, creates a canonical evaluator, and passes that evaluator to
`EntityRepositoryIdentityDirectory`. The same directory can run over another placement by constructing it with any
appropriately configured `IRelationQueryEvaluator`:

```csharp
IIdentityDirectory directory = new EntityRepositoryIdentityDirectory(evaluator);
```

## Canonical Directory Queries

`IdentityDirectoryQueries` exposes the stable persisted query documents used for principal, membership, default
scope, and active-scope lookups. The definitions are authored once against
`IdentityDomainModel.ShapeGraphDocument`; invocation values are supplied separately as required typed parameters.
This keeps query identity and fingerprints stable while allowing each evaluator to compile, place, and execute the
same semantics against its registered sources.

The directory preserves the security-relevant lookup contract:

- Principal keys are considered in order: local principal id, normalized email, subject, then client id.
- Active status checks are canonical query predicates, rather than host-side filtering.
- Single-result lookups request at most two rows so ambiguous principal, scope, or visible default-membership data is
  detected instead of selecting an arbitrary row.
- Default membership lookup receives visible candidate scope ids as a typed array parameter and performs canonical
  collection membership before its uniqueness check.
- Returned canonical observations are materialized into the existing Identity record types through the immutable
  core `ObservationMaterializer<T>` convention.

## Fail-Closed Evaluation

Identity directory results are accepted only when canonical evaluation succeeds conclusively and returns the exact
demanded `rows` branch, expected graph-qualified shape, complete rows, string observation identities, and object
payloads that can be mapped to the requested record type. Failed or incomplete evaluation, a foreign outcome,
unexpected result structure, ambiguous single-row data, or mapping failure throws
`IdentityDirectoryEvaluationException`. Cancellation remains `OperationCanceledException` and is propagated without
being converted into an identity failure.

This boundary deliberately does not treat partial evidence as authorization data. The exception retains the exact
`RelationQueryEvaluation` and any returned `RelationQueryEvaluationOutcome`, including attributable compiler,
realization, planning, and execution diagnostics.

## Related Packages

- `Cohesive.Adapters.AspNet` for request identity and API scope policy enforcement.
- `Cohesive.Api` for scope-aware API declarations.
- `Cohesive.Relations` for canonical query authoring, compilation, evaluation, and diagnostics.
- `Cohesive.Storage` for entity-backed source registration and evaluator construction.

## One authenticated site per request

For a service fixed to one resource scope, map the principal selected by the host authentication scheme.

```csharp
services.AddSingleton<IIdentityContextResolver>(
    new ClaimsIdentityContextResolver(
        new("toronto", "branch", PartitionKey: "north"),
        scopeClaim: "branch_id", permissionClaim: "permission"));
services.AddRequestIdentityContext(options => options.ScopeKind = "branch");
```

In ASP.NET configure authentication first. Run `UseAuthentication()`, `UseRequestOperationContext()`
and `UseAuthorization()` in that order. The host validates the issuer, audience, credential lifetime and
authentication scheme before this mapping runs. Do not pass untrusted, caller-supplied claims.
This resolver represents a user. The default subject claim is `ClaimTypes.NameIdentifier`.
Supply `subjectClaim: "sub"` for an unmapped subject. Each permission claim supplies a single exact
capability. Roles and space-separated strings have no implicit expansion.

The resolver requires exactly one authenticated identity, one nonblank subject and one nonblank
site. Ambiguity yields an anonymous context. A different site or no capabilities yields a known
actor with no grants or effective scope. The host owns physical placement. Requested scope headers
cannot override it. Use a directory-backed resolver for dynamic memberships and revocation, and a
separate workload principal for background operations.

## Identity and access management boundaries

| Decision | Current owner |
|---|---|
| Authenticate the caller and select trusted claims | Host authentication scheme |
| Represent principals, scopes, membership, revocation and capability assignments | Identity domain entities and directory queries |
| Select a scope and supply grants for this request | `IIdentityContextResolver` |
| Declare required capabilities | Service operations, including lowered subject defaults |
| Check grants, expiry, ownership and placement | Service invocation policy and persistence binding |

A grant is evidence supplied to a decision. Selecting a scope alone grants nothing. The claims
resolver takes a snapshot of host assertions. It never queries membership or observes revocation
itself. An application needing current membership must check that source on its decision path.

### Next design questions

Before introducing a broader IAM package, exercise the same policy across HTTP, direct service
invocation and background work. Start with a revoked membership between admission and delivery.
Specify separately whose authority admits the work, whether revocation cancels accepted work,
and how to attribute delivery without forwarding the caller credential. Then exercise multiple
sites, delegated actors, overlapping grants and bounded decision evidence. Preserve one interpretation
of authorization when adding policy administration or audit views. Keep the stable identity shape
graph and existing principal types usable by consumers that only need context and directory lookup.


## Revocable membership for atomic subject services

Use one authoritative effective membership row per **user, scope kind and site** on the command database. The host still authenticates the actor and chooses a trusted scope. Install `PostgresMembershipDirectory.SchemaSql` with the database owner during migration, then use the same primary NpgsqlDataSource as the service.

```csharp
var directory = new PostgresMembershipDirectory(source);
var access = new IdentityServiceInvocationAuthorization("warehouse", new("Site"), directory);
// Pass access: access to Subjects(...). BindAtomic uses the same service policy for all four operations.
```

For a second user's current membership, use `PostAs` with `ParticipantGrant.On`.
Run `cohesive snippet PostAs` or MCP `learn(example: "ParticipantGrant")`. The grant applies at the selected transition, so place replay handling before it only when the caller's current grant suffices.

A site selection is required even with no permission claims. For a fixed site use `ClaimsIdentityContextResolver` with `SelectScopeWithoutGrants = true`. The directory policy ignores all permission claims. Do not union subjects or use this policy for delegation. Existing policies without a directory retain grant semantics.

The staffing authority owns `cohesive_identity.membership(actor, scope_kind, scope_id, active, capabilities)`. Insert or update effective capabilities there. Disable or delete to revoke. Principal or site suspension must disable affected memberships in the same commit. No asynchronous mirror, lagging replica or cached entitlement is safe here. Preserve the primary key and revision trigger across migrations. Never reset the sequence or restore an older authority under live requests. Use one primary, a trusted schema owner and separate administration privileges. Command connections require SELECT and permission to lock the membership row (PostgreSQL requires UPDATE privilege on at least one column for FOR SHARE).

HTTP preflight precedes input decoding. Missing permission yields 403. With authentication followed by UseRequestOperationContext and then authorization, an unavailable or ambiguous lookup yields an empty 503. Cancellation propagates. Reads bracket the data snapshot with the same non-reusable membership revision. An intervening edit can conservatively deny a read even if both revisions grant it. Atomic commands recheck under FOR SHARE before the first domain operation. A concurrent editor must commit first or wait for the command transaction. Higher isolation may abort a conflicting transaction. Never treat such an abort as successful admission. Transaction-local settings cohesive.actor, cohesive.operation and cohesive.membership_revision are available for audit triggers only.

This guarantee covers atomic subject services bound to the participating provider. A directory lookup alone cannot protect arbitrary writes. Separately authorized background work continues from committed intents without the requesting employee's credential.
