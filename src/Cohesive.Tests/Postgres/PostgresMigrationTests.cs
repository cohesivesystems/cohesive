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

    [Fact]
    public void Nested_paths_cannot_alias_direct_columns() =>
        Assert.Contains("Region.Code", Assert.Throws<InvalidOperationException>(() =>
            PostgresMigration.DirectColumn(FieldPath.Parse("Region.Code"))).Message);

    [MigrationPostgresFact]
    public Task Missing_unique_key_fails_before_lookup() =>
        RejectSchema("ALTER TABLE customers DROP CONSTRAINT customers_pkey", PostgresSchemaDiagnosticCodes.KeyMismatch);

    [MigrationPostgresFact]
    public Task Nullable_identity_fails_even_with_a_unique_index() =>
        RejectSchema("""
            ALTER TABLE customers DROP CONSTRAINT customers_pkey;
            ALTER TABLE customers ALTER COLUMN "Id" DROP NOT NULL;
            CREATE UNIQUE INDEX unique_customer ON customers ("Id")
            """, PostgresSchemaDiagnosticCodes.ColumnMismatch);

    [MigrationPostgresFact]
    public Task Non_ordinal_identity_fails_before_lookup() =>
        RejectSchema("""ALTER TABLE customers ALTER COLUMN "Id" TYPE text COLLATE "POSIX" """,
            PostgresSchemaDiagnosticCodes.ColumnMismatch);

    [MigrationPostgresFact]
    public Task Nullable_projection_fails_before_decoding() =>
        RejectSchema("""ALTER TABLE regions ALTER COLUMN "Code" DROP NOT NULL""", PostgresSchemaDiagnosticCodes.ColumnMismatch);

    async Task RejectSchema(string change, string code)
    {
        await using var connection = await OpenSnapshotSource();
        await using var alter = connection.CreateCommand();
        alter.CommandText = change;
        await alter.ExecuteNonQueryAsync();
        await using var cut = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var failure = await Assert.ThrowsAsync<PostgresSchemaValidationException>(() => Compile(fixture).ReadAsync(cut, fixture.Roots));
        Assert.Equal(code, failure.Code);
    }

    [MigrationPostgresFact]
    public async Task Full_page_preserves_every_root_and_allows_unrelated_columns()
    {
        await using var connection = await OpenSnapshotSource();
        await using var cut = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        ObservationValue[] page = [.. Enumerable.Range(1, 100).Select(i => ObservationValue.FromObject(new Order($"order-{i}", "C")))];
        var native = Compile(fixture);
        var result = await native.ReadAsync(cut, page);
        Assert.Empty(result.Gaps);
        MigrationReference.Evaluate(fixture.Mapping, page, fixture.Related, maximumRoots: 100).Verify(result.Rows);
        await Assert.ThrowsAsync<InvalidOperationException>(() => native.ReadAsync(cut, [.. page, fixture.Roots[0]]));
    }

    static async Task<NpgsqlConnection> OpenSnapshotSource()
    {
        var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable(MigrationPostgresFactAttribute.Variable));
        try
        {
            await connection.OpenAsync();
            await using var setup = connection.CreateCommand();
            setup.CommandText = """
                CREATE TEMP TABLE customers ("Id" text COLLATE "C" PRIMARY KEY, "RegionId" text COLLATE "C" NOT NULL, extra int);
                CREATE TEMP TABLE regions ("Id" text COLLATE "C" PRIMARY KEY, "Code" text COLLATE "C" NOT NULL);
                INSERT INTO customers VALUES ('C','R');
                INSERT INTO regions VALUES ('R','WEST');
                """;
            await setup.ExecuteNonQueryAsync();
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    [MigrationPostgresFact]
    public async Task Live_snapshot_preserves_first_missing_hop_and_matches_reference_after_repair()
    {
        await using var connection = await OpenSnapshotSource();
        await using var setup = connection.CreateCommand();
        setup.CommandText = """
            DELETE FROM regions WHERE "Id" = 'R';
            INSERT INTO customers VALUES ('B','S');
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
            // Only the customer foreign key is supplied. Region keys stay inside the native statement.
            Assert.Equal(expected.Gaps.Select(g => g.Relationship == fixture.RegionEdge.Id
                ? g with { Reference = null } : g), result.Gaps);
            Assert.Equal("A", Assert.Single(result.Gaps, gap => gap.Root == "19").Reference);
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
