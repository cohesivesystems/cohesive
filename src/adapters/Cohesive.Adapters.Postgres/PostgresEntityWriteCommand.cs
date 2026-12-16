using Cohesive.Adapters.Sql;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>One spare command for a fixed repository write template. Overlapping writes never wait or share parameters.</summary>
internal sealed class PostgresEntityWriteCommand(SqlCommandTemplate template)
{
    NpgsqlCommand? idle;

    internal SqlCommandTemplate Template => template;

    internal NpgsqlCommand Take() => Interlocked.Exchange(ref idle, null) ?? new NpgsqlCommand(template.Text);

    // Only successful executions return here. Release all caller state and detach
    // auto-prepared statements before publishing to a possibly different connector.
    internal void Return(NpgsqlCommand command)
    {
        PostgresNpgsqlExecution.ClearInputs(command);
        command.Transaction = null;
        command.Connection = null;
        command.CommandText = template.Text;
        if (Interlocked.CompareExchange(ref idle, command, null) is not null)
            command.Dispose();
    }
}
