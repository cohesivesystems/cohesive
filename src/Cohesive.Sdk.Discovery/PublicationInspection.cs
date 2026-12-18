using Cohesive.Adapters.Postgres;
using Npgsql;
using System.Text.Json;

namespace Cohesive.Sdk.Discovery;

internal static class PublicationInspection
{
    static string? Target => Environment.GetEnvironmentVariable("COHESIVE_PUBLICATION_TARGET");
    static string? Connection => Environment.GetEnvironmentVariable("COHESIVE_PUBLICATION_CONNECTION");
    internal static bool Enabled => !string.IsNullOrWhiteSpace(Target) && !string.IsNullOrWhiteSpace(Connection);

    internal static async Task<PublicationRuntime> ReadAsync(string? id, string? source, string? key, CancellationToken ct = default)
    {
        if (!Enabled) throw new InvalidOperationException("Configure a publication target and read-only connection.");
        if ((source == null) != (key == null))
            throw new ArgumentException("Supply both source and key, or omit both.");
        if (source != null && Environment.GetEnvironmentVariable("COHESIVE_PUBLICATION_EXPLAIN") != "1")
            throw new InvalidOperationException("Capture key lookup is disabled on this host.");
        PublicationRuntime result;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            await using var db = NpgsqlDataSource.Create(Connection!);
            result = source == null
                ? await PostgresPublicationInspection.ReadAsync(db, Target!, deadline.Token)
                : await PostgresPublicationInspection.ExplainAsync(db, Target!, source, key!, deadline.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is NpgsqlException or ArgumentException
            or TimeoutException or OperationCanceledException or InvalidOperationException or KeyNotFoundException
            or InvalidDataException or JsonException or FormatException)
        {
            throw new InvalidOperationException("Cannot inspect this publication. Check source, capture key, target, database access and retained configuration.");
        }
        if (id != null && id != result.Publication)
            throw new ArgumentException("Unknown publication. Omit id to inspect the configured publication.");
        return result;
    }
}
