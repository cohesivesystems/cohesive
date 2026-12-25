## Check the caller before deciding the command

At the [ASP.NET host](https://github.com/cohesivesystems/cohesive/blob/main/src/adapters/Cohesive.Adapters.AspNet/README.md),
authenticate the caller, register a policy and map the operation's declared requirement
with `AspNetAuthorizationPolicyResolver`. For matching requirement and policy names use
`authorizationPolicyResolver: (_, requirement) => requirement.Id`. Mapping fails closed
for a secured operation with no valid policy projection. Enforce service scope and resource
ownership using trusted identity and grants, never caller-supplied command fields.

For atomic services with current membership, see `cohesive snippet PostAs` or MCP
`learn(example: "ParticipantGrant")`. Bind the trusted actor with `IActorCommand`.
Check a second user from the locked row at the selected transition with `ParticipantGrant.On`.

Try the same note, original concurrency token and valid revision with two actors.
Grant only Alice `notes.revise` for the note's tenant. In the service test, check each result
and independently read the repository after every call.

| Caller | Requested text | Service result | Stored text | Version change |
| --- | --- | --- | --- | --- |
| Bob | after | Forbidden | before | 0 |
| Alice | blocked | DomainError | before | 0 |
| Alice | after | Success | after | +1 |

The second call reaches `Requires` and fails business admission. See `transition-admission`
and [the service test](https://github.com/cohesivesystems/cohesive/blob/main/src/Cohesive.Tests/Api/ServiceRuntimeTests.cs).
