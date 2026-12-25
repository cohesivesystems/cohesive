using System.Runtime.CompilerServices;
using Cohesive.Storage;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

public sealed partial class PostgresPersistenceRegistration
{
    // Separate plans avoid replanning a dependent CTE chain under the last row lock.
    // A single Sync at the end makes the first error stop all subsequent statements.
    sealed class OrderedWrites(PostgresEntityRepository repository, Step[] steps)
    {
        readonly PostgresIdlePool<NpgsqlBatch> idle = new();
        readonly string[] texts = [Fence(repository.LocalReplace.Text), .. steps.Select(Insert)];

        // PostgreSQL normally treats a missed UPDATE as success. Require exactly one
        // returned row before proceeding: OFFSET 0 returns the confirmation, OFFSET -1
        // raises SQLSTATE 2201X and stops the batch before the first INSERT. The mapped
        // key limits the update to one row. No other command uses OFFSET.
        static string Fence(string update) => $"""
            WITH changed AS ({update})
            SELECT 1 OFFSET (SELECT CASE count(*) WHEN 1 THEN 0 ELSE -1 END FROM changed)
            """;

        static string Insert(Step step)
        {
            var mapping = step.Creation.Writer.Mapping;
            var dialect = PostgresSqlDialect.Instance;
            var columns = mapping.Fields.Select(field => field.Column.ToSql(dialect))
                .Append(mapping.VersionColumn.ToSql(dialect));
            var values = mapping.Fields.Select((_, i) => "$" + (i + 1)).Append("0::bigint");
            return $"INSERT INTO {mapping.Table.ToSql(dialect)} ({string.Join(", ", columns)}) " +
                $"VALUES ({string.Join(", ", values)}) RETURNING 1";
        }

        internal NpgsqlBatch Take()
        {
            if (idle.Take() is { } batch) return batch;
            var fresh = new NpgsqlBatch { EnableErrorBarriers = false };
            foreach (var text in texts) fresh.BatchCommands.Add(new(text));
            return fresh;
        }

        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        internal async ValueTask<int> ExecuteAsync(NpgsqlBatch batch, NpgsqlTransaction transaction,
            string[] names, CancellationToken token)
        {
            batch.Connection = transaction.Connection;
            batch.Transaction = transaction;
            var completed = -1;
            try
            {
                await using var reader = await batch.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false))
                    throw new InvalidOperationException("Missing atomic update confirmation.");
                // Each RETURNING result identifies the exact prefix even when
                // consecutive creations target the same primary key and table.
                for (completed = 0; completed < steps.Length; completed++)
                    if (!await reader.NextResultAsync(token).ConfigureAwait(false)
                        || !await reader.ReadAsync(token).ConfigureAwait(false))
                        throw new InvalidOperationException("Missing atomic insert result.");
                if (await reader.NextResultAsync(token).ConfigureAwait(false))
                    throw new InvalidOperationException("Extra atomic insert result.");
            }
            catch (PostgresException error) when (completed < 0 && error.SqlState == PostgresErrorCodes.InvalidRowCountInResultOffsetClause
                && error.Where is null && error.InternalQuery is null)
            {
                throw new ObservationConcurrencyConflictException("Locked update lost its version fence.", error);
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation
                && error.Where is null && (uint)completed < (uint)steps.Length
                && steps[completed].Creation.Writer.Mapping.Table is var table
                && error.SchemaName == table.SchemaName?.Value && error.TableName == table.TableName.Value
                && error.ConstraintName == names[completed])
            {
                batch.Dispose();
                return completed;
            }

            batch.Transaction = null;
            batch.Connection = null;
            for (var i = 0; i < texts.Length; i++)
            {
                var command = batch.BatchCommands[i];
                for (var j = 0; j < command.Parameters.Count; j++)
                    command.Parameters[j].Value = null;
                command.CommandText = texts[i];
            }
            idle.Return(batch);
            return completed;
        }
    }
}
