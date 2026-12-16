using Cohesive.Api.Execution.Services;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Services;

/// <summary>Register PostgreSQL staged imports with the application host.</summary>
public static class StagedImportServices
{
    /// <summary>Share one worker between background execution and batch controls.</summary>
    /// <typeparam name="T">Unique input type for this import.</typeparam>
    /// <param name="services">Host services including a singleton NpgsqlDataSource.</param>
    /// <param name="bind">Bind the worker to the application database.</param>
    /// <returns>The same service collection.</returns>
    /// <exception cref="InvalidOperationException">The input already identifies another import.</exception>
    public static IServiceCollection AddStagedImport<T>(this IServiceCollection services,
        Func<NpgsqlDataSource, PostgresStagedImport<T>> bind) where T : class, IStagedRow
    {
        ArgumentNullException.ThrowIfNull(bind);
        if (services.Any(s => s.ServiceType == typeof(IStagedImport<T>)))
            throw new InvalidOperationException($"An import is already registered for {typeof(T)}.");
        services.AddSingleton<IStagedImport<T>>(p => bind(p.GetRequiredService<NpgsqlDataSource>()));
        return services.AddHostedService(p => (PostgresStagedImport<T>)p.GetRequiredService<IStagedImport<T>>());
    }
}
