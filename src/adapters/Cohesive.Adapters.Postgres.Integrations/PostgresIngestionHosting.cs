using Cohesive.Integrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Application-owned PostgreSQL data source shared by progress and record issue storage.</summary>
public static class PostgresIngestionHosting
{
    /// <summary>Register the default primary ledger and issue store without replacing explicit bindings.</summary>
    public static IServiceCollection AddPostgresIngestion(this IServiceCollection services)
    {
        services.TryAddSingleton<IIngestionLedger, PostgresIngestionLedger>();
        services.TryAddSingleton<IIngestionIssueStore, PostgresIngestionIssueStore>();
        services.TryAddSingleton<ICursorCoverageReader>(sp =>
        {
            var ledger = sp.GetRequiredService<IIngestionLedger>();
            var issues = sp.GetRequiredService<IIngestionIssueStore>();
            // Never bypass explicitly configured stores to read an unrelated default database.
            return ledger is PostgresIngestionLedger progress && issues is PostgresIngestionIssueStore isolated
                && ReferenceEquals(progress.Database, isolated.Database)
                ? new PostgresCursorCoverageReader(progress.Database)
                : new CursorCoverageReader(ledger, issues);
        });
        return services;
    }

    /// <summary>Explicit administrative operation. Prepare both stores before running the host.</summary>
    public static async Task MigratePostgresIngestionAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        var database = services.GetRequiredService<NpgsqlDataSource>();
        await PostgresIngestionLedger.MigrateAsync(database, ct);
        await PostgresIngestionIssueStore.MigrateAsync(database, ct);
    }
}
