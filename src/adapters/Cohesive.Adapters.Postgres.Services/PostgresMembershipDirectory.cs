using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Identity;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Current user memberships owned by the same primary database as atomic service commands.
/// For a second user's membership at a transition, use PostAs with ParticipantGrant.On.
/// Run cohesive snippet PostAs for the binding.</summary>
/// <remarks>One effective row per user and logical scope. The host owns administration. All edits,
/// including changes to effective principal or site activity, must commit here before taking effect.
/// Install SchemaSql once as a migration. Never reset the revision sequence under a running host.</remarks>
public sealed class PostgresMembershipDirectory(NpgsqlDataSource source) : ICurrentMembershipDirectory
{
    internal NpgsqlDataSource Source { get; } = source ?? throw new ArgumentNullException(nameof(source));

    /// <summary>Authority schema for the database owner. Do not grant administration to callers.</summary>
    public const string SchemaSql = """
        CREATE SCHEMA IF NOT EXISTS cohesive_identity;
        CREATE SEQUENCE IF NOT EXISTS cohesive_identity.revision AS bigint NO CYCLE;
        CREATE TABLE IF NOT EXISTS cohesive_identity.membership (
            actor text COLLATE "C" NOT NULL,
            scope_kind text COLLATE "C" NOT NULL,
            scope_id text COLLATE "C" NOT NULL,
            active boolean NOT NULL DEFAULT true,
            capabilities text[] NOT NULL CHECK (array_position(capabilities, NULL) IS NULL),
            revision bigint NOT NULL,
            PRIMARY KEY (actor, scope_kind, scope_id)
        );
        CREATE OR REPLACE FUNCTION cohesive_identity.bump() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            NEW.revision := nextval('cohesive_identity.revision');
            RETURN NEW;
        END $$;
        CREATE OR REPLACE TRIGGER membership_revision BEFORE INSERT OR UPDATE ON cohesive_identity.membership
            FOR EACH ROW EXECUTE FUNCTION cohesive_identity.bump();
        """;

    const string Lookup = """
        SELECT active, revision, capabilities FROM cohesive_identity.membership
        WHERE actor = $1 AND scope_kind = $2 AND scope_id = $3
        """;

    /// <inheritdoc />
    public async ValueTask<CurrentMembership?> FindAsync(PrincipalRef actor, ScopeRef scope, CancellationToken cancellationToken)
    {
        await using var command = Source.CreateCommand(Lookup);
        return await ReadAsync(command, actor, scope, cancellationToken).ConfigureAwait(false);
    }

    // FOR SHARE permits concurrent commands and conflicts with capability updates as well as deletion.
    // FOR KEY SHARE would allow an UPDATE of the non-key capability array.
    sealed class Locked(NpgsqlTransaction transaction) : ICurrentMembershipDirectory
    {
        public async ValueTask<CurrentMembership?> FindAsync(PrincipalRef actor, ScopeRef scope, CancellationToken cancellationToken)
        {
            await using var command = new NpgsqlCommand(Lookup + " FOR SHARE", transaction.Connection, transaction);
            return await ReadAsync(command, actor, scope, cancellationToken).ConfigureAwait(false);
        }
    }

    static async ValueTask<CurrentMembership?> ReadAsync(NpgsqlCommand command, PrincipalRef actor, ScopeRef scope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (actor.Kind != PrincipalKind.User) return null;
        command.Parameters.AddWithValue(actor.Id);
        command.Parameters.AddWithValue(scope.Kind);
        command.Parameters.AddWithValue(scope.Id);
        try
        {
            await using var rows = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await rows.ReadAsync(ct).ConfigureAwait(false)) return null;
            var membership = rows.GetBoolean(0)
                ? new CurrentMembership(rows.GetInt64(1), [.. rows.GetFieldValue<string[]>(2)]) : null;
            if (await rows.ReadAsync(ct).ConfigureAwait(false)) throw new MembershipUnavailableException();
            return membership;
        }
        catch (Exception error) when (error is NpgsqlException or TimeoutException or InvalidCastException)
        {
            ct.ThrowIfCancellationRequested();
            throw new MembershipUnavailableException(error);
        }
    }

    internal static async ValueTask RequireParticipantAsync(OperationContext context, NpgsqlTransaction transaction,
        IdentityServiceInvocationAuthorization policy, ParticipantGrant grant, Cohesive.Storage.EntitySnapshot snapshot)
    {
        var identity = context.GetIdentityContextOrDefault();
        if (identity is null || !identity.TryGetSingleEffectiveScope(policy.ScopeKind, out var scope)
            || !snapshot.Entity.Observation.Fields.TryGetValue(grant.Field, out var value)
            || value.Kind != Cohesive.Model.ObservationValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new MembershipDeniedException();
        var actor = value.GetString()!;
        if (grant.DistinctFromCaller && identity.Actor.Id == actor)
            throw new MembershipDeniedException();
        var current = await new Locked(transaction).FindAsync(new(actor, PrincipalKind.User), scope!,
            context.CancellationToken).ConfigureAwait(false);
        if (current is null || current.Capabilities.IsDefaultOrEmpty ||
            !current.Capabilities.Contains(grant.Requirement.Id, StringComparer.Ordinal))
            throw new MembershipDeniedException();
    }

    internal async ValueTask AdmitAsync(OperationContext context, NpgsqlTransaction transaction,
        IdentityServiceInvocationAuthorization policy, ServiceOperation operation, string tenant)
    {
        var (scope, revision) = await policy.ResolveAsync(context, operation, new Locked(transaction)).ConfigureAwait(false);
        if (scope is null || scope.Id != tenant || scope.ResolvePartitionKey() != tenant || revision is null)
            throw new MembershipDeniedException();

        // Local to this transaction, for database audit triggers. Never a source of authority.
        await using var audit = new NpgsqlCommand("""
            SELECT set_config('cohesive.actor', $1, true), set_config('cohesive.membership_revision', $2, true),
                   set_config('cohesive.operation', $3, true)
            """, transaction.Connection, transaction);
        audit.Parameters.AddWithValue(context.GetIdentityContextOrDefault()!.Actor.Id);
        audit.Parameters.AddWithValue(revision.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        audit.Parameters.AddWithValue(operation.Id);
        await audit.ExecuteNonQueryAsync(context.CancellationToken).ConfigureAwait(false);
    }
}
