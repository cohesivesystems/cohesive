using Cohesive.Adapters.Postgres;
using Cohesive.Transitions.Authoring;
using Npgsql;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresReplicaWriterTests
{
    sealed record Line(string Id, string Tenant, int Units);
    static readonly DomainEntity<Line> Lines = new DomainModelBuilder().Entity<Line>("test/line");
    static PostgresReplicaWriter<Line> Writer(string partition) =>
        PostgresEntityRepositoryMapping.For(Lines).Table("pg_temp", "lines")
            .Identity(x => x.Id, "line_id").Partition(x => x.Tenant, "tenant")
            .Column(x => x.Units, "qty").BuildReplicaWriter(partition, versionColumn: "revision");

    [Fact]
    public void BuilderRejectsMissingOrIncompatibleScopeAtSetup()
    {
        var scoped = PostgresEntityRepositoryMapping.For(Lines).Table("pg_temp", "lines")
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "qty");
        Assert.Throws<ArgumentNullException>(() => scoped.BuildReplicaWriter());
        Assert.Throws<ArgumentException>(() => scoped.BuildReplicaWriter(" "));
        var global = PostgresEntityRepositoryMapping.For(Lines).Table("pg_temp", "lines")
            .Identity(x => x.Id, "id").PartitionByIdentity().Column(x => x.Tenant, "tenant").Column(x => x.Units, "qty");
        Assert.Throws<ArgumentException>(() => global.BuildReplicaWriter("warehouse"));
    }

    [Fact]
    public void GloballyKeyedWriterRequiresIdentityPartition()
    {
        var mapping = PostgresEntityRepositoryMapping.For(Lines).Table("pg_temp", "lines")
            .Identity(x => x.Id, "id").Partition(x => x.Tenant, "tenant").Column(x => x.Units, "qty").Build();
        Assert.Throws<ArgumentException>(() => PostgresReplicaWriter<Line>.ForIdentityPartition(Lines, mapping));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task GloballyKeyedReplicaWritesMultipleIdentitiesWithoutAScopeColumn()
    {
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING"));
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand("CREATE TEMP TABLE lines(id text PRIMARY KEY, tenant text, qty int, observation_version bigint)", connection);
        await create.ExecuteNonQueryAsync();
        var writer = PostgresEntityRepositoryMapping.For(Lines).Table("pg_temp", "lines")
            .Identity(x => x.Id, "id").PartitionByIdentity().Column(x => x.Tenant, "tenant").Column(x => x.Units, "qty")
            .BuildReplicaWriter();
        await using var tx = await connection.BeginTransactionAsync();
        await writer.UpsertAsync(tx, new("x", "warehouse", 2));
        await writer.UpsertAsync(tx, new("y", "warehouse", 3));
        await writer.UpsertAsync(tx, new("x", "warehouse", 4));
        await writer.DeleteAsync(tx, "y");
        await tx.CommitAsync();
        await using var rows = new NpgsqlCommand("SELECT id, qty, observation_version FROM lines", connection);
        await using var reader = await rows.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("x", reader.GetString(0));
        Assert.Equal(4, reader.GetInt32(1));
        Assert.Equal(1L, reader.GetInt64(2));
        Assert.False(await reader.ReadAsync());
    }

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
