using Cohesive.Adapters.Sql;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Cohesive.Model;
using Cohesive.Relations.Execution;
using Npgsql;
using NpgsqlTypes;

namespace Cohesive.Adapters.Postgres;

internal readonly record struct PostgresNpgsqlParameter(
    object Value,
    PostgresRelationQueryScalarType? ScalarType,
    bool IsArray);

internal sealed record PostgresNpgsqlCommand(
    string Text,
    ImmutableArray<PostgresNpgsqlParameter> Parameters,
    ImmutableArray<PostgresRelationQueryScalarType> ResultTypes,
    long MaximumResultBytes,
    int? MaximumRows = null,
    bool PermitTemporalValues = true);

// Position is one-based, like PostgreSQL placeholders. Zero denotes an
// already bound command. A prepared scalar invocation never mutates its template.
internal readonly record struct PostgresNpgsqlArgument(int Position, object Value)
{
    internal PostgresNpgsqlParameter Apply(int index, PostgresNpgsqlParameter parameter) =>
        Position == index + 1 ? parameter with { Value = Value } : parameter;
}

internal readonly record struct PostgresNpgsqlInvocation(PostgresNpgsqlCommand Command, PostgresNpgsqlArgument Argument = default)
{
    // Executors that own a raw command can retain it.
    internal PostgresNpgsqlCommand Materialize()
    {
        if (Argument.Position == 0) return Command;
        var slots = Command.Parameters.AsSpan().ToArray();
        var index = Argument.Position - 1;
        slots[index] = Argument.Apply(index, slots[index]);
        return Command with { Parameters = System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(slots) };
    }
}

internal sealed record PostgresNpgsqlCommandResult(
    ImmutableArray<ImmutableArray<object?>> Rows);

internal delegate ValueTask<PostgresNpgsqlCommandResult> PostgresNpgsqlCommandExecutor(
    PostgresNpgsqlCommand command,
    CancellationToken cancellationToken);

internal static class PostgresNpgsqlExecution
{
    // Limit the cleared workspace kept by a prepared projection, independently
    // of the row and byte admission limits enforced on every execution.
    internal const int MaximumRetainedSlots = 1024;

    internal const string DisableInfinityConversionsSwitch = "Npgsql.DisableDateTimeInfinityConversions";

    internal static async ValueTask<PostgresNpgsqlCommandResult> ExecuteAsync(
        NpgsqlDataSource dataSource,
        PostgresNpgsqlCommand sourceCommand,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var command = dataSource.CreateCommand(sourceCommand.Text);
        return await ExecuteCommandAsync(
            command,
            new(sourceCommand),
            cancellationToken).ConfigureAwait(false);
    }

    internal static PostgresNpgsqlCommandExecutor CreateTransactionExecutor(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        RequireActiveTransaction(connection, transaction);
        return ExecuteInTransactionAsync;

        async ValueTask<PostgresNpgsqlCommandResult> ExecuteInTransactionAsync(
            PostgresNpgsqlCommand sourceCommand,
            CancellationToken cancellationToken)
        {
            RequireActiveTransaction(connection, transaction);
            await using var command = connection.CreateCommand();
            command.CommandText = sourceCommand.Text;
            command.Transaction = transaction;
            return await ExecuteCommandAsync(
                command,
                new(sourceCommand),
                cancellationToken).ConfigureAwait(false);
        }
    }

    internal static async ValueTask<ImmutableArray<T>> ExecuteRowsAsync<T>(NpgsqlDataSource dataSource,
        PostgresNpgsqlCommand sourceCommand,
        Func<NpgsqlDataReader, PostgresNpgsqlResultBudget, CancellationToken, ValueTask<T>> decode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        await using var command = dataSource.CreateCommand(sourceCommand.Text);
        return await ExecuteCommandRowsAsync(command, new(sourceCommand), decode, cancellationToken).ConfigureAwait(false);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal static async ValueTask<PostgresNpgsqlCommandResult> ExecuteCommandAsync(NpgsqlCommand command,
        PostgresNpgsqlInvocation invocation, CancellationToken cancellationToken)
    {
        var types = invocation.Command.ResultTypes;
        return new(await ExecuteCommandRowsAsync(command, invocation, DecodeRaw, cancellationToken).ConfigureAwait(false));
        ValueTask<ImmutableArray<object?>> DecodeRaw(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget,
            CancellationToken token) => ReadRawRowAsync(reader, types, budget, token);
    }

    internal static async ValueTask<ImmutableArray<object?>> ReadRawRowAsync(NpgsqlDataReader reader,
        ImmutableArray<PostgresRelationQueryScalarType> types, PostgresNpgsqlResultBudget budget, CancellationToken token)
    {
        var values = new object?[types.Length];
        await DecodeValuesAsync(reader, types, budget, values, token).ConfigureAwait(false);
        return System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(values);
    }

    internal static void ClearInputs(NpgsqlCommand command)
    {
        for (var i = 0; i < command.Parameters.Count; i++)
            command.Parameters[i].Value = null;
    }

    internal static void BindParameters(NpgsqlCommand command, ImmutableArray<PostgresNpgsqlParameter> parameters,
        ImmutableArray<PostgresRelationQueryScalarType> resultTypes, bool permitTemporalValues) =>
        BindParameters(command.Parameters, parameters, resultTypes, permitTemporalValues);

    internal static void BindParameters(NpgsqlParameterCollection destination, ImmutableArray<PostgresNpgsqlParameter> parameters,
        ImmutableArray<PostgresRelationQueryScalarType> resultTypes, bool permitTemporalValues, bool rebind = false,
        PostgresNpgsqlArgument argument = default)
    {
        if (argument.Position < 0 || argument.Position > parameters.Length || (argument.Position != 0 && argument.Value is null))
            throw new ArgumentException("Invalid scalar parameter position or value.");
        PostgresNpgsqlParameter At(int index) => argument.Apply(index, parameters[index]);

        var temporalMetadata = resultTypes.Any(IsTemporal);
        var temporalValues = temporalMetadata;
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = At(i);
            if (parameter.ScalarType is not { } type || !IsTemporal(type)) continue;
            temporalMetadata = true;
            temporalValues |= parameter.Value is not DBNull;
        }
        if (temporalValues && !permitTemporalValues)
            throw new NotSupportedException("This command does not admit temporal values.");
        if (temporalValues || (temporalMetadata && permitTemporalValues)) RequireExactTemporalSwitch();
        if (rebind && destination.Count != parameters.Length)
            throw new InvalidOperationException("The reusable command parameter count changed.");
        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = At(i);
            if (parameter.ScalarType is null && (parameter.Value is not DBNull || parameter.IsArray))
                throw new ArgumentException("An untyped PostgreSQL parameter must be a scalar SQL null.", nameof(parameters));
            var type = parameter.ScalarType is { } scalar
                ? PostgresRelationQueryScalarCatalog.ToNpgsqlDbType(scalar, parameter.IsArray)
                : NpgsqlDbType.Unknown;
            if (!rebind)
                destination.Add(new NpgsqlParameter { NpgsqlDbType = type, Value = parameter.Value });
            else if (destination[i].NpgsqlDbType != type)
                throw new InvalidOperationException("The reusable command parameter type changed.");
        }
        if (rebind)
            for (var i = 0; i < parameters.Length; i++)
                destination[i].Value = At(i).Value;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    static async ValueTask<ImmutableArray<T>> ExecuteCommandRowsAsync<T>(
        NpgsqlCommand command, PostgresNpgsqlInvocation invocation,
        Func<NpgsqlDataReader, PostgresNpgsqlResultBudget, CancellationToken, ValueTask<T>> decode,
        CancellationToken cancellationToken)
    {
        var rows = ImmutableArray.CreateBuilder<T>();
        await ConsumeRowsAsync(command, invocation, Collect, cancellationToken).ConfigureAwait(false);
        return rows.ToImmutable();

        async ValueTask Collect(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget, CancellationToken token) =>
            rows.Add(await decode(reader, budget, token).ConfigureAwait(false));
    }

    // These internal I/O operations have a single consumer. Each caller awaits
    // the returned ValueTask once, so the runtime can recycle its suspended state.
    // Public readers still return ordinary Tasks and own their results.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    static async ValueTask ConsumeProjectionAsync(NpgsqlDataSource source, NpgsqlTransaction? transaction,
        PostgresNpgsqlInvocation invocation, CancellationToken token, PostgresSingletonProjection? singleton,
        NpgsqlCommand? reusable, bool wholeRow, int physicalWidth,
        Func<NpgsqlDataReader, PostgresNpgsqlResultBudget, CancellationToken, ValueTask> decode)
    {
        // Use the same physical projection and header checks on either connection.
        var sql = singleton?.Sql ?? invocation.Command.Text;
        if (transaction is not null && reusable is not null)
            throw new ArgumentException("A reusable command cannot borrow a transaction.", nameof(reusable));
        if (reusable is not null && reusable.CommandText != sql)
            throw new InvalidOperationException("The reusable command belongs to a different projection.");
        var native = reusable ?? (transaction is null ? source.CreateCommand(sql) : TransactionCommand(transaction));
        await using var owned = reusable is null ? native : null;
        await ConsumeRowsAsync(native, invocation, decode, token,
            wholeRow ? CommandBehavior.Default : CommandBehavior.SequentialAccess, physicalWidth).ConfigureAwait(false);

        NpgsqlCommand TransactionCommand(NpgsqlTransaction current)
        {
            var connection = current.Connection ?? throw new InvalidOperationException("The supplied transaction is no longer active.");
            RequireActiveTransaction(connection, current);
            return new NpgsqlCommand(sql, connection, current);
        }
    }

    // Default mode lets ReadAsync fetch one entire wire row. Never use it
    // for a finite retention policy that needs early rejection during I/O.
    static bool CanBufferRow(PostgresNpgsqlCommand command) => command.MaximumResultBytes == long.MaxValue
        && command.ResultTypes.All(PostgresRelationQueryScalarCatalog.CanReadBuffered);

    internal static ValueTask ProjectNestedAsync<TResult>(NpgsqlDataSource source, NpgsqlTransaction? transaction,
        PostgresNpgsqlInvocation invocation, PostgresNestedProjection<TResult>.Buffer rows, CancellationToken token,
        NpgsqlCommand? reusable, bool utf8Text = false, string? restored = null)
    {
        var types = invocation.Command.ResultTypes;
        // The row keeps its logical layout. Even an input omitted from the
        // wire counts once per admitted row, before reading its other fields.
        var offset = restored is null ? 0 : 1;
        var charge = restored is null ? 0 : Encoding.UTF8.GetByteCount(restored);
        return ConsumeProjectionAsync(source, transaction, invocation, token, null, reusable,
            wholeRow: false, types.Length - offset, Decode);

        ValueTask Decode(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget, CancellationToken cancellation)
        {
            var row = rows.NextRow(types.Length);
            if (restored is not null)
            {
                budget.Consume(charge);
                row[0] = PostgresArrayCell.FromText(restored);
            }
            var decoder = new RowDecoder(types, false, rows.ScalarBytes, utf8Text, rows.Modes, rows.PreviousRow, offset);
            return decoder.ReadAsync(reader, budget, cancellation, row);
        }
    }

    internal static ValueTask ProjectArrayAsync<TResult>(NpgsqlDataSource source, NpgsqlTransaction? transaction,
        PostgresNpgsqlInvocation invocation, PostgresArrayProjection<TResult>.Buffer page, CancellationToken token,
        NpgsqlCommand? reusable, bool utf8Text)
    {
        var command = invocation.Command;
        var buffered = CanBufferRow(command);
        return ConsumeProjectionAsync(source, transaction, invocation, token, null, reusable, buffered,
            command.ResultTypes.Length, Decode);

        ValueTask Decode(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget, CancellationToken cancellation)
        {
            var row = page.NextRow();
            if (row.Length != command.ResultTypes.Length)
                throw new InvalidOperationException("The native row width differs from its compiled projection.");
            var decoder = new RowDecoder(command.ResultTypes, buffered, page.ScalarBytes, utf8Text, page.Modes, page.PreviousRow);
            return decoder.ReadAsync(reader, budget, cancellation, row);
        }
    }

    // A decoder borrows one exclusively leased workspace. The preceding row is
    // eligible for text reuse only after reading and charging the current field.
    readonly struct RowDecoder(ImmutableArray<PostgresRelationQueryScalarType> types, bool buffered,
        byte[] scalarBytes, bool utf8Text, PostgresArrayReadMode[] modes, PostgresArrayCell[]? previousRow, int offset = 0)
    {
        internal ValueTask ReadAsync(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget,
            CancellationToken cancellation, PostgresArrayCell[] row)
        {
            cancellation.ThrowIfCancellationRequested();
            // Keep completed headers and payloads in the row loop. The decoder
            // writes directly into the leased row, including when it resumes.
            for (var i = offset; i < row.Length; i++)
            {
                if (buffered)
                {
                    cancellation.ThrowIfCancellationRequested();
                    row[i] = reader.IsDBNull(i - offset) ? default
                        : PostgresRelationQueryScalarCatalog.ReadBufferedCell(reader, i - offset, types[i], budget);
                    continue;
                }

                var header = reader.IsDBNullAsync(i - offset, cancellation);
                if (!header.IsCompletedSuccessfully)
                    return ResumeAsync(reader, budget, cancellation, row, i, header, default);
                if (header.Result)
                {
                    row[i] = default;
                    continue;
                }

                var payload = ReadValue(reader, budget, cancellation, row, i);
                if (!payload.IsCompletedSuccessfully)
                    return ResumeAsync(reader, budget, cancellation, row, i, null, payload);
                payload.GetAwaiter().GetResult();
            }
            return ValueTask.CompletedTask;
        }

        async ValueTask ResumeAsync(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget,
            CancellationToken cancellation, PostgresArrayCell[] row, int i, Task<bool>? header, ValueTask payload)
        {
            if (header is null)
            {
                await payload.ConfigureAwait(false);
                i++;
            }
            for (; i < row.Length; i++)
            {
                if (await (header ?? reader.IsDBNullAsync(i - offset, cancellation)).ConfigureAwait(false))
                    row[i] = default;
                else
                    await ReadValue(reader, budget, cancellation, row, i).ConfigureAwait(false);
                header = null;
            }
        }

        ValueTask ReadValue(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget,
            CancellationToken cancellation, PostgresArrayCell[] row, int i) =>
            PostgresRelationQueryScalarCatalog.ReadArrayCellAsync(reader, i - offset,
                types[i], budget, cancellation, row, scalarBytes, utf8Text, modes, previousRow, offset);
    }

    internal static ValueTask ProjectAsync(NpgsqlDataSource source, NpgsqlTransaction? transaction,
        PostgresNpgsqlCommand command, Action<object?[]> accept, CancellationToken token,
        Func<NpgsqlDataReader, PostgresNpgsqlResultBudget, bool>? tryBuffered = null,
        PostgresSingletonProjection? singleton = null, NpgsqlCommand? session = null)
    {
        var values = new object?[command.ResultTypes.Length];
        var seenParent = false;
        var physicalWidth = values.Length - (singleton?.PresenceSources.Length ?? 0);
        var wholeRow = CanBufferRow(command);
        if (singleton is not null && !wholeRow)
            throw new InvalidOperationException("Singleton decoding requires a fully buffered provider row.");
        return ConsumeProjectionAsync(source, transaction, new(command), token, singleton, session, wholeRow, physicalWidth, Decode);

        // A buffered row is already resident after ReadAsync. Keep the per-row
        // callback synchronous and enter the async decoder only for sequential IO.
        ValueTask Decode(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget, CancellationToken cancellation)
        {
            if (!wholeRow) return DecodeSequentialAsync(reader, budget, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (singleton is { HasHeader: true } && reader.IsDBNull(singleton.Identity) != seenParent)
                throw new InvalidOperationException("Unexpected singleton parent header.");
            if (tryBuffered?.Invoke(reader, budget) == true) return ValueTask.CompletedTask;
            for (var i = 0; i < physicalWidth; i++)
            {
                if (seenParent && singleton is not null && singleton.ParentSlots[i]) continue;
                values[i] = reader.IsDBNull(i) ? null
                    : PostgresRelationQueryScalarCatalog.ReadBuffered(reader, i, command.ResultTypes[i], budget);
            }
            singleton?.RestorePresence(values);
            seenParent = singleton is not null;
            accept(values);
            return ValueTask.CompletedTask;
        }

        async ValueTask DecodeSequentialAsync(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget,
            CancellationToken cancellation)
        {
            await DecodeValuesAsync(reader, command.ResultTypes, budget, values, cancellation).ConfigureAwait(false);
            accept(values);
        }
    }

    static async ValueTask DecodeValuesAsync(NpgsqlDataReader reader, ImmutableArray<PostgresRelationQueryScalarType> types,
        PostgresNpgsqlResultBudget budget, object?[] values, CancellationToken token)
    {
        for (var i = 0; i < values.Length; i++)
            values[i] = await reader.IsDBNullAsync(i, token).ConfigureAwait(false) ? null
                : await PostgresRelationQueryScalarCatalog.ReadPositionedAsync(reader, i, types[i], budget, token).ConfigureAwait(false);
    }

    // As with ProjectAsync, never cache or re-await the returned ValueTask.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ConsumeRowsAsync(NpgsqlCommand command, PostgresNpgsqlInvocation invocation,
        Func<NpgsqlDataReader, PostgresNpgsqlResultBudget, CancellationToken, ValueTask> consume,
        CancellationToken cancellationToken, CommandBehavior behavior = CommandBehavior.SequentialAccess, int? physicalWidth = null)
    {
        var sourceCommand = invocation.Command;
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(sourceCommand);
        cancellationToken.ThrowIfCancellationRequested();
        if (sourceCommand.MaximumResultBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(sourceCommand),
                sourceCommand.MaximumResultBytes,
                "A PostgreSQL command result byte bound must be positive.");
        }
        if (sourceCommand.MaximumRows is <= 0) throw new ArgumentOutOfRangeException(nameof(sourceCommand));
        // Validate the complete parameter shape before rebinding a reused command.
        BindParameters(command.Parameters, sourceCommand.Parameters, sourceCommand.ResultTypes,
            sourceCommand.PermitTemporalValues, command.Parameters.Count != 0, invocation.Argument);

        await using var reader = await command
            .ExecuteReaderAsync(behavior, cancellationToken)
            .ConfigureAwait(false);
        var expected = physicalWidth ?? sourceCommand.ResultTypes.Length;
        if (reader.FieldCount != expected)
        {
            throw new InvalidOperationException(
                $"PostgreSQL returned {reader.FieldCount} columns for a projection of {expected} columns.");
        }

        var budget = new PostgresNpgsqlResultBudget(sourceCommand.MaximumResultBytes);
        var count = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (sourceCommand.MaximumRows is { } maximumRows && count == maximumRows)
                throw new PostgresNpgsqlResultRowLimitExceededException(maximumRows);
            await consume(reader, budget, cancellationToken).ConfigureAwait(false);
            count++;
        }
    }

    static void RequireActiveTransaction(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (!ReferenceEquals(transaction.Connection, connection))
        {
            throw new ArgumentException(
                "The PostgreSQL transaction must be active on the supplied connection.",
                nameof(transaction));
        }
        if (connection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException(
                "A transaction-bound PostgreSQL executor requires an open caller-owned connection.");
        }
    }

    internal static void RequireExactTemporalSemantics(PostgresNpgsqlTemporalSemantics temporalSemantics)
    {
        if (temporalSemantics != PostgresNpgsqlTemporalSemantics.InfinityConversionsDisabledBeforeInitialization)
        {
            throw new InvalidOperationException(
                "Exact PostgreSQL temporal reads require explicit caller evidence that infinity conversions were disabled before every Npgsql operation in the process.");
        }
        RequireExactTemporalSwitch();
    }

    static void RequireExactTemporalSwitch()
    {
        if (!AppContext.TryGetSwitch(DisableInfinityConversionsSwitch, out var disabled) || !disabled)
        {
            throw new InvalidOperationException(
                $"Exact PostgreSQL temporal reads require AppContext switch '{DisableInfinityConversionsSwitch}' to remain enabled so finite CLR endpoints cannot be conflated with PostgreSQL infinity.");
        }
    }

    internal static bool IsTemporal(PostgresRelationQueryScalarType scalarType) => scalarType is
        PostgresRelationQueryScalarType.Date
        or PostgresRelationQueryScalarType.Timestamp
        or PostgresRelationQueryScalarType.TimestampWithTimeZone;
}

/// <summary>The complete PostgreSQL result would exceed the configured row bound.</summary>
public sealed class PostgresNpgsqlResultRowLimitExceededException : RelationQueryResultLimitExceededException
{
    internal PostgresNpgsqlResultRowLimitExceededException(int maximumRows)
        : base("Native query exceeded its complete-result row bound.") => MaximumRows = maximumRows;

    /// <summary>The largest permitted number of rows in the complete result.</summary>
    public int MaximumRows { get; }
}

/// <summary>The complete PostgreSQL result would exceed the decoded byte budget.</summary>
public sealed class PostgresNpgsqlResultByteLimitExceededException : RelationQueryResultLimitExceededException
{
    internal PostgresNpgsqlResultByteLimitExceededException(long maximumBytes)
        : base($"The PostgreSQL provider result exceeds its physical {maximumBytes.ToString(CultureInfo.InvariantCulture)}-byte retention bound.")
    {
        MaximumBytes = maximumBytes;
    }

    /// <summary>The configured byte budget for the complete result.</summary>
    public long MaximumBytes { get; }
}

internal sealed class PostgresNpgsqlResultBudget
{
    internal PostgresNpgsqlResultBudget(long maximumBytes)
    {
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes), maximumBytes, "A PostgreSQL provider result byte bound must be positive.");
        MaximumBytes = maximumBytes;
    }

    internal long MaximumBytes { get; }

    internal long ConsumedBytes { get; private set; }

    internal void Consume(int byteCount)
    {
        EnsureAvailable(byteCount);
        ConsumedBytes += byteCount;
    }

    internal void EnsureAvailable(int byteCount)
    {
        if (byteCount < 0)
            throw new ArgumentOutOfRangeException(nameof(byteCount), byteCount, "A retained byte count cannot be negative.");
        if (byteCount > MaximumBytes - ConsumedBytes)
            throw new PostgresNpgsqlResultByteLimitExceededException(MaximumBytes);
    }
}

internal static class PostgresNpgsqlBoundedResult
{
    internal const int ByteSegmentLength = 8 * 1024;
    const int CharacterSegmentLength = 4 * 1024;
    static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async ValueTask<byte[]> ReadBytesAsync(
        Stream source,
        PostgresNpgsqlResultBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        cancellationToken.ThrowIfCancellationRequested();

        List<ByteSegment> segments = [];
        byte[]? current = null;
        var currentLength = 0;
        var totalLength = 0;
        try
        {
            while (true)
            {
                current ??= ArrayPool<byte>.Shared.Rent(ByteSegmentLength);
                var read = await source.ReadAsync(
                    current.AsMemory(currentLength, ByteSegmentLength - currentLength),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    if (currentLength > 0)
                    {
                        segments.Add(new(current, currentLength));
                        current = null;
                    }
                    break;
                }

                budget.Consume(read);
                currentLength = checked(currentLength + read);
                totalLength = checked(totalLength + read);
                if (currentLength == ByteSegmentLength)
                {
                    segments.Add(new(current, currentLength));
                    current = null;
                    currentLength = 0;
                }
            }

            var result = GC.AllocateUninitializedArray<byte>(totalLength);
            var offset = 0;
            foreach (var segment in segments)
            {
                segment.Buffer.AsSpan(0, segment.Length).CopyTo(result.AsSpan(offset));
                offset += segment.Length;
            }
            return result;
        }
        finally
        {
            if (current is not null)
                ArrayPool<byte>.Shared.Return(current);
            foreach (var segment in segments)
                ArrayPool<byte>.Shared.Return(segment.Buffer);
        }
    }

    internal static async ValueTask<string> ReadTextAsync(
        TextReader source,
        PostgresNpgsqlResultBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        cancellationToken.ThrowIfCancellationRequested();

        List<CharacterSegment>? segments = null;
        char[]? current = null;
        byte[]? encoded = null;
        var currentLength = 0;
        var totalLength = 0;
        Encoder? encoder = null;
        try
        {
            while (true)
            {
                current ??= ArrayPool<char>.Shared.Rent(CharacterSegmentLength);
                var read = await source.ReadAsync(
                    current.AsMemory(currentLength, CharacterSegmentLength - currentLength),
                    cancellationToken).ConfigureAwait(false);
                // ASCII has one byte per character. After the first non-ASCII
                // chunk the encoder must see every chunk, including a possible
                // low surrogate at the start of the next provider read.
                var chunk = current.AsSpan(currentLength, read);
                if (encoder is null && Ascii.IsValid(chunk))
                    budget.Consume(read);
                else
                {
                    encoder ??= SqlUtf8.CreateEncoder();
                    encoded ??= ArrayPool<byte>.Shared.Rent(SqlUtf8.GetMaximumByteCount(CharacterSegmentLength));
                    encoder.Convert(chunk, encoded, flush: read == 0, out var chars, out var bytes, out var complete);
                    if (!complete || chars != chunk.Length)
                        throw new InvalidOperationException("The bounded UTF-8 encoder did not consume its maximum-sized input buffer.");
                    budget.Consume(bytes);
                }

                if (read == 0)
                {
                    if (segments is null)
                        return SqlUtf8.RequireText(new string(current, 0, currentLength), nameof(source));
                    if (currentLength > 0)
                    {
                        segments.Add(new(current, currentLength));
                        current = null;
                    }
                    break;
                }

                currentLength = checked(currentLength + read);
                totalLength = checked(totalLength + read);
                if (currentLength == CharacterSegmentLength)
                {
                    segments ??= [];
                    segments.Add(new(current, currentLength));
                    current = null;
                    currentLength = 0;
                }
            }

            return SqlUtf8.RequireText(Join(segments, totalLength), nameof(source));
        }
        finally
        {
            if (encoded is not null)
                ArrayPool<byte>.Shared.Return(encoded);
            if (current is not null)
                ArrayPool<char>.Shared.Return(current);
            if (segments is not null)
                foreach (var segment in segments)
                    ArrayPool<char>.Shared.Return(segment.Buffer);
        }
    }

    static string Join(List<CharacterSegment> segments, int length) =>
        string.Create(length, segments, static (destination, parts) =>
        {
            foreach (var part in parts)
            {
                part.Buffer.AsSpan(0, part.Length).CopyTo(destination);
                destination = destination[part.Length..];
            }
        });

    internal static string DecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Contains((byte)0))
            throw new ArgumentException("A SQL text value cannot contain a zero character.");
        return StrictUtf8.GetString(bytes);
    }

    // The caller owns the positioned column stream. Strict decoding makes its
    // wire length the exact UTF-8 charge, including a leading U+FEFF.
    internal static async ValueTask<string> ReadUtf8Async(Stream source, int length,
        PostgresNpgsqlResultBudget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget.EnsureAvailable(length);
        var decoder = StrictUtf8.GetDecoder();
        List<CharacterSegment> segments = [];
        var bytes = ArrayPool<byte>.Shared.Rent(ByteSegmentLength);
        char[]? current = null;
        var used = 0;
        var total = 0;
        try
        {
            for (int remaining = length; remaining > 0;)
            {
                token.ThrowIfCancellationRequested();
                int count = Math.Min(remaining, ByteSegmentLength);
                await source.ReadExactlyAsync(bytes.AsMemory(0, count), token).ConfigureAwait(false);
                remaining -= count;
                var input = bytes.AsSpan(0, count);
                if (input.Contains((byte)0))
                    throw new ArgumentException("A SQL text value cannot contain a zero character.");
                while (!input.IsEmpty)
                {
                    current ??= ArrayPool<char>.Shared.Rent(CharacterSegmentLength);
                    decoder.Convert(input, current.AsSpan(used), flush: remaining == 0,
                        out int consumed, out int written, out _);
                    input = input[consumed..];
                    used += written;
                    total = checked(total + written);
                    // The next scalar may need a UTF-16 surrogate pair.
                    if (current.Length - used < 2)
                    {
                        segments.Add(new(current, used));
                        current = null;
                        used = 0;
                    }
                }
            }
            if (current is not null)
            {
                segments.Add(new(current, used));
                current = null;
            }
            budget.Consume(length);
            return Join(segments, total);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
            if (current is not null)
                ArrayPool<char>.Shared.Return(current, clearArray: true);
            foreach (var segment in segments)
                ArrayPool<char>.Shared.Return(segment.Buffer, clearArray: true);
        }
    }

    readonly record struct ByteSegment(byte[] Buffer, int Length);

    readonly record struct CharacterSegment(char[] Buffer, int Length);
}

internal enum PostgresArrayReadMode : byte
{
    Unknown,
    Provider,
    Utf8,
    Int32,
    Int64
}

internal static class PostgresRelationQueryScalarCatalog
{
    sealed record ScalarMetadata(PostgresRelationQueryScalarType Type, ScalarTypeKind SemanticKind, string SchemaName,
        PostgresRelationQueryValueEncoding Encoding, NpgsqlDbType NativeType, bool Toast, uint[] TypeIds);
    // One row owns each scalar's semantic, schema, wire and native metadata.
    static readonly ScalarMetadata[] Metadata =
        [
            new(PostgresRelationQueryScalarType.Boolean, ScalarTypeKind.Bool, "boolean", PostgresRelationQueryValueEncoding.Boolean, NpgsqlDbType.Boolean, false, [16]),
            new(PostgresRelationQueryScalarType.Int32, ScalarTypeKind.Int32, "integer", PostgresRelationQueryValueEncoding.Int32, NpgsqlDbType.Integer, false, [23]),
            new(PostgresRelationQueryScalarType.Int64, ScalarTypeKind.Int64, "bigint", PostgresRelationQueryValueEncoding.Int64, NpgsqlDbType.Bigint, false, [20]),
            new(PostgresRelationQueryScalarType.Numeric, ScalarTypeKind.Decimal, "numeric", PostgresRelationQueryValueEncoding.Numeric, NpgsqlDbType.Numeric, true, [1700]),
            new(PostgresRelationQueryScalarType.Text, ScalarTypeKind.String, "text", PostgresRelationQueryValueEncoding.Text, NpgsqlDbType.Text, true, [25, 1042, 1043]),
            new(PostgresRelationQueryScalarType.Uuid, ScalarTypeKind.Guid, "uuid", PostgresRelationQueryValueEncoding.Uuid, NpgsqlDbType.Uuid, false, [2950]),
            new(PostgresRelationQueryScalarType.Date, ScalarTypeKind.Date, "date", PostgresRelationQueryValueEncoding.Date, NpgsqlDbType.Date, false, [1082]),
            new(PostgresRelationQueryScalarType.Timestamp, ScalarTypeKind.DateTime, "timestamp without time zone", PostgresRelationQueryValueEncoding.Timestamp, NpgsqlDbType.Timestamp, false, [1114]),
            new(PostgresRelationQueryScalarType.TimestampWithTimeZone, ScalarTypeKind.Instant, "timestamp with time zone", PostgresRelationQueryValueEncoding.TimestampWithTimeZone, NpgsqlDbType.TimestampTz, false, [1184]),
            new(PostgresRelationQueryScalarType.Bytea, ScalarTypeKind.Bytes, "bytea", PostgresRelationQueryValueEncoding.Bytea, NpgsqlDbType.Bytea, true, [17]),
        ];
    static readonly IReadOnlyDictionary<ScalarTypeKind, PostgresRelationQueryScalarType> SemanticTypes =
        Metadata.ToDictionary(x => x.SemanticKind, x => x.Type);
    static ScalarMetadata Get(PostgresRelationQueryScalarType type) => (uint)type < Metadata.Length && Metadata[(int)type].Type == type
        ? Metadata[(int)type] : throw new ArgumentOutOfRangeException(nameof(type));
    internal static string SchemaTypeName(PostgresRelationQueryScalarType type) => Get(type).SchemaName;
    internal static bool MayUseUnchangedToast(PostgresRelationQueryScalarType type) => Get(type).Toast;

    internal static bool HasProjectedPayloadThatMayUseUnchangedToast(
        PostgresRelationQueryTableBinding table)
    {
        ArgumentNullException.ThrowIfNull(table);
        foreach (var field in table.Fields)
        {
            if (MayUseUnchangedToast(field.ScalarType))
                return true;
        }
        foreach (var reference in table.RelationshipReferences)
        {
            if (MayUseUnchangedToast(reference.ScalarType))
                return true;
        }
        return false;
    }

    internal static bool TryFromSemanticType(
        TypeRef? type,
        out PostgresRelationQueryScalarType scalarType)
    {
        if (type is EntityReferenceTypeRef or EnumTypeRef)
        {
            scalarType = PostgresRelationQueryScalarType.Text;
            return true;
        }
        scalarType = default;
        return type is ScalarTypeRef scalar && SemanticTypes.TryGetValue(scalar.Kind, out scalarType);
    }

    internal static PostgresRelationQueryValueEncoding ToValueEncoding(PostgresRelationQueryScalarType type) => Get(type).Encoding;
    internal static NpgsqlDbType ToNpgsqlDbType(PostgresRelationQueryScalarType type, bool array) =>
        Get(type).NativeType | (array ? NpgsqlDbType.Array : 0);
    internal static bool AcceptsPostgresType(PostgresRelationQueryScalarType type, uint effectiveDataTypeId) =>
        (uint)type < Metadata.Length && Metadata[(int)type].TypeIds.Contains(effectiveDataTypeId);

    internal static async ValueTask<object> ReadPgOutputAsync(
        Npgsql.Replication.PgOutput.ReplicationValue value,
        PostgresRelationQueryScalarType scalarType,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();
        var text = await value.Get<string>(cancellationToken).ConfigureAwait(false);
        return ParsePgOutputText(text, scalarType);
    }

    internal static object ParsePgOutputText(
        string value,
        PostgresRelationQueryScalarType scalarType)
    {
        ArgumentNullException.ThrowIfNull(value);
        return scalarType switch
        {
            PostgresRelationQueryScalarType.Boolean => value switch
            {
                "t" => true,
                "f" => false,
                _ => throw InvalidPgOutputText(scalarType)
            },
            PostgresRelationQueryScalarType.Int32 => ParseCanonicalInt32(value, scalarType),
            PostgresRelationQueryScalarType.Int64 => ParseCanonicalInt64(value, scalarType),
            PostgresRelationQueryScalarType.Numeric => ParseCanonicalNumeric(value, scalarType),
            PostgresRelationQueryScalarType.Text => SqlUtf8.RequireText(value, nameof(value)),
            PostgresRelationQueryScalarType.Uuid => ParseCanonicalUuid(value, scalarType),
            PostgresRelationQueryScalarType.Date => ParseCanonicalDate(value, scalarType),
            PostgresRelationQueryScalarType.Timestamp =>
                ParseCanonicalTimestamp(value.AsSpan(), scalarType),
            PostgresRelationQueryScalarType.TimestampWithTimeZone =>
                ParseCanonicalTimestampWithTimeZone(value, scalarType),
            PostgresRelationQueryScalarType.Bytea => ParseCanonicalBytea(value, scalarType),
            _ => throw new ArgumentOutOfRangeException(
                nameof(scalarType),
                scalarType,
                "Unsupported PostgreSQL scalar type.")
        };
    }

    static int ParseCanonicalInt32(
        string value,
        PostgresRelationQueryScalarType scalarType) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
        && string.Equals(parsed.ToString(CultureInfo.InvariantCulture), value, StringComparison.Ordinal)
            ? parsed
            : throw InvalidPgOutputText(scalarType);

    static long ParseCanonicalInt64(
        string value,
        PostgresRelationQueryScalarType scalarType) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
        && string.Equals(parsed.ToString(CultureInfo.InvariantCulture), value, StringComparison.Ordinal)
            ? parsed
            : throw InvalidPgOutputText(scalarType);

    static decimal ParseCanonicalNumeric(
        string value,
        PostgresRelationQueryScalarType scalarType)
    {
        if (!IsCanonicalNumeric(value)
            || !decimal.TryParse(
                value,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out var parsed)
            || !string.Equals(
                parsed.ToString(CultureInfo.InvariantCulture),
                value,
                StringComparison.Ordinal))
        {
            throw InvalidPgOutputText(scalarType);
        }
        return parsed;
    }

    static bool IsCanonicalNumeric(string value)
    {
        if (value.Length == 0 || value[0] == '+')
            return false;
        var index = value[0] == '-' ? 1 : 0;
        if (index == value.Length)
            return false;
        if (value[index] == '0' && index + 1 < value.Length && value[index + 1] != '.')
            return false;
        var integralDigits = 0;
        while (index < value.Length && value[index] is >= '0' and <= '9')
        {
            integralDigits++;
            index++;
        }
        if (integralDigits == 0)
            return false;
        if (index == value.Length)
            return value[0] != '-' || value != "-0";
        if (value[index++] != '.' || index == value.Length)
            return false;
        while (index < value.Length)
        {
            if (value[index] is < '0' or > '9')
                return false;
            index++;
        }
        return value[0] != '-' || decimal.TryParse(
            value,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var parsed) && parsed != decimal.Zero;
    }

    static Guid ParseCanonicalUuid(
        string value,
        PostgresRelationQueryScalarType scalarType) =>
        Guid.TryParseExact(value, "D", out var parsed)
        && string.Equals(parsed.ToString("D", CultureInfo.InvariantCulture), value, StringComparison.Ordinal)
            ? parsed
            : throw InvalidPgOutputText(scalarType);

    static DateOnly ParseCanonicalDate(
        string value,
        PostgresRelationQueryScalarType scalarType) =>
        value.Length == 10
        && DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var parsed)
        && string.Equals(parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), value, StringComparison.Ordinal)
            ? parsed
            : throw InvalidPgOutputText(scalarType);

    static DateTime ParseCanonicalTimestamp(
        ReadOnlySpan<char> value,
        PostgresRelationQueryScalarType scalarType)
    {
        if (value.Length < 19
            || !DateTime.TryParseExact(
                value[..19],
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var parsed))
        {
            throw InvalidPgOutputText(scalarType);
        }
        parsed = DateTime.SpecifyKind(parsed, DateTimeKind.Unspecified);
        if (value.Length == 19)
            return parsed;
        if (value[19] != '.' || value.Length is < 21 or > 26 || value[^1] == '0')
            throw InvalidPgOutputText(scalarType);
        var microseconds = 0;
        for (var index = 20; index < value.Length; index++)
        {
            if (value[index] is < '0' or > '9')
                throw InvalidPgOutputText(scalarType);
            microseconds = checked((microseconds * 10) + value[index] - '0');
        }
        for (var index = value.Length - 20; index < 6; index++)
            microseconds *= 10;
        return parsed.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond);
    }

    static DateTimeOffset ParseCanonicalTimestampWithTimeZone(
        string value,
        PostgresRelationQueryScalarType scalarType)
    {
        var offsetStart = -1;
        for (var index = 19; index < value.Length; index++)
        {
            if (value[index] is '+' or '-')
            {
                offsetStart = index;
                break;
            }
        }
        if (offsetStart < 0)
            throw InvalidPgOutputText(scalarType);
        var timestamp = ParseCanonicalTimestamp(value.AsSpan(0, offsetStart), scalarType);
        var offset = ParseCanonicalOffset(value.AsSpan(offsetStart), scalarType);
        try
        {
            return RequireInstant(new DateTimeOffset(timestamp, offset).ToUniversalTime());
        }
        catch (ArgumentException)
        {
            throw InvalidPgOutputText(scalarType);
        }
    }

    static TimeSpan ParseCanonicalOffset(
        ReadOnlySpan<char> value,
        PostgresRelationQueryScalarType scalarType)
    {
        if (value.Length is not (3 or 6 or 9)
            || value[0] is not ('+' or '-')
            || !TryParseTwoDigits(value[1..3], out var hours)
            || value.Length >= 6
                && (value[3] != ':' || !TryParseTwoDigits(value[4..6], out _))
            || value.Length == 9
                && (value[6] != ':' || !TryParseTwoDigits(value[7..9], out _)))
        {
            throw InvalidPgOutputText(scalarType);
        }
        var minutes = value.Length >= 6
            ? ((value[4] - '0') * 10) + value[5] - '0'
            : 0;
        var seconds = value.Length == 9
            ? ((value[7] - '0') * 10) + value[8] - '0'
            : 0;
        if (minutes >= 60
            || seconds >= 60
            || value[0] == '-' && hours == 0 && minutes == 0 && seconds == 0
            || value.Length == 6 && minutes == 0
            || value.Length == 9 && seconds == 0)
        {
            throw InvalidPgOutputText(scalarType);
        }
        try
        {
            var offset = new TimeSpan(hours, minutes, seconds);
            return value[0] == '-' ? -offset : offset;
        }
        catch (ArgumentOutOfRangeException)
        {
            throw InvalidPgOutputText(scalarType);
        }
    }

    static bool TryParseTwoDigits(ReadOnlySpan<char> value, out int result)
    {
        result = 0;
        if (value.Length != 2
            || value[0] is < '0' or > '9'
            || value[1] is < '0' or > '9')
        {
            return false;
        }
        result = ((value[0] - '0') * 10) + value[1] - '0';
        return true;
    }

    static byte[] ParseCanonicalBytea(
        string value,
        PostgresRelationQueryScalarType scalarType)
    {
        if (value.StartsWith("\\x", StringComparison.Ordinal))
        {
            if ((value.Length & 1) != 0)
                throw InvalidPgOutputText(scalarType);
            for (var index = 2; index < value.Length; index++)
            {
                if (value[index] is not (>= '0' and <= '9')
                    and not (>= 'a' and <= 'f'))
                {
                    throw InvalidPgOutputText(scalarType);
                }
            }
            return Convert.FromHexString(value.AsSpan(2));
        }

        var result = new byte[value.Length];
        var outputIndex = 0;
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character != '\\')
            {
                if (character is < (char)0x20 or > (char)0x7e)
                    throw InvalidPgOutputText(scalarType);
                result[outputIndex++] = checked((byte)character);
                continue;
            }
            if (++index >= value.Length)
                throw InvalidPgOutputText(scalarType);
            if (value[index] == '\\')
            {
                result[outputIndex++] = (byte)'\\';
                continue;
            }
            if (index + 2 >= value.Length
                || value[index] is < '0' or > '3'
                || value[index + 1] is < '0' or > '7'
                || value[index + 2] is < '0' or > '7')
            {
                throw InvalidPgOutputText(scalarType);
            }
            result[outputIndex++] = checked((byte)(
                ((value[index] - '0') << 6)
                | ((value[index + 1] - '0') << 3)
                | value[index + 2] - '0'));
            index += 2;
        }
        return outputIndex == result.Length
            ? result
            : result.AsSpan(0, outputIndex).ToArray();
    }

    static FormatException InvalidPgOutputText(
        PostgresRelationQueryScalarType scalarType) => new(
        $"pgoutput text is not canonical for PostgreSQL scalar '{scalarType}'.");

    internal static bool CanReadBuffered(PostgresRelationQueryScalarType type) =>
        type is PostgresRelationQueryScalarType.Text or PostgresRelationQueryScalarType.Boolean
            or PostgresRelationQueryScalarType.Int32 or PostgresRelationQueryScalarType.Int64;

    static readonly object TrueValue = true;
    static readonly object FalseValue = false;

    // Only for a row already read asynchronously in full. Charge the same
    // physical scalar sizes as the incremental reader, including hidden flags.
    internal static object ReadBuffered(NpgsqlDataReader reader, int ordinal,
        PostgresRelationQueryScalarType type, PostgresNpgsqlResultBudget budget)
    {
        switch (type)
        {
            case PostgresRelationQueryScalarType.Text:
                var text = reader.GetString(ordinal);
                budget.Consume(SqlUtf8.GetByteCount(text, nameof(text)));
                return text;
            case PostgresRelationQueryScalarType.Boolean:
                budget.Consume(sizeof(bool));
                return reader.GetBoolean(ordinal) ? TrueValue : FalseValue;
            case PostgresRelationQueryScalarType.Int32:
                budget.Consume(sizeof(int));
                return reader.GetInt32(ordinal);
            case PostgresRelationQueryScalarType.Int64:
                budget.Consume(sizeof(long));
                return reader.GetInt64(ordinal);
            default:
                throw new ArgumentOutOfRangeException(nameof(type));
        }
    }

    // Npgsql fixes the physical type for an ordinal across the entire result.
    // Resolve it on the first non-null value, never across executions.
    static PostgresArrayReadMode ArrayMode(NpgsqlDataReader reader, int ordinal,
        PostgresRelationQueryScalarType type, bool utf8Text)
    {
        if (!AcceptsPostgresType(type, reader.GetDataTypeOID(ordinal))) return PostgresArrayReadMode.Provider;
        return type switch
        {
            PostgresRelationQueryScalarType.Text when utf8Text && reader.GetFieldType(ordinal) == typeof(string) => PostgresArrayReadMode.Utf8,
            PostgresRelationQueryScalarType.Int32 when reader.GetFieldType(ordinal) == typeof(int) => PostgresArrayReadMode.Int32,
            PostgresRelationQueryScalarType.Int64 when reader.GetFieldType(ordinal) == typeof(long) => PostgresArrayReadMode.Int64,
            _ => PostgresArrayReadMode.Provider
        };
    }

    // The ordinal is non-null and positioned. Keep integer values typed until
    // construction, including provider conversions from other physical widths.
    internal static ValueTask ReadArrayCellAsync(NpgsqlDataReader reader, int ordinal,
        PostgresRelationQueryScalarType type, PostgresNpgsqlResultBudget budget, CancellationToken token,
        PostgresArrayCell[] row, byte[] scalarBytes, bool utf8Text = false, PostgresArrayReadMode[]? modes = null,
        PostgresArrayCell[]? previousRow = null, int offset = 0)
    {
        token.ThrowIfCancellationRequested();
        // Provider calls use physical ordinals. Cached modes, preceding values
        // and pending writes all use the corresponding logical slot.
        var slot = ordinal + offset;
        if (type == PostgresRelationQueryScalarType.Boolean)
        {
            budget.Consume(sizeof(bool));
            var flag = reader.GetFieldValueAsync<bool>(ordinal, token);
            if (!flag.IsCompletedSuccessfully) return FinishBooleanAsync(row, slot, flag);
            row[slot] = Boolean(flag.Result);
            return default;
        }

        var mode = modes?[slot] ?? PostgresArrayReadMode.Unknown;
        if (mode == PostgresArrayReadMode.Unknown)
        {
            mode = ArrayMode(reader, ordinal, type, utf8Text);
            if (modes is not null) modes[slot] = mode;
        }

        // Keep the positioned read and the completed transfer in the same
        // frame. Only construct a Memory slice for the actual wire length.
        int expectedWidth = 0;
        string? previous = null;
        if (mode == PostgresArrayReadMode.Utf8)
        {
            // A rejected short field must still be readable at this ordinal.
            if (budget.MaximumBytes - budget.ConsumedBytes < scalarBytes.Length)
                budget.EnsureAvailable(checked((int)reader.GetBytes(ordinal, 0, null, 0, 0)));
            previous = previousRow?[slot].Reference as string;
        }
        else if (mode is PostgresArrayReadMode.Int32 or PostgresArrayReadMode.Int64)
        {
            expectedWidth = mode == PostgresArrayReadMode.Int32 ? sizeof(int) : sizeof(long);
            if (expectedWidth > scalarBytes.Length)
                return StoreAsync(row, slot, ReadConvertedIntegerAsync(reader, ordinal, type, budget, token));
            budget.Consume(expectedWidth);
        }
        else
            return StoreAsync(row, slot, ReadProviderCellAsync(reader, ordinal, type, budget, token));

        var stream = reader.GetStream(ordinal);
        ValueTask<int> read;
        int length;
        try
        {
            length = checked((int)stream.Length);
            if (mode == PostgresArrayReadMode.Utf8)
            {
                if (length > scalarBytes.Length)
                    return ReadLongTextAsync(row, slot, stream, length, budget, token);
                budget.Consume(length);
            }
            else if (length != expectedWidth)
                throw new InvalidDataException("The PostgreSQL field length differs from the expected wire width.");
            read = stream.ReadAsync(scalarBytes.AsMemory(0, length), token);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        // Never inspect a ValueTask result twice. A partial or pending read
        // transfers stream ownership and the exact remaining range to FinishAsync.
        if (!read.IsCompletedSuccessfully)
            return FinishAsync(row, slot, stream, scalarBytes.AsMemory(0, length), read, mode, token, previous);
        var count = read.Result;
        if (count != length)
            return FinishAsync(row, slot, stream, scalarBytes.AsMemory(0, length), new(count), mode, token, previous);
        stream.Dispose();
        row[slot] = Decode(scalarBytes.AsSpan(0, length), mode, previous);
        return default;

        static PostgresArrayCell Boolean(bool value) => PostgresArrayCell.FromObject(value ? TrueValue : FalseValue);

        static async ValueTask FinishBooleanAsync(PostgresArrayCell[] row, int ordinal, Task<bool> flag) =>
            row[ordinal] = Boolean(await flag.ConfigureAwait(false));

        static async ValueTask StoreAsync(PostgresArrayCell[] row, int ordinal, ValueTask<PostgresArrayCell> pending) =>
            row[ordinal] = await pending.ConfigureAwait(false);

        static async ValueTask ReadLongTextAsync(PostgresArrayCell[] row, int ordinal, Stream stream, int length,
            PostgresNpgsqlResultBudget budget, CancellationToken token)
        {
            await using (stream.ConfigureAwait(false))
            {
                if (length > PostgresNpgsqlBoundedResult.ByteSegmentLength)
                {
                    var value = await PostgresNpgsqlBoundedResult.ReadUtf8Async(stream, length, budget, token)
                        .ConfigureAwait(false);
                    row[ordinal] = PostgresArrayCell.FromText(value);
                    return;
                }

                budget.Consume(length);
                var rented = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    await stream.ReadExactlyAsync(rented.AsMemory(0, length), token).ConfigureAwait(false);
                    row[ordinal] = Decode(rented.AsSpan(0, length), PostgresArrayReadMode.Utf8, null);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented, clearArray: true);
                }
            }
        }

        static async ValueTask FinishAsync(PostgresArrayCell[] row, int ordinal, Stream stream, Memory<byte> bytes,
            ValueTask<int> pending, PostgresArrayReadMode mode, CancellationToken token, string? previous)
        {
            await using (stream.ConfigureAwait(false))
            {
                var count = await pending.ConfigureAwait(false);
                await stream.ReadExactlyAsync(bytes[count..], token).ConfigureAwait(false);
                row[ordinal] = Decode(bytes.Span, mode, previous);
            }
        }

        static PostgresArrayCell Decode(ReadOnlySpan<byte> bytes, PostgresArrayReadMode mode, string? previous)
        {
            if (mode == PostgresArrayReadMode.Int32)
                return PostgresArrayCell.FromInt32(BinaryPrimitives.ReadInt32BigEndian(bytes));
            if (mode == PostgresArrayReadMode.Int64)
                return PostgresArrayCell.FromInt64(BinaryPrimitives.ReadInt64BigEndian(bytes));
            // ASCII equality proves an exact match with already decoded text.
            // Always charge and read the entire field, including on a match.
            if (previous is not null && Ascii.Equals(bytes, previous.AsSpan()))
                return PostgresArrayCell.FromText(previous);
            return PostgresArrayCell.FromText(PostgresNpgsqlBoundedResult.DecodeUtf8(bytes));
        }
    }

    internal static PostgresArrayCell ReadBufferedCell(NpgsqlDataReader reader, int ordinal,
        PostgresRelationQueryScalarType type, PostgresNpgsqlResultBudget budget)
    {
        if (type == PostgresRelationQueryScalarType.Int32)
        {
            budget.Consume(sizeof(int));
            return PostgresArrayCell.FromInt32(reader.GetInt32(ordinal));
        }
        if (type == PostgresRelationQueryScalarType.Int64)
        {
            budget.Consume(sizeof(long));
            return PostgresArrayCell.FromInt64(reader.GetInt64(ordinal));
        }
        return PostgresArrayCell.FromObject(ReadBuffered(reader, ordinal, type, budget));
    }

    static ValueTask<PostgresArrayCell> ReadProviderCellAsync(NpgsqlDataReader reader, int ordinal,
        PostgresRelationQueryScalarType type, PostgresNpgsqlResultBudget budget, CancellationToken token)
    {
        if (type is PostgresRelationQueryScalarType.Int32 or PostgresRelationQueryScalarType.Int64)
            return ReadConvertedIntegerAsync(reader, ordinal, type, budget, token);

        // A pending read must still be awaited exactly once.
        var read = ReadPositionedAsync(reader, ordinal, type, budget, token);
        return read.IsCompletedSuccessfully
            ? new(PostgresArrayCell.FromObject(read.Result))
            : FinishAsync(read);

        static async ValueTask<PostgresArrayCell> FinishAsync(ValueTask<object> pending) =>
            PostgresArrayCell.FromObject(await pending.ConfigureAwait(false));
    }

    static async ValueTask<PostgresArrayCell> ReadConvertedIntegerAsync(NpgsqlDataReader reader, int ordinal,
        PostgresRelationQueryScalarType type, PostgresNpgsqlResultBudget budget, CancellationToken token)
    {
        if (type == PostgresRelationQueryScalarType.Int64)
        {
            budget.Consume(sizeof(long));
            return PostgresArrayCell.FromInt64(await reader.GetFieldValueAsync<long>(ordinal, token).ConfigureAwait(false));
        }
        budget.Consume(sizeof(int));
        return PostgresArrayCell.FromInt32(await reader.GetFieldValueAsync<int>(ordinal, token).ConfigureAwait(false));
    }

    // The caller must first await IsDBNullAsync on this ordinal. That advances
    // the sequential reader through the field header without consuming its value.
    internal static ValueTask<object> ReadPositionedAsync(
        NpgsqlDataReader reader,
        int ordinal,
        PostgresRelationQueryScalarType scalarType,
        PostgresNpgsqlResultBudget budget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(budget);
        cancellationToken.ThrowIfCancellationRequested();
        if (scalarType != PostgresRelationQueryScalarType.Text ||
            budget.MaximumBytes - budget.ConsumedBytes >= int.MaxValue)
            return ReadScalarAsync(reader, ordinal, scalarType, budget, cancellationToken);

        // Npgsql 10.0.3 gives us either a StreamReader over the column or a
        // prepared reader over an already decoded string. The latter never
        // needs I/O or a wire-length probe. Charge the actual UTF-8 size once.
        var text = reader.GetTextReader(ordinal);
        if (text is StreamReader stream)
            return ReadStreamAsync(stream, budget, cancellationToken);
        using (text)
        {
            var value = text.ReadToEnd();
            budget.Consume(SqlUtf8.GetTextByteCount(value, nameof(value)));
            return new(value);
        }

        static async ValueTask<object> ReadStreamAsync(StreamReader stream,
            PostgresNpgsqlResultBudget budget, CancellationToken token)
        {
            using (stream)
                return await PostgresNpgsqlBoundedResult.ReadTextAsync(stream, budget, token).ConfigureAwait(false);
        }
    }

    static async ValueTask<object> ReadScalarAsync(NpgsqlDataReader reader, int ordinal,
        PostgresRelationQueryScalarType scalarType, PostgresNpgsqlResultBudget budget, CancellationToken cancellationToken)
    {
        switch (scalarType)
        {
            case PostgresRelationQueryScalarType.Text:
                // The remaining budget covers even the signed 32-bit wire length limit.
                var value = await reader.GetFieldValueAsync<string>(ordinal, cancellationToken).ConfigureAwait(false);
                budget.Consume(SqlUtf8.GetByteCount(value, nameof(value)));
                return value;
            case PostgresRelationQueryScalarType.Bytea:
                await using (var bytes = await reader.GetStreamAsync(ordinal, cancellationToken).ConfigureAwait(false))
                {
                    return await PostgresNpgsqlBoundedResult
                        .ReadBytesAsync(bytes, budget, cancellationToken)
                        .ConfigureAwait(false);
                }
            case PostgresRelationQueryScalarType.Boolean:
                budget.Consume(sizeof(bool));
                return await reader.GetFieldValueAsync<bool>(ordinal, cancellationToken).ConfigureAwait(false)
                    ? TrueValue : FalseValue;
            case PostgresRelationQueryScalarType.Int32:
                budget.Consume(sizeof(int));
                return await reader.GetFieldValueAsync<int>(ordinal, cancellationToken).ConfigureAwait(false);
            case PostgresRelationQueryScalarType.Int64:
                budget.Consume(sizeof(long));
                return await reader.GetFieldValueAsync<long>(ordinal, cancellationToken).ConfigureAwait(false);
            case PostgresRelationQueryScalarType.Numeric:
                budget.Consume(sizeof(decimal));
                return await reader.GetFieldValueAsync<decimal>(ordinal, cancellationToken).ConfigureAwait(false);
            case PostgresRelationQueryScalarType.Uuid:
                budget.Consume(16);
                return await reader.GetFieldValueAsync<Guid>(ordinal, cancellationToken).ConfigureAwait(false);
            case PostgresRelationQueryScalarType.Date:
                budget.Consume(sizeof(int));
                return await reader.GetFieldValueAsync<DateOnly>(ordinal, cancellationToken).ConfigureAwait(false);
            case PostgresRelationQueryScalarType.Timestamp:
                budget.Consume(sizeof(long));
                return RequireCivilTimestamp(
                    await reader.GetFieldValueAsync<DateTime>(ordinal, cancellationToken).ConfigureAwait(false));
            case PostgresRelationQueryScalarType.TimestampWithTimeZone:
                budget.Consume(sizeof(long));
                return RequireInstant(
                    await reader.GetFieldValueAsync<DateTime>(ordinal, cancellationToken).ConfigureAwait(false));
            default:
                throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, "Unsupported PostgreSQL scalar type.");
        }
    }

    internal static ObservationValue ToObservationValue(
        object value,
        PostgresRelationQueryScalarType scalarType) => scalarType switch
        {
            PostgresRelationQueryScalarType.Boolean => ObservationValue.FromBool((bool)value),
            PostgresRelationQueryScalarType.Int32 => ObservationValue.FromInt64((int)value),
            PostgresRelationQueryScalarType.Int64 => ObservationValue.FromInt64((long)value),
            PostgresRelationQueryScalarType.Numeric => ObservationValue.FromDecimal((decimal)value),
            PostgresRelationQueryScalarType.Text => ObservationValue.FromString((string)value),
            PostgresRelationQueryScalarType.Uuid => ObservationValue.FromString(((Guid)value).ToString("D", CultureInfo.InvariantCulture)),
            PostgresRelationQueryScalarType.Date => ObservationValue.FromDateOnly((DateOnly)value),
            PostgresRelationQueryScalarType.Timestamp => ObservationValue.FromString(((DateTime)value).ToString("O", CultureInfo.InvariantCulture)),
            PostgresRelationQueryScalarType.TimestampWithTimeZone => ObservationValue.FromDateTimeOffset(ToInstant(value)),
            PostgresRelationQueryScalarType.Bytea => ObservationValue.FromBytes((byte[])value),
            _ => throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, "Unsupported PostgreSQL scalar type.")
        };

    internal static string FormatKey(
        object value,
        PostgresRelationQueryScalarType scalarType) => scalarType switch
        {
            PostgresRelationQueryScalarType.Boolean => (bool)value ? "true" : "false",
            PostgresRelationQueryScalarType.Int32 => ((int)value).ToString(CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.Int64 => ((long)value).ToString(CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.Numeric => ((decimal)value).ToString("G29", CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.Text => (string)value,
            PostgresRelationQueryScalarType.Uuid => ((Guid)value).ToString("D", CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.Date => ((DateOnly)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.Timestamp => ((DateTime)value).ToString("O", CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.TimestampWithTimeZone => ToInstant(value).ToString("O", CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.Bytea => Convert.ToBase64String((byte[])value),
            _ => throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, "Unsupported PostgreSQL scalar type.")
        };

    internal static object ParseKey(
        string value,
        PostgresRelationQueryScalarType scalarType)
    {
        ArgumentNullException.ThrowIfNull(value);
        try
        {
            return scalarType switch
            {
                PostgresRelationQueryScalarType.Boolean => bool.Parse(value),
                PostgresRelationQueryScalarType.Int32 => int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
                PostgresRelationQueryScalarType.Int64 => long.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture),
                PostgresRelationQueryScalarType.Numeric => decimal.Parse(
                    value,
                    NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                    CultureInfo.InvariantCulture),
                PostgresRelationQueryScalarType.Text => SqlUtf8.RequireText(value, nameof(value)),
                PostgresRelationQueryScalarType.Uuid => Guid.Parse(value),
                PostgresRelationQueryScalarType.Date => DateOnly.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                PostgresRelationQueryScalarType.Timestamp => RequireCivilTimestamp(
                    DateTime.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                PostgresRelationQueryScalarType.TimestampWithTimeZone => RequireInstant(
                    DateTimeOffset.ParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                PostgresRelationQueryScalarType.Bytea => Convert.FromBase64String(value),
                _ => throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, "Unsupported PostgreSQL scalar type.")
            };
        }
        catch (Exception exception) when (exception is FormatException or OverflowException)
        {
            throw new ArgumentException(
                $"Key '{scalarType}' has no exact canonical PostgreSQL representation.",
                nameof(value),
                exception);
        }
    }

    internal static Array CreateArray(
        ImmutableArray<object> values,
        PostgresRelationQueryScalarType scalarType) => scalarType switch
        {
            PostgresRelationQueryScalarType.Boolean => CopyArray<bool>(values),
            PostgresRelationQueryScalarType.Int32 => CopyArray<int>(values),
            PostgresRelationQueryScalarType.Int64 => CopyArray<long>(values),
            PostgresRelationQueryScalarType.Numeric => CopyArray<decimal>(values),
            PostgresRelationQueryScalarType.Text => CopyArray<string>(values),
            PostgresRelationQueryScalarType.Uuid => CopyArray<Guid>(values),
            PostgresRelationQueryScalarType.Date => CopyArray<DateOnly>(values),
            PostgresRelationQueryScalarType.Timestamp => CopyArray<DateTime>(values),
            PostgresRelationQueryScalarType.TimestampWithTimeZone => CopyInstantArray(values),
            PostgresRelationQueryScalarType.Bytea => CopyArray<byte[]>(values),
            _ => throw new ArgumentOutOfRangeException(nameof(scalarType), scalarType, "Unsupported PostgreSQL scalar type.")
        };

    static T[] CopyArray<T>(ImmutableArray<object> values)
    {
        var result = new T[values.Length];
        for (var index = 0; index < values.Length; index++)
            result[index] = (T)values[index];
        return result;
    }

    static DateTimeOffset[] CopyInstantArray(ImmutableArray<object> values)
    {
        var result = new DateTimeOffset[values.Length];
        for (var index = 0; index < values.Length; index++)
            result[index] = ToInstant(values[index]);
        return result;
    }

    internal static SqlExpression ApplyTextCollation(
        SqlExpression expression,
        PostgresRelationQueryScalarType scalarType,
        PostgresRelationQueryTextSemantics? textSemantics) =>
        scalarType == PostgresRelationQueryScalarType.Text && textSemantics is not null
            ? SqlExpression.Collate(expression, textSemantics.Collation)
            : expression;

    internal static bool SupportsDurableKeyset(PostgresRelationQueryIdentityBinding identity) =>
        identity.ScalarType == PostgresRelationQueryScalarType.Uuid
        || identity is
        {
            ScalarType: PostgresRelationQueryScalarType.Text,
            TextSemantics.Equality: PostgresRelationQueryTextEqualitySemantics.Ordinal,
            TextSemantics.Collation: "C" or "POSIX"
        };

    static DateTime RequireCivilTimestamp(DateTime value)
    {
        if (value.Kind != DateTimeKind.Unspecified
            || value.Ticks % TimeSpan.TicksPerMicrosecond != 0)
        {
            throw new InvalidOperationException(
                "PostgreSQL civil timestamp is outside the finite, unspecified-kind, microsecond canonical domain.");
        }
        return value;
    }

    static DateTimeOffset RequireInstant(DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc
            || value.Ticks % TimeSpan.TicksPerMicrosecond != 0)
        {
            throw new InvalidOperationException(
                "PostgreSQL instant is outside the finite UTC, microsecond canonical domain.");
        }
        return new DateTimeOffset(value);
    }

    static DateTimeOffset RequireInstant(DateTimeOffset value)
    {
        if (value.Offset != TimeSpan.Zero
            || value.Ticks % TimeSpan.TicksPerMicrosecond != 0)
        {
            throw new InvalidOperationException(
                "PostgreSQL instant is outside the finite UTC, microsecond canonical domain.");
        }
        return value;
    }

    static DateTimeOffset ToInstant(object value) => value switch
    {
        DateTime timestamp => RequireInstant(timestamp),
        DateTimeOffset instant => RequireInstant(instant),
        _ => throw new InvalidOperationException("A PostgreSQL instant requires a DateTime or DateTimeOffset value.")
    };
}
