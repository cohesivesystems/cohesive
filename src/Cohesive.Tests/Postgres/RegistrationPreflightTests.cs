using Cohesive.Adapters.AspNet.Services;
using Cohesive.Adapters.Postgres;
using Cohesive.Api.Execution.Services;
using Cohesive.Api.Services;
using Cohesive.Cli;
using Cohesive.Prelude;
using Microsoft.AspNetCore.Builder;
using Npgsql;
using static Cohesive.Tests.Postgres.AtomicOrder;

namespace Cohesive.Tests.Postgres;

[CollectionDefinition("Preflight console", DisableParallelization = true)]
public sealed class PreflightConsoleCollection;

[Collection("Preflight console")]
public sealed class RegistrationPreflightTests
{
    [Fact]
    public async Task StartupReturnsTheHostWithoutCheckingOrSwallowingErrors()
    {
        var calls = 0;
        await using var app = await WebApplicationPreflight.BuildAsync(["--migrate-only"], () =>
        {
            calls++;
            return WebApplication.CreateSlimBuilder().Build();
        }, _ => throw new Exception("Do not run checks on startup"));
        Assert.NotNull(app);
        Assert.Equal(1, calls);
        var exception = new ArgumentException("registration");
        Assert.Same(exception, await Assert.ThrowsAsync<ArgumentException>(() =>
            WebApplicationPreflight.BuildAsync([ApplicationPreflight.Argument, "extra"], () => throw exception, _ => { })));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WebApplicationPreflight.BuildAsync(
            [ApplicationPreflight.Argument], () => throw new Exception("Already cancelled"), _ => { }, new(true)));
    }

    [Theory]
    [InlineData(true, "services.subjectSuccessConflict")]
    [InlineData(false, "services.outcomeCoverage")]
    public async Task SubjectOutcomesReportTheOffendingOperation(bool conflict, string code)
    {
        var checks = new ApplicationPreflight().Add("admission", _ =>
        {
            var model = new AdmitOrder();
            Service.Define(new("shop/admission"), new("1"), model.Provenance)
                .Operation("submit").Require(new("grant")).RunEphemerally(model, TimeSpan.FromSeconds(5))
                .PostSubject("/orders/{key}/submit", r =>
                {
                    r.Accepted(Admission.Accepted).Conflict(Admission.Conflict);
                    if (conflict) r.NoContent(Admission.Missing);
                }, subject: "key");
            return Task.CompletedTask;
        });
        var result = Assert.Single(await checks.EvaluateAsync());
        Assert.Equal(code, result.Code);
        Assert.Contains("submit", result.Message);
        Assert.Contains(conflict ? "204" : "Missing", result.Message);
    }

    [Fact]
    public async Task MigrationPreparationRespectsCancellation()
    {
        await using var db = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=offline");
        await using var command = db.CreateCommand("SELECT 1");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PostgresMigrationPreflight.PrepareAsync(db, command, new(true)));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ServerRejectsMultiplePositionalStatementsAndDoesNotApplyAValidMigration()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var offline = NpgsqlDataSource.Create("Host=localhost;Port=1;Database=offline");
        var table = $"preflight_{Guid.NewGuid():N}";
        var create = $"CREATE TABLE {table} (id text PRIMARY KEY)";
        await using var broken = offline.CreateCommand($"{create}; INSERT INTO {table} VALUES ($1)");
        broken.Parameters.AddWithValue("private value");
        await using var valid = offline.CreateCommand(create);
        await using var parameter = offline.CreateCommand("SELECT $1::text, ';' /* ; */");
        parameter.Parameters.AddWithValue("private value");
        var checks = new ApplicationPreflight()
            .Add("broken", ct => PostgresMigrationPreflight.PrepareAsync(db, broken, ct))
            .Add("valid", ct => PostgresMigrationPreflight.PrepareAsync(db, valid, ct))
            .Add("parameter", ct => PostgresMigrationPreflight.PrepareAsync(db, parameter, ct));
        var results = await checks.EvaluateAsync();
        Assert.Equal(["failed", "passed", "passed"], results.Select(r => r.Status));
        Assert.Equal("postgres.migration.42601", results[0].Code);
        Assert.Contains("separate commands", results[0].Message);
        Assert.DoesNotContain(table, results[0].Message);
        Assert.DoesNotContain("private value", results[0].Message);
        Assert.Equal("private value", broken.Parameters[0].Value);
        await using var lookup = db.CreateCommand("SELECT to_regclass($1) IS NULL");
        lookup.Parameters.AddWithValue(table);
        Assert.Equal(true, await lookup.ExecuteScalarAsync());
    }

    [Fact]
    public async Task BindingPointsToTheUnboundIdentityAndItsAvailableFields()
    {
        var result = Assert.Single(await new ApplicationPreflight().Add("storage", _ =>
        {
            new PostgresEntityMappingConvention(System.Text.Json.JsonNamingPolicy.SnakeCaseLower, "wrong", "Tenant")
                .For(Orders, "public", "orders").Build();
            return Task.CompletedTask;
        }).EvaluateAsync());
        Assert.Equal("postgres.mapping.unboundKey", result.Code);
        Assert.Contains("identity field 'wrong'", result.Message);
        Assert.Contains("orders", result.Message);
        Assert.Contains("Id", result.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlyRegistrationWritesOneReportWithoutStartingOrExposingConfiguration(bool known)
    {
        var before = Console.Out;
        var exit = Environment.ExitCode;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            Exception error = known
                ? new PreparationArgumentException("test.invalid", "Fix the mapping.", "identity")
                : new ArgumentException("private configuration");
            var host = await WebApplicationPreflight.BuildAsync([ApplicationPreflight.Argument],
                () => throw error, _ => throw new Exception("No host to bind."));
            Assert.Null(host);
            Assert.Equal(1, Environment.ExitCode);
            var line = Assert.Single(output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
            Assert.StartsWith(ApplicationPreflight.ReportPrefix, line);
            Assert.DoesNotContain("private configuration", line);
            var report = System.Text.Json.JsonSerializer.Deserialize<PreflightResult[]>(
                line[ApplicationPreflight.ReportPrefix.Length..], System.Text.Json.JsonSerializerOptions.Web);
            var check = Assert.Single(report!);
            Assert.Equal("registration", check.Name);
            Assert.Equal("failed", check.Status);
            Assert.Equal(known ? "test.invalid" : "check.registration", check.Code);
        }
        finally
        {
            Console.SetOut(before);
            Environment.ExitCode = exit;
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task UnparameterizedPreparationAlsoResolvesNamesAgainstTheValidationSchema()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var invalid = db.CreateCommand($"SELECT * FROM missing_{Guid.NewGuid():N}");
        var ex = await Assert.ThrowsAnyAsync<PreparationException>(() => PostgresMigrationPreflight.PrepareAsync(db, invalid));
        Assert.Equal("postgres.migration.42P01", ex.Code);
    }
}
