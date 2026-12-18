using Cohesive.Sdk.Discovery;
using Npgsql;
using System.Text.Json;

namespace Cohesive.Semantics.Tests;

public sealed class DatabasePerformanceTests
{
    static DatabasePage Select(string table, string kind = "table") => DatabaseInspection.Inspect(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, source = "test", fixtures = new { },
            relations = new Dictionary<string, object> { [table] = new { kind } }
        }), table);

    [Fact]
    public async Task RejectsInvalidSelectorsBeforeConnectingAndRedactsSettings()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => DatabasePerformance.InspectAsync(
            Select("public.sample", "view"), null, "invalid"));
        await Assert.ThrowsAsync<ArgumentException>(() => DatabasePerformance.InspectAsync(
            Select("public.sample"), new string('a', 64), "invalid"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DatabasePerformance.InspectAsync(
            Select("public.sample"), null, "private_setting=secret"));
        Assert.DoesNotContain("secret", error.Message);
        var cloneError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DatabasePerformance.InspectCloningAsync("private_setting=secret"));
        Assert.DoesNotContain("secret", cloneError.Message);
    }

    sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Connection)) Skip = "Requires a disposable PostgreSQL database.";
        }
    }

    static string? Connection => Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING");

    [PostgresFact]
    public async Task CloneInspectionSeesOtherConnectionsAndCurrentRole()
    {
        await using var other = new NpgsqlConnection(Connection);
        await other.OpenAsync();
        await using var role = new NpgsqlCommand(
            "SELECT rolsuper OR rolcreatedb FROM pg_roles WHERE rolname = current_user", other);
        var result = await DatabasePerformance.InspectCloningAsync(Connection!);
        Assert.Equal((bool)(await role.ExecuteScalarAsync())!, result.CanCreateDatabase);
        Assert.True(result.OtherSessions);
    }

    [PostgresFact]
    public async Task BoundsIndexesAndPlansOnlyLiveTextColumns()
    {
        var table = "public.perf_" + Guid.NewGuid().ToString("N");
        var selected = Select(table);
        await using var db = NpgsqlDataSource.Create(Connection!);
        async Task Execute(string sql)
        {
            await using var command = db.CreateCommand(sql);
            await command.ExecuteNonQueryAsync();
        }
        await Execute($"CREATE TABLE {table}(location text, units int)");
        try
        {
            await Execute(string.Join(";", Enumerable.Range(0, 18).Select(_ => $"CREATE INDEX ON {table}(location)")));
            var stats = await DatabasePerformance.InspectAsync(selected, null, Connection!);
            Assert.Null(stats.GenericPlan);
            Assert.True(stats.IndexesTruncated);
            Assert.Equal(16, stats.Indexes.Length);
            var plan = await DatabasePerformance.InspectAsync(selected, "location", Connection!);
            Assert.NotEmpty(plan.GenericPlan!);
            Assert.Equal(stats.SequentialRowsRead, plan.SequentialRowsRead);
            Assert.Equal(stats.IndexEntriesRead, plan.IndexEntriesRead);
            foreach (var column in new[] { "units", "missing", "location = 'x'" })
                await Assert.ThrowsAsync<ArgumentException>(() => DatabasePerformance.InspectAsync(selected, column, Connection!));
            await Execute($"ALTER TABLE {table} ENABLE ROW LEVEL SECURITY");
            await Assert.ThrowsAsync<ArgumentException>(() => DatabasePerformance.InspectAsync(selected, null, Connection!));
        }
        finally
        {
            await Execute($"DROP TABLE {table}");
        }
    }
}
