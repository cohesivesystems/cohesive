using Cohesive.Adapters.Sql;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Exclusive commands for one fixed template and connection ownership mode.</summary>
internal sealed class PostgresEntityCommand(SqlCommandTemplate template, NpgsqlDataSource? source = null)
{
    // Bound retained commands independently of caller concurrency and connection pool size.
    // Only the references are allocated up front. A miss never waits for an active caller.
    internal const int Capacity = 16;
    readonly NpgsqlCommand?[] idle = new NpgsqlCommand?[Capacity];

    internal SqlCommandTemplate Template => template;

    internal NpgsqlCommand Take()
    {
        foreach (ref var slot in idle.AsSpan())
            if (Volatile.Read(ref slot) is not null && Interlocked.Exchange(ref slot, null) is { } command)
                return command;
        return source?.CreateCommand(template.Text) ?? new NpgsqlCommand(template.Text);
    }

    // Only successful executions return here, after the reader has closed. A data-source
    // command owns its own connection lifecycle. Other commands borrow the caller's.
    internal void Return(NpgsqlCommand command)
    {
        PostgresNpgsqlExecution.ClearInputs(command);
        if (source is null)
        {
            command.Transaction = null;
            command.Connection = null;
        }
        // Detach auto-preparation state before reuse on a different connector.
        command.CommandText = template.Text;
        foreach (ref var slot in idle.AsSpan())
            if (Interlocked.CompareExchange(ref slot, command, null) is null)
                return;
        command.Dispose();
    }
}
