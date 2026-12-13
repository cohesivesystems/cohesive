using System.Data;
using Cohesive.Adapters.Postgres;
using Cohesive.Relations.Migrations;
using Cohesive.Relations.TestFixtures;
using Npgsql;
using static Cohesive.Relations.TestFixtures.MigrationFixture;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresMigrationTests
{
    readonly MigrationFixture fixture = new();

    internal static PostgresMigration Compile(MigrationFixture fixture) => new(fixture.Mapping, "pg_temp",
        new Dictionary<QualifiedShapeId, string>
        {
            [fixture.Sales.GetShape<Customer>()] = "customers",
            [fixture.Sales.GetShape<Region>()] = "regions"
        });

    [Fact]
    public void Native_plan_retains_both_presence_markers()
    {
        var artifact = Compile(fixture).Artifact;
        Assert.Equal(2, artifact.PresenceBindings.Length);
        Assert.Equal(2, artifact.Statement.Text.Split("LEFT JOIN").Length - 1);
    }

    [MigrationPostgresFact]
    public async Task Live_snapshot_preserves_first_missing_hop_and_matches_reference_after_repair()
    {
        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable(MigrationPostgresFactAttribute.Variable));
        await connection.OpenAsync();
        await using var setup = connection.CreateCommand();
        setup.CommandText = """
            CREATE TEMP TABLE customers ("Id" text COLLATE "C" PRIMARY KEY, "RegionId" text COLLATE "C" NOT NULL);
            CREATE TEMP TABLE regions ("Id" text COLLATE "C" PRIMARY KEY, "Code" text COLLATE "C" NOT NULL);
            INSERT INTO customers VALUES ('C','R'),('B','S');
            INSERT INTO regions VALUES ('S','SOUTH');
            """;
        await setup.ExecuteNonQueryAsync();
        var native = Compile(fixture);
        ObservationValue[] roots = [.. fixture.Roots, ObservationValue.FromObject(new Order("19", "A")), ObservationValue.FromObject(new Order("20", "B"))];
        var customers = new[] { new Customer("C","R"), new Customer("B","S") }.ToDictionary(c => c.Id, c => ObservationValue.FromObject(c));
        var regions = new Dictionary<string, ObservationValue> { ["S"] = ObservationValue.FromObject(new Region("S","SOUTH")) };
        fixture.Related[fixture.Sales.GetShape<Customer>()] = customers;
        fixture.Related[fixture.Sales.GetShape<Region>()] = regions;
        await using (var cut = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead))
        {
            var result = await native.ReadAsync(cut, roots);
            var expected = MigrationReference.Evaluate(fixture.Mapping, roots, fixture.Related);
            Assert.Equal(expected.Gaps.Select(g => (g.Root, g.Relationship)), result.Gaps.Select(g => (g.Root, g.Relationship)));
            Assert.Equal(expected.Rows["20"], Assert.Single(result.Rows).Value);
            Assert.Throws<InvalidOperationException>(() => result.Verify(result.Rows));
            await cut.CommitAsync();
        }
        setup.CommandText = "INSERT INTO customers VALUES ('A','S'); INSERT INTO regions VALUES ('R','WEST')";
        await setup.ExecuteNonQueryAsync();
        customers.Add("A", ObservationValue.FromObject(new Customer("A","S")));
        regions.Add("R", ObservationValue.FromObject(new Region("R","WEST")));
        await using var repaired = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var actual = await native.ReadAsync(repaired, roots);
        Assert.Empty(actual.Gaps);
        MigrationReference.Evaluate(fixture.Mapping, roots, fixture.Related).Verify(actual.Rows);
    }
}

sealed class MigrationPostgresFactAttribute : FactAttribute
{
    public const string Variable = "COHESIVE_POSTGRES_TEST_CONNECTION_STRING";
    public MigrationPostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))) Skip = "Requires disposable PostgreSQL.";
    }
}
