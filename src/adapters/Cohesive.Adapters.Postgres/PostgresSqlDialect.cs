using Cohesive.Adapters.Sql;
using System.Collections.Immutable;

namespace Cohesive.Adapters.Postgres;

/// <summary>PostgreSQL identifier, parameter, and grammar policy for shared SQL construction.</summary>
public sealed class PostgresSqlDialect : SqlDialect
{
    /// <summary>Shared immutable PostgreSQL policy.</summary>
    public static PostgresSqlDialect Instance { get; } = new();
    /// <summary>Standard PostgreSQL identifier limit in UTF-8 bytes.</summary>
    public const int StandardMaxUtf8ByteLength = 63;
    /// <summary>Zero-operand intrinsic for PostgreSQL's wall-clock instant at expression evaluation.</summary>
    public const string ClockTimestampIntrinsic = "postgres.clock-timestamp/v1";
    internal const string InitialObservationVersion = "postgres.initial-observation-version/v1";
    internal const string Int32Cast = "postgres.int32/v1";
    internal const string Int64Cast = "postgres.int64/v1";
    internal const string NumericCast = "postgres.numeric/v1";
    private PostgresSqlDialect() { }
    /// <summary>Creates an identifier validated against PostgreSQL's exact name domain.</summary>
    /// <param name="value">Unquoted physical identifier.</param>
    /// <returns>A validated identifier usable by the shared construction layer.</returns>
    /// <exception cref="ArgumentException">The identifier is invalid or exceeds 63 UTF-8 bytes.</exception>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    public static SqlIdentifier Identifier(string value)
    {
        var identifier = new SqlIdentifier(value);
        Instance.ValidateIdentifier(identifier);
        return identifier;
    }
    /// <inheritdoc />
    public override string Name => "postgres/v1";
    /// <inheritdoc />
    public override void ValidateIdentifier(SqlIdentifier identifier)
    {
        if (SqlUtf8.GetByteCount(identifier.Value, nameof(identifier)) > StandardMaxUtf8ByteLength)
            throw new ArgumentException("A PostgreSQL identifier cannot exceed 63 UTF-8 bytes.", nameof(identifier));
    }
    /// <inheritdoc />
    public override void ValidateParameter(object? value)
    {
        if (value is DateTime timestamp && (timestamp.Kind != DateTimeKind.Unspecified || timestamp.Ticks % 10 != 0))
            throw new ArgumentException("A PostgreSQL civil timestamp must be unspecified-kind and microsecond-aligned.", nameof(value));
        if (value is DateTimeOffset instant && (instant.Offset != TimeSpan.Zero || instant.Ticks % 10 != 0))
            throw new ArgumentException("A PostgreSQL instant must be UTC and microsecond-aligned.", nameof(value));
    }
    /// <inheritdoc />
    public override void Require(SqlFeature feature)
    {
        if (!Enum.IsDefined(feature)) throw new SqlConstructionException(Name, feature.ToString(), "Use a supported PostgreSQL construct.");
    }
    /// <inheritdoc />
    public override string FunctionName(SqlFunction function) => function switch
    {
        SqlFunction.Length => "LENGTH",
        SqlFunction.Right => "RIGHT",
        SqlFunction.Lower => "LOWER",
        SqlFunction.Upper => "UPPER",
        SqlFunction.Left => "LEFT",
        SqlFunction.StringPosition => "STRPOS",
        _ => throw new ArgumentOutOfRangeException(nameof(function), function, "Unsupported SQL scalar function.")
    };

    /// <inheritdoc />
    public override void WriteIntrinsic(
        string intrinsic,
        ImmutableArray<SqlExpression> arguments,
        SqlExpressionWriter writer)
    {
        if (intrinsic == InitialObservationVersion)
        {
            if (arguments.IsDefault || !arguments.IsEmpty)
                throw new ArgumentException("The initial observation version accepts no operands.", nameof(arguments));
            writer.WriteSyntax("0::bigint");
            return;
        }
        if (intrinsic is Int32Cast or Int64Cast or NumericCast)
        {
            if (arguments.IsDefault || arguments.Length != 1)
                throw new ArgumentException("A PostgreSQL numeric cast requires one operand.", nameof(arguments));
            writer.WriteSyntax("CAST(");
            writer.WriteExpression(arguments[0]);
            writer.WriteSyntax(intrinsic switch
            {
                Int32Cast => " AS integer)",
                Int64Cast => " AS bigint)",
                _ => " AS numeric)"
            });
            return;
        }
        if (intrinsic != ClockTimestampIntrinsic)
        {
            base.WriteIntrinsic(intrinsic, arguments, writer);
            return;
        }
        if (arguments.IsDefault || arguments.Length != 0)
            throw new ArgumentException("The PostgreSQL clock timestamp intrinsic accepts no operands.", nameof(arguments));
        writer.WriteSyntax("CLOCK_TIMESTAMP()");
    }

    /// <inheritdoc />
    public override string FunctionName(SqlAggregateFunction function) => function switch
    {
        SqlAggregateFunction.Count => "COUNT",
        SqlAggregateFunction.Sum => "SUM",
        SqlAggregateFunction.Minimum => "MIN",
        SqlAggregateFunction.Maximum => "MAX",
        SqlAggregateFunction.Average => "AVG",
        SqlAggregateFunction.BooleanOr => "BOOL_OR",
        SqlAggregateFunction.BooleanAnd => "BOOL_AND",
        _ => throw new ArgumentOutOfRangeException(nameof(function), function, "Unsupported SQL aggregate function.")
    };

}
