using System.Linq.Expressions;
using System.Text.Json;
using Npgsql;

namespace Cohesive.Adapters.Postgres.Services;

internal sealed class StagedSource<T> where T : class, IStagedRow
{
    readonly Dictionary<string, Type> columns = new(StringComparer.Ordinal);
    internal Func<StagedPosition, NpgsqlDataReader, T> Read { get; }

    internal StagedSource()
    {
        if (typeof(T).GetConstructors() is not [var ctor] ||
            ctor.GetParameters().Count(p => p.ParameterType == typeof(StagedPosition)) != 1)
            throw new ArgumentException($"{typeof(T)} needs one public constructor with one StagedPosition.");

        var position = Expression.Parameter(typeof(StagedPosition));
        var row = Expression.Parameter(typeof(NpgsqlDataReader));
        var args = new List<Expression>();
        foreach (var parameter in ctor.GetParameters())
        {
            if (parameter.ParameterType == typeof(StagedPosition))
            {
                args.Add(position);
                continue;
            }

            var name = JsonNamingPolicy.SnakeCaseLower.ConvertName(parameter.Name!);
            if (!columns.TryAdd(name, parameter.ParameterType))
                throw new ArgumentException($"Duplicate source column '{name}' for {typeof(T)}.");
            // Resolve by name on each result. Staging can contain extra columns in any order.
            var ordinal = Expression.Call(row, nameof(NpgsqlDataReader.GetOrdinal), null, Expression.Constant(name));
            args.Add(Expression.Call(row, nameof(NpgsqlDataReader.GetFieldValue), [parameter.ParameterType], ordinal));
        }
        Read = Expression.Lambda<Func<StagedPosition, NpgsqlDataReader, T>>(
            Expression.New(ctor, args), position, row).Compile();
    }

    internal void Validate(NpgsqlDataReader reader)
    {
        var fields = Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, reader.GetFieldType);
        foreach (var (name, expected) in columns)
            if (!fields.TryGetValue(name, out var actual) || actual != expected)
                throw new InvalidOperationException($"Staged column '{name}' for {typeof(T).Name} requires {expected.Name}, found {actual?.Name ?? "no column"}.");
    }
}
