using Cohesive.Adapters.Sql;
using Cohesive.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Integrations;

/// <summary>Claims due entities in one statement. HTTP runs after the claim commits, with no connection held.</summary>
public sealed class PostgresDeliveryWorker : BackgroundService
{
    readonly NpgsqlDataSource database;
    readonly PostgresEntityRepository repository;
    readonly string partition;
    readonly ILogger logger;
    readonly PostgresDeliveryOptions options;
    readonly DeliveryRoute[] routes;
    readonly string claim;
    readonly int routeIndex;

    internal PostgresDeliveryWorker(NpgsqlDataSource database, PostgresEntityRepository repository,
        PostgresEntityRepositoryMapping mapping, string partition, ILogger logger, PostgresDeliveryOptions options,
        DeliveryRoute[] routes)
    {
        this.database = database;
        this.repository = repository;
        this.partition = partition;
        this.logger = logger;
        this.options = options;
        this.routes = routes;
        var dialect = PostgresSqlDialect.Instance;
        var table = mapping.Table.ToSql(dialect);
        var due = PostgresSqlDialect.Identifier(options.DueColumn).ToSql(dialect);
        var id = mapping.FieldByName[mapping.IdentityField].Column.ToSql(dialect);
        var scope = mapping.FieldByName[mapping.PartitionField].Column.ToSql(dialect);
        var pending = string.Join(" OR ", routes.Select(r => $"({r.Predicate})"));
        var choose = string.Join(" ", routes.Select((r, i) => $"WHEN {r.Predicate} THEN {i}"));
        // Preserve the repository's read layout, including the post-claim concurrency token.
        var columns = string.Join(", ", mapping.Fields.Select(f => $"e.{f.Column.ToSql(dialect)}"));
        routeIndex = mapping.Fields.Length + 2;
        claim = $"""
            WITH due AS (
                SELECT e.{id} AS subject, CASE {choose} END AS route
                FROM {table} e
                WHERE e.{scope} = $1 AND e.{due} <= statement_timestamp() AND ({pending})
                ORDER BY e.{due}, e.{id} LIMIT $2 FOR UPDATE SKIP LOCKED
            )
            UPDATE {table} e SET {due} = clock_timestamp() + $3
            FROM due WHERE e.{scope} = $1 AND e.{id} = due.subject
            RETURNING {columns}, e.{mapping.VersionColumn.ToSql(dialect)}, e.xmin, due.route
            """;
    }

    /// <summary>Attempt a bounded batch and return the number claimed, including deferred or superseded replies.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        if (System.Transactions.Transaction.Current != null)
            throw new InvalidOperationException("Entity delivery requires independent commits.");
        var batch = new List<(DeliveryRoute Route, EntitySnapshot Snapshot)>();
        await using (var command = database.CreateCommand(claim))
        {
            command.Parameters.AddWithValue(partition);
            command.Parameters.AddWithValue(options.Parallelism);
            command.Parameters.AddWithValue(options.RetryAfter);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                batch.Add((routes[reader.GetInt32(routeIndex)], repository.ReadSnapshot(reader, null)));
        }

        await Parallel.ForEachAsync(batch, new ParallelOptions
        {
            CancellationToken = cancellationToken, MaxDegreeOfParallelism = options.Parallelism
        }, (item, ct) => new ValueTask(item.Route.Deliver(item.Snapshot, ct))).ConfigureAwait(false);
        return batch.Count;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await RunOnceAsync(stoppingToken).ConfigureAwait(false) > 0) continue;
            }
            catch (NpgsqlException error) when (error.IsTransient)
            {
                logger.LogWarning(error, "Entity delivery database unavailable in {Partition}.", partition);
            }
            await Task.Delay(options.IdleDelay, stoppingToken).ConfigureAwait(false);
        }
    }
}
