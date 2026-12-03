using Cohesive.Adapters.Postgres;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresReplicaWriterTests
{
    sealed record Line(string Id, string Tenant, int Units);
    static readonly DomainEntity<Line> Lines = new DomainModelBuilder().Entity<Line>("test/line");
    static PostgresReplicaWriter<Line> Writer(string partition) => new(Lines,
        PostgresEntityRepositoryMapping.For(Lines).Table("pg_temp", "lines")
            .Identity(x => x.Id, "line_id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "qty").Build(versionColumn: "revision"), partition);

    [Fact]
    public async Task RefusesWrongPartitionBeforeAnyDatabaseWrite()
    {
        var writer = Writer("a");
        await Assert.ThrowsAsync<ArgumentException>(() => writer.UpsertAsync(null!, new("1", "b", 1)));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ClaimAndImageCommitTogetherAndDeleteIsPartitionScoped()
    {
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"));
        await connection.OpenAsync();
        await using var setup = new NpgsqlCommand("""
            CREATE TEMP TABLE lines(line_id text, tenant text, qty int, revision bigint, PRIMARY KEY(tenant,line_id));
            CREATE TEMP TABLE inbox(event_id int PRIMARY KEY);
            CREATE TEMP TABLE audit(qty int);
            CREATE FUNCTION pg_temp.track() RETURNS trigger LANGUAGE plpgsql AS
              $$ BEGIN INSERT INTO audit VALUES(NEW.qty); RETURN NEW; END $$;
            CREATE TRIGGER track AFTER INSERT OR UPDATE ON lines FOR EACH ROW EXECUTE FUNCTION pg_temp.track();
            ALTER TABLE lines ENABLE REPLICA TRIGGER track;
            """, connection);
        await setup.ExecuteNonQueryAsync();
        var a = Writer("a");
        var b = Writer("b");
        async Task Deliver(int eventId, int qty, bool commit)
        {
            await using var tx = await connection.BeginTransactionAsync();
            await using var claim = new NpgsqlCommand("INSERT INTO inbox VALUES($1) ON CONFLICT DO NOTHING", connection, tx);
            claim.Parameters.AddWithValue(eventId);
            if (await claim.ExecuteNonQueryAsync() == 1)
                await a.UpsertAsync(tx, new("line", "a", qty));
            if (commit) await tx.CommitAsync();
            else await tx.RollbackAsync();
        }
        async Task<long> Scalar(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        await Deliver(1, 7, true);
        Assert.Equal(0, await Scalar("SELECT revision FROM lines"));
        await Deliver(2, 8, false);
        Assert.Equal(7, await Scalar("SELECT qty FROM lines"));
        await Deliver(2, 8, true);
        await Deliver(2, 8, true);
        Assert.Equal(1, await Scalar("SELECT revision FROM lines"));
        Assert.Equal(2, await Scalar("SELECT count(*) FROM audit"));
        await using var scoped = await connection.BeginTransactionAsync();
        await b.UpsertAsync(scoped, new("line", "b", 4));
        await a.DeleteAsync(scoped, "line");
        await scoped.CommitAsync();
        Assert.Equal(4, await Scalar("SELECT qty FROM lines"));
    }
}
