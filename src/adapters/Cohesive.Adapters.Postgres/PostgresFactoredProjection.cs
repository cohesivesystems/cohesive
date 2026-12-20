using System.Collections.Immutable;
using System.Data;
using Npgsql;
using Scalar = Cohesive.Adapters.Postgres.PostgresRelationQueryScalarType;

namespace Cohesive.Adapters.Postgres;

// Keep every distinct parent tuple, including inconsistent ones. No first-row
// assumption is needed, and the canonical assembler remains responsible for conflicts.
internal sealed class PostgresFactoredProjection
{
    const int Chunk = 1024;
    readonly ImmutableArray<Scalar> types;
    readonly int[] parents;
    readonly int[] children;
    internal string Sql { get; }

    internal PostgresFactoredProjection(string boundedSql, ImmutableArray<Scalar> types, int[] parentSlots)
    {
        this.types = types;
        parents = parentSlots;
        children = [.. Enumerable.Range(0, types.Length).Except(parents)];
        if (parents.Length == 0 || parents.Distinct().Count() != parents.Length || children.Length == 0
            || parents.Any(i => i < 0 || i >= types.Length) || !types.All(PostgresRelationQueryScalarCatalog.CanReadBuffered))
            throw new NotSupportedException("Factoring requires disjoint parent and child columns with buffered scalar decoders.");

        // Only generated ordinals enter the wrapper. Give every aggregate the
        // same explicit row order so NULLs and outer presence bits stay aligned.
        string Parent(int i) => types[i] == Scalar.Text ? $"r.c{i} COLLATE \"C\"" : $"r.c{i}";
        var aliases = string.Join(", ", Enumerable.Range(0, types.Length).Select(i => $"c{i}"));
        var fields = string.Join(", ", Enumerable.Range(0, types.Length).Select(i =>
            parents.Contains(i) ? Parent(i) : $"array_agg(r.c{i} ORDER BY r.n)"));
        var groups = string.Join(", ", parents.Select(Parent));
        Sql = $"SELECT {fields} FROM (SELECT src.*, row_number() OVER () AS n FROM ({boundedSql}) AS src({aliases})) AS r " +
            $"GROUP BY ((r.n - 1) / {Chunk}), {groups} ORDER BY min(r.n)";
    }

    internal async Task ReadAsync(NpgsqlDataSource source, PostgresNpgsqlCommand command, Action<object?[]> add,
        Func<Array[], int, bool> tryChild, CancellationToken token)
    {
        await using var native = source.CreateCommand(Sql);
        var row = new object?[types.Length];
        var columns = new Array[types.Length];
        var maximumRows = command.MaximumRows
            ?? throw new InvalidOperationException("Factored projection requires a complete-result row bound.");
        var remaining = maximumRows;
        await PostgresNpgsqlExecution.ConsumeRowsAsync(native, new(command), Decode, token, CommandBehavior.Default).ConfigureAwait(false);

        ValueTask Decode(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget, CancellationToken ct)
        {
            foreach (var i in parents)
                row[i] = reader.IsDBNull(i) ? null : PostgresRelationQueryScalarCatalog.ReadBuffered(reader, i, types[i], budget);
            foreach (var i in children)
                columns[i] = types[i] switch
                {
                    Scalar.Text => reader.GetFieldValue<string?[]>(i),
                    Scalar.Int32 => reader.GetFieldValue<int?[]>(i),
                    Scalar.Int64 => reader.GetFieldValue<long?[]>(i),
                    Scalar.Boolean => reader.GetFieldValue<bool?[]>(i),
                    _ => throw new NotSupportedException()
                };
            var count = columns[children[0]].Length;
            if (count > remaining) throw new PostgresNpgsqlResultRowLimitExceededException(maximumRows);
            remaining -= count;
            if (count is < 1 or > Chunk || children.Any(i => columns[i].Length != count))
                throw new InvalidOperationException("Invalid factored column lengths.");
            for (var index = 0; index < count; index++)
            {
                ct.ThrowIfCancellationRequested();
                // The first row admits or rejects the parent for this group.
                if (index != 0 && tryChild(columns, index)) continue;
                foreach (var i in children)
                    row[i] = columns[i] switch
                    {
                        string?[] text => text[index],
                        int?[] numbers => numbers[index],
                        long?[] longs => longs[index],
                        bool?[] flags => flags[index],
                        _ => throw new NotSupportedException()
                    };
                add(row);
            }
            return ValueTask.CompletedTask;
        }
    }
}
