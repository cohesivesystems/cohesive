using Cohesive.Adapters.Postgres;
using Npgsql;
using Scalar = Cohesive.Adapters.Postgres.PostgresRelationQueryScalarType;

namespace Cohesive.Tests.Postgres;

public sealed class PostgresNpgsqlExecutionTests
{
    static async ValueTask<PostgresArrayCell> ReadCellAsync(NpgsqlDataReader reader, int ordinal, Scalar type,
        PostgresNpgsqlResultBudget budget, CancellationToken token, byte[] scratch, bool utf8Text = false,
        PostgresArrayReadMode[]? modes = null, PostgresArrayCell[]? previousRow = null)
    {
        var row = new PostgresArrayCell[reader.FieldCount];
        await PostgresRelationQueryScalarCatalog.ReadArrayCellAsync(reader, ordinal, type, budget, token,
            row, scratch, utf8Text, modes, previousRow);
        return row[ordinal];
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PositionedBooleanChargesExactlyOnceAndPreservesTheDestinationOnFailure()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("SELECT true, false");
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        var row = new PostgresArrayCell[2];
        var budget = new PostgresNpgsqlResultBudget(1);
        Assert.False(await reader.IsDBNullAsync(0));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await Read(0, budget, new(true)));
        Assert.Equal(0, budget.ConsumedBytes);
        await Read(0, budget);
        Assert.Equal(true, row[0].Reference);
        Assert.False(await reader.IsDBNullAsync(1));
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () => await Read(1, budget));
        Assert.Equal(1, budget.ConsumedBytes);
        Assert.Null(row[1].Reference);
        await Read(1, new(1));
        Assert.Equal(false, row[1].Reference);
        Assert.Equal(true, row[0].Reference);

        ValueTask Read(int ordinal, PostgresNpgsqlResultBudget limit, CancellationToken token = default) =>
            PostgresRelationQueryScalarCatalog.ReadArrayCellAsync(reader, ordinal, Scalar.Boolean, limit, token, row, []);
    }

    [Fact]
    public void ScalarInvocationPreservesConstantsSnapshotsAndPriorBindingsOnShapeFailure()
    {
        var template = new PostgresNpgsqlCommand("SELECT $1, $2, $3",
            [new("k", Scalar.Text, false), new(DBNull.Value, Scalar.Int32, false), new(8, Scalar.Int32, false)],
            [Scalar.Int32], 128);
        var first = new PostgresNpgsqlInvocation(template, new(2, int.MinValue));
        var second = new PostgresNpgsqlInvocation(template, new(2, int.MaxValue));
        var snapshot = first.Materialize();
        var latest = second.Materialize();
        Assert.Equal(3, latest.Parameters.Length);
        Assert.Equal(int.MaxValue, latest.Parameters[1].Value);
        Assert.Equal(8, latest.Parameters[2].Value);
        Assert.Equal(int.MinValue, snapshot.Parameters[1].Value);
        Assert.Same(DBNull.Value, template.Parameters[1].Value);

        using var command = new NpgsqlCommand();
        var parameters = command.Parameters;
        PostgresNpgsqlExecution.BindParameters(parameters, template.Parameters, template.ResultTypes, true, argument: first.Argument);
        Assert.Equal("k", parameters[0].Value);
        Assert.Equal(int.MinValue, parameters[1].Value);
        Assert.Equal(8, parameters[2].Value);
        var wrong = template.Parameters.SetItem(2, new("8", Scalar.Text, false));
        Assert.Throws<InvalidOperationException>(() =>
            PostgresNpgsqlExecution.BindParameters(parameters, wrong, template.ResultTypes, true, true, second.Argument));
        Assert.Equal(int.MinValue, parameters[1].Value);
        PostgresNpgsqlExecution.BindParameters(parameters, template.Parameters, template.ResultTypes, true, true, second.Argument);
        Assert.Equal(int.MaxValue, parameters[1].Value);
        Assert.Equal(int.MinValue, snapshot.Parameters[1].Value);
        Assert.Same(DBNull.Value, template.Parameters[1].Value);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ArrayModesHandleLateValuesBigintBoundsAndProviderConversions()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("""
            SELECT CASE n WHEN 0 THEN NULL WHEN 1 THEN '-9223372036854775808'::int8 ELSE 9223372036854775807::int8 END,
                   n::int4, repeat('π', n + 1)
            FROM generate_series(0, 2) n ORDER BY n
            """);
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        var modes = new PostgresArrayReadMode[3];
        var bytes = new byte[sizeof(long)];
        for (var n = 0; n < 3; n++)
        {
            Assert.True(await reader.ReadAsync());
            var budget = new PostgresNpgsqlResultBudget((n == 0 ? 8 : 16) + 2 * (n + 1));
            Assert.Equal(n == 0, await reader.IsDBNullAsync(0));
            if (n != 0)
            {
                Array.Fill(bytes, (byte)0x5a);
                await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
                    await Read(0, Scalar.Int64, new(7)));
                Assert.All(bytes, b => Assert.Equal(0x5a, b));
                var cell = await Read(0, Scalar.Int64, budget);
                Assert.True(cell.IsInt64);
                Assert.Equal(n == 1 ? long.MinValue : long.MaxValue, cell.Int64);
            }
            Assert.False(await reader.IsDBNullAsync(1));
            Assert.Equal((long)n, (await Read(1, Scalar.Int64, budget)).Int64);
            Assert.False(await reader.IsDBNullAsync(2));
            Assert.Equal(new string('π', n + 1), (await Read(2, Scalar.Text, budget)).Reference);
            Assert.Equal(budget.MaximumBytes, budget.ConsumedBytes);
            Assert.Equal(n == 0 ? PostgresArrayReadMode.Unknown : PostgresArrayReadMode.Int64, modes[0]);
            Assert.Equal(PostgresArrayReadMode.Provider, modes[1]);
            Assert.Equal(PostgresArrayReadMode.Utf8, modes[2]);
        }

        ValueTask<PostgresArrayCell> Read(int ordinal, Scalar scalar, PostgresNpgsqlResultBudget budget) =>
            ReadCellAsync(reader, ordinal, scalar, budget, default, bytes, utf8Text: true, modes);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CachedWireModesReadOnlyTheCurrentLengthAndKeepIntegerFallback()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("""
            SELECT value, n::int4, (n::bigint << 40)
            FROM (VALUES (1, 'abcd'), (2, ''), (3, 'π'), (4, 'abcde')) AS v(n, value)
            ORDER BY n
            """);
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        var modes = new PostgresArrayReadMode[3];
        // Enough for int4, too small for int8. Reuse stale bytes after shorter text.
        var bytes = new byte[sizeof(int)];
        var budget = new PostgresNpgsqlResultBudget(4 * (sizeof(int) + sizeof(long)) + 11);
        var n = 0;
        foreach (var text in new[] { "abcd", "", "π", "abcde" })
        {
            Assert.True(await reader.ReadAsync());
            n++;
            Assert.Equal(text, (await Read(0, Scalar.Text)).Reference);
            Assert.Equal(n, (await Read(1, Scalar.Int32)).Int32);
            Assert.Equal((long)n << 40, (await Read(2, Scalar.Int64)).Int64);
        }
        Assert.False(await reader.ReadAsync());
        Assert.Equal(budget.MaximumBytes, budget.ConsumedBytes);

        async ValueTask<PostgresArrayCell> Read(int ordinal, Scalar type)
        {
            Assert.False(await reader.IsDBNullAsync(ordinal));
            return await ReadCellAsync(reader, ordinal, type,
                budget, default, bytes, utf8Text: true, modes);
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PositionedIntegersReuseScratchWithoutConsumingAdjacentFields()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("""
            SELECT repeat('x', 8192 + offset_bytes), '-2147483648'::int4, 2147483647::int4,
                   NULL::int4, -17::int2, 0::int4, 'tail'::text
            FROM generate_series(0, 7) AS offset_bytes
            """);
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        var bytes = new byte[sizeof(int)];
        for (var row = 0; row < 8; row++)
        {
            Assert.True(await reader.ReadAsync());
            var budget = new PostgresNpgsqlResultBudget(20);
            foreach (var (column, expected) in new[] { (1, int.MinValue), (2, int.MaxValue), (4, -17), (5, 0) })
            {
                if (column == 4) Assert.True(await reader.IsDBNullAsync(3));
                Assert.False(await reader.IsDBNullAsync(column));
                var value = await ReadCellAsync(reader, column,
                    Scalar.Int32, budget, default, bytes);
                Assert.True(value.IsInt32);
                Assert.Equal(expected, value.Int32);
            }
            Assert.False(await reader.IsDBNullAsync(6));
            Assert.Equal("tail", (await ReadCellAsync(reader, 6, Scalar.Text, budget, default, bytes)).Reference);
            Assert.Equal(20, budget.ConsumedBytes);
        }
        Assert.False(await reader.ReadAsync());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task CancellationAndBudgetRejectionLeavePositionedIntegerUnread()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("SELECT 16909060::int4");
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        Assert.False(await reader.IsDBNullAsync(0));
        var bytes = new byte[sizeof(int)];
        var budget = new PostgresNpgsqlResultBudget(4);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ReadCellAsync(reader, 0, Scalar.Int32, budget, new(true), bytes));
        Assert.Equal(0, budget.ConsumedBytes);
        var tooSmall = new PostgresNpgsqlResultBudget(3);
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await ReadCellAsync(reader, 0, Scalar.Int32, tooSmall, default, bytes));
        Assert.Equal(0, tooSmall.ConsumedBytes);
        Assert.Equal(16909060, (await ReadCellAsync(reader, 0, Scalar.Int32, budget, default, bytes)).Int32);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
        Assert.Equal(4, budget.ConsumedBytes);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task ArrayTextPreservesCancellationAndCumulativeLimitsAcrossInlineAndStreamedFields()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
        {
            ReadBufferSize = 4096,
            MaxPoolSize = 1
        };
        await using var db = NpgsqlDataSource.Create(options.ConnectionString);
        var large = new string('π', 16384) + "😀";
        var exact = 4 + System.Text.Encoding.UTF8.GetByteCount(large) + 2;
        await Check(exact);
        foreach (var limit in new[] { 3, 128, exact - 1 })
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => Check(limit));
        await Check(exact);

        async Task Check(int limit)
        {
            await using var cmd = db.CreateCommand("SELECT '😀'::text, $1::text, 'é'::text, ''::text");
            cmd.Parameters.AddWithValue(large);
            await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
            Assert.True(await reader.ReadAsync());
            var budget = new PostgresNpgsqlResultBudget(limit);
            var scratch = new byte[sizeof(int)];
            string[] expected = ["😀", large, "é", ""];
            for (var i = 0; i < expected.Length; i++)
            {
                Assert.False(await reader.IsDBNullAsync(i));
                if (i == 0)
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                        await ReadCellAsync(reader, 0, Scalar.Text,
                            budget, new(true), scratch, utf8Text: true));
                    Assert.Equal(0, budget.ConsumedBytes);
                }
                var cell = ReadCellAsync(reader, i, Scalar.Text,
                    budget, default, scratch, utf8Text: true);
                if (i == 0 && limit >= 4) Assert.True(cell.IsCompletedSuccessfully);
                Assert.Equal(expected[i], (await cell).Reference);
            }
            Assert.Equal(exact, budget.ConsumedBytes);
            Assert.False(await reader.ReadAsync());
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task AdjacentTextReuseIsOrdinalAndChargesEveryOccurrence()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var command = db.CreateCommand("""
            SELECT 'north'::text, 'North'::text, 'noπ'::text, 'northeast'::text, 'north'::text
            """);
        await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        var original = new string("north".AsSpan());
        var prior = Enumerable.Repeat(PostgresArrayCell.FromText(original), 5).ToArray();
        var scratch = new byte[128];
        var budget = new PostgresNpgsqlResultBudget(5 + 5 + 4 + 9 + 4);
        string[] expected = ["north", "North", "noπ", "northeast"];
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.False(await reader.IsDBNullAsync(i));
            var cell = await ReadCellAsync(reader, i, Scalar.Text,
                budget, default, scratch, utf8Text: true, previousRow: prior);
            Assert.Equal(expected[i], cell.Reference);
            if (i == 0) Assert.Same(original, cell.Reference);
        }
        Assert.False(await reader.IsDBNullAsync(4));
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await ReadCellAsync(reader, 4, Scalar.Text,
                budget, default, scratch, utf8Text: true, previousRow: prior));
        Assert.Equal(23, budget.ConsumedBytes);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PositionedUtf8ChargesLongFieldsBeforeReadingAndPreservesBom()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("SELECT $1::text, $2::text, $3::text, $4::text, 37::int4");
        var values = new[] { 129, 8192, 8193, 65537 }
            .Select(length => "\uFEFF" + new string('a', length - 7) + "😀").ToArray();
        foreach (var value in values) cmd.Parameters.AddWithValue(value);
        var scratch = new byte[128];
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        var budget = new PostgresNpgsqlResultBudget(129 + 8192 + 8193);
        for (var i = 0; i < values.Length; i++)
        {
            Assert.False(await reader.IsDBNullAsync(i));
            if (i == values.Length - 1)
            {
                var tooSmall = new PostgresNpgsqlResultBudget(65536);
                await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
                    await ReadCellAsync(reader, i, Scalar.Text,
                        tooSmall, default, scratch, utf8Text: true));
                Assert.Equal(0, tooSmall.ConsumedBytes);
                continue;
            }
            var cell = await ReadCellAsync(reader, i, Scalar.Text,
                budget, default, scratch, utf8Text: true);
            Assert.Equal(values[i], cell.Reference);
        }
        Assert.Equal(129 + 8192 + 8193, budget.ConsumedBytes);
        Assert.False(await reader.IsDBNullAsync(4));
        Assert.Equal(37, reader.GetInt32(4));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task StreamedUtf8ChargesOnlyOnceAcrossSplitSurrogatesAndChecksRemainingBudget()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        // The emoji straddles a 4,096-character segment boundary.
        var value = new string('a', 4095) + "😀" + new string('π', 4096);
        int length = System.Text.Encoding.UTF8.GetByteCount(value);
        await using var cmd = db.CreateCommand("SELECT 'ab'::text, $1::text, $1::text, 42::int4");
        cmd.Parameters.AddWithValue(value);
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        var budget = new PostgresNpgsqlResultBudget(2 + length + length - 1);
        var scratch = new byte[128];
        for (int ordinal = 0; ordinal < 2; ordinal++)
        {
            Assert.False(await reader.IsDBNullAsync(ordinal));
            var cell = await ReadCellAsync(reader, ordinal, Scalar.Text,
                budget, default, scratch, utf8Text: true);
            Assert.Equal(ordinal == 0 ? "ab" : value, cell.Reference);
        }
        Assert.Equal(2 + length, budget.ConsumedBytes);
        Assert.False(await reader.IsDBNullAsync(2));
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await ReadCellAsync(reader, 2, Scalar.Text,
                budget, default, scratch, utf8Text: true));
        Assert.Equal(2 + length, budget.ConsumedBytes);
        Assert.False(await reader.IsDBNullAsync(3));
        Assert.Equal(42, reader.GetInt32(3));
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PositionedUtf8ChecksBytesBeforeCopyingAndPreservesFollowingColumns()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("""
            SELECT repeat('x', 4096 + n), repeat('π', 64)::varchar, repeat('π', 64) || 'x', -12, ''::text
            FROM generate_series(0, 7) n
            """);
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        var bytes = new byte[128];
        for (var row = 0; row < 8; row++)
        {
            Assert.True(await reader.ReadAsync());
            Assert.False(await reader.IsDBNullAsync(1));
            var shortBudget = new PostgresNpgsqlResultBudget(127);
            Array.Fill(bytes, (byte)0x5a);
            await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
                await ReadCellAsync(reader, 1, Scalar.Text,
                    shortBudget, default, bytes, utf8Text: true));
            Assert.Equal(0, shortBudget.ConsumedBytes);
            Assert.All(bytes, value => Assert.Equal(0x5a, value));

            var budget = new PostgresNpgsqlResultBudget(128 + 129 + sizeof(int));
            var expected = new string('π', 64);
            var value = await ReadCellAsync(reader, 1, Scalar.Text,
                budget, default, bytes, utf8Text: true);
            Assert.Equal(expected, value.Reference);
            Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), bytes);
            for (int ordinal = 2; ordinal <= 4; ordinal++)
            {
                Assert.False(await reader.IsDBNullAsync(ordinal));
                var cell = await ReadCellAsync(reader, ordinal,
                    ordinal == 3 ? Scalar.Int32 : Scalar.Text, budget, default, bytes, utf8Text: true);
                if (ordinal == 3) Assert.Equal(-12, cell.Int32);
                else Assert.Equal(ordinal == 2 ? expected + "x" : "", cell.Reference);
            }
            Assert.Equal(budget.MaximumBytes, budget.ConsumedBytes);
        }
        Assert.False(await reader.ReadAsync());
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task PreparedTextCompletesInlineAndReleasesItsReaderWhenTheBudgetRejectsIt()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("SELECT '😀'::text, 'ok'::text, ''::text");
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        var budget = new PostgresNpgsqlResultBudget(2);
        Assert.False(await reader.IsDBNullAsync(0));
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresRelationQueryScalarCatalog.ReadPositionedAsync(reader, 0, Scalar.Text, budget, default));
        Assert.Equal(0, budget.ConsumedBytes);
        for (int ordinal = 1; ordinal <= 2; ordinal++)
        {
            Assert.False(await reader.IsDBNullAsync(ordinal));
            var read = PostgresRelationQueryScalarCatalog.ReadPositionedAsync(reader, ordinal, Scalar.Text, budget, default);
            Assert.True(read.IsCompletedSuccessfully);
            Assert.Equal(ordinal == 1 ? "ok" : "", await read);
            Assert.Equal(2, budget.ConsumedBytes);
        }
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task OneByteOnTheWireCanExceedTheRemainingUtf8Budget()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
        {
            ClientEncoding = "LATIN1",
            Encoding = "iso-8859-1"
        };
        await using var db = NpgsqlDataSource.Create(options.ConnectionString);
        await using var cmd = db.CreateCommand("SELECT chr(233)::text, chr(233)::text");
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        var budget = new PostgresNpgsqlResultBudget(3);
        // Each decoded é costs two bytes even on a single-byte connection.
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresNpgsqlExecution.ReadRawRowAsync(reader, [Scalar.Text, Scalar.Text], budget, default));
        Assert.Equal(2, budget.ConsumedBytes);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task BufferedSequentialTextChargesDecodedUtf8AcrossColumnsAndRows()
    {
        await using var db = NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!);
        await using var cmd = db.CreateCommand("SELECT 'é'::text, '😀'::text FROM generate_series(1, 2)");
        await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
        var budget = new PostgresNpgsqlResultBudget(11);
        Assert.True(await reader.ReadAsync());
        var first = await PostgresNpgsqlExecution.ReadRawRowAsync(reader, [Scalar.Text, Scalar.Text], budget, default);
        Assert.Equal(new object?[] { "é", "😀" }, first);
        Assert.Equal(6, budget.ConsumedBytes);

        Assert.True(await reader.ReadAsync());
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresNpgsqlExecution.ReadRawRowAsync(reader, [Scalar.Text, Scalar.Text], budget, default));
        Assert.Equal(8, budget.ConsumedBytes);
    }

    [PostgresRelationQueryCompilerTests.NativePostgresFact]
    public async Task SequentialTextSpanningProviderBuffersKeepsBoundariesAndTheCumulativeBudget()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("COHESIVE_POSTGRES_TEST_CONNECTION_STRING")!)
        {
            ReadBufferSize = 4096,
            MaxPoolSize = 1
        };
        await using var db = NpgsqlDataSource.Create(options.ConnectionString);
        var large = new string('a', 4095) + "😀" + new string('π', 16384);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(large) + sizeof(int) + 4;
        await Check(bytes);
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => Check(bytes - 1));
        // The same connector must remain usable after a failed read midway through a large field.
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(() => Check(128));
        await Check(bytes);

        async Task Check(int limit)
        {
            await using var cmd = db.CreateCommand("SELECT NULL::text, ''::text, $1::text, 42, 'tail'::text");
            cmd.Parameters.AddWithValue(large);
            await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess);
            Assert.True(await reader.ReadAsync());
            var budget = new PostgresNpgsqlResultBudget(limit);
            var row = await PostgresNpgsqlExecution.ReadRawRowAsync(reader,
                [Scalar.Text, Scalar.Text, Scalar.Text, Scalar.Int32, Scalar.Text], budget, default);
            Assert.Equal(new object?[] { null, "", large, 42, "tail" }, row);
            Assert.Equal(bytes, budget.ConsumedBytes);
            Assert.False(await reader.ReadAsync());
        }
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(8, "key")]
    [InlineData(4095, "😀a")]
    [InlineData(4096, "")]
    [InlineData(8192, "é")]
    public async Task BoundedTextCountsUtf8AcrossShortAndSegmentedReads(int prefix, string suffix)
    {
        var value = new string('a', prefix) + suffix;
        var expected = System.Text.Encoding.UTF8.GetByteCount(value);
        var budget = new PostgresNpgsqlResultBudget(maximumBytes: expected + 1);
        budget.Consume(1);
        using var reader = new StringReader(value);
        Assert.Equal(value, await PostgresNpgsqlBoundedResult.ReadTextAsync(reader, budget, default));
        Assert.Equal(expected + 1, budget.ConsumedBytes);
    }

    [Fact]
    public async Task ShortTextStillRejectsOverBudgetAndInvalidCharacters()
    {
        var budget = new PostgresNpgsqlResultBudget(maximumBytes: 2);
        using var oversized = new StringReader("abc");
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadTextAsync(oversized, budget, default));
        Assert.Equal(0, budget.ConsumedBytes);
        using var invalid = new StringReader("\uD800");
        await Assert.ThrowsAsync<System.Text.EncoderFallbackException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadTextAsync(invalid, budget, default));
        using var zero = new StringReader("\0");
        await Assert.ThrowsAnyAsync<ArgumentException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadTextAsync(zero, budget, default));
    }

    [Fact]
    public async Task BoundedReadersShareOneCumulativeProviderResultBudget()
    {
        var budget = new PostgresNpgsqlResultBudget(maximumBytes: 6);
        using var text = new ChunkedTextReader("A😀", maximumCharactersPerRead: 1);

        var textValue = await PostgresNpgsqlBoundedResult.ReadTextAsync(
            text,
            budget,
            CancellationToken.None);
        var bytesValue = await PostgresNpgsqlBoundedResult.ReadBytesAsync(
            new MemoryStream([0xff]),
            budget,
            CancellationToken.None);

        Assert.Equal("A😀", textValue);
        Assert.Equal([0xff], bytesValue);
        Assert.Equal(6, budget.ConsumedBytes);

        var exception = await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadBytesAsync(
                new MemoryStream([0x00]),
                budget,
                CancellationToken.None));
        Assert.Equal(6, exception.MaximumBytes);
        Assert.Equal(6, budget.ConsumedBytes);
    }

    [Fact]
    public async Task TextStreamingRejectsOneValueBeforeItCanExceedTheUtf8Budget()
    {
        var budget = new PostgresNpgsqlResultBudget(maximumBytes: 4);
        using var text = new ChunkedTextReader("A😀", maximumCharactersPerRead: 1);

        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadTextAsync(
                text,
                budget,
                CancellationToken.None));

        Assert.Equal(1, budget.ConsumedBytes);
    }

    [Fact]
    public async Task ByteStreamingRejectsOneValueWithoutRetainingItsOverBudgetChunk()
    {
        var budget = new PostgresNpgsqlResultBudget(maximumBytes: 4);

        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadBytesAsync(
                new MemoryStream([0, 1, 2, 3, 4]),
                budget,
                CancellationToken.None));

        Assert.Equal(0, budget.ConsumedBytes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Utf8WireReadsCarryPartialScalarsAcrossChunksAndStopAtTheFieldEnd(int split)
    {
        var expected = "\uFEFF" + new string('a', 8192 - 3 - split) + "😀" + new string('π', 8192) + "tail";
        var bytes = System.Text.Encoding.UTF8.GetBytes(expected);
        using var stream = new ShortReadStream([.. bytes, 0x5a]);
        var budget = new PostgresNpgsqlResultBudget(bytes.Length + 5);
        budget.Consume(5);
        var value = await PostgresNpgsqlBoundedResult.ReadUtf8Async(stream, bytes.Length, budget, default);
        Assert.Equal(expected, value);
        Assert.Equal(budget.MaximumBytes, budget.ConsumedBytes);
        Assert.Equal(bytes.Length, stream.Position);
        Assert.Equal(0x5a, stream.ReadByte());
    }

    [Fact]
    public async Task Utf8WireReadsRejectBeforeIoAndRejectInvalidOrIncompleteFields()
    {
        var budget = new PostgresNpgsqlResultBudget(8194);
        budget.Consume(1);
        var bytes = Enumerable.Repeat((byte)'a', 8193).ToArray();
        using var stream = new MemoryStream(bytes);
        await Assert.ThrowsAsync<PostgresNpgsqlResultByteLimitExceededException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadUtf8Async(stream, 8194, budget, default));
        Assert.Equal(0, stream.Position);
        stream.SetLength(8192);
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadUtf8Async(stream, 8193, budget, default));
        stream.SetLength(8193);
        bytes[^1] = 0;
        stream.Position = 0;
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await PostgresNpgsqlBoundedResult.ReadUtf8Async(stream, 8193, budget, default));
        foreach (var last in new byte[] { 0xff, 0xf0 })
        {
            stream.Position = 0;
            bytes[^1] = last;
            await Assert.ThrowsAsync<System.Text.DecoderFallbackException>(async () =>
                await PostgresNpgsqlBoundedResult.ReadUtf8Async(stream, 8193, budget, default));
        }
        Assert.Equal(1, budget.ConsumedBytes);
    }

    [Fact]
    public async Task Utf8WireReadsCancelPendingProviderIo()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancellationObservingStream();
        var budget = new PostgresNpgsqlResultBudget(8193);
        var read = PostgresNpgsqlBoundedResult.ReadUtf8Async(stream, 8193, budget, cancellation.Token).AsTask();
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);
        Assert.True(stream.ReceivedCancelableToken);
        Assert.Equal(0, budget.ConsumedBytes);
    }

    [Fact]
    public async Task StreamingReadPassesCancellationToTheProviderStream()
    {
        using var cancellation = new CancellationTokenSource();
        var stream = new CancellationObservingStream();
        var read = PostgresNpgsqlBoundedResult.ReadBytesAsync(
            stream,
            new PostgresNpgsqlResultBudget(maximumBytes: 10),
            cancellation.Token).AsTask();
        await stream.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);
        Assert.True(stream.ReceivedCancelableToken);
    }

    [Fact]
    public void SourcePolicyBoundsKeysAndRepresentableProviderResults()
    {
        Assert.Equal(256, PostgresRelationQuerySourcePolicy.Default.MaximumKeyBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PostgresRelationQuerySourcePolicy(
            maximumBatchKeys: 1,
            maximumRowsPerRead: 1,
            maximumPageItems: 1,
            maximumPageBytes: (long)Array.MaxLength + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PostgresRelationQuerySourcePolicy(
            maximumBatchKeys: 1,
            maximumRowsPerRead: 1,
            maximumPageItems: 1,
            maximumPageBytes: 10,
            maximumKeyBytes: 11));
    }

    [Fact]
    public void PgOutputTextParserProducesCanonicalClrScalars()
    {
        Assert.True((bool)PostgresRelationQueryScalarCatalog.ParsePgOutputText(
            "t",
            PostgresRelationQueryScalarType.Boolean));
        Assert.Equal(-123, PostgresRelationQueryScalarCatalog.ParsePgOutputText(
            "-123",
            PostgresRelationQueryScalarType.Int32));
        Assert.Equal(long.MaxValue, PostgresRelationQueryScalarCatalog.ParsePgOutputText(
            long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            PostgresRelationQueryScalarType.Int64));
        Assert.Equal(123.4500m, PostgresRelationQueryScalarCatalog.ParsePgOutputText(
            "123.4500",
            PostgresRelationQueryScalarType.Numeric));
        Assert.Equal("value", PostgresRelationQueryScalarCatalog.ParsePgOutputText(
            "value",
            PostgresRelationQueryScalarType.Text));
        Assert.Equal(
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            PostgresRelationQueryScalarCatalog.ParsePgOutputText(
                "11111111-2222-3333-4444-555555555555",
                PostgresRelationQueryScalarType.Uuid));
        Assert.Equal(
            new DateOnly(2026, 7, 31),
            PostgresRelationQueryScalarCatalog.ParsePgOutputText(
                "2026-07-31",
                PostgresRelationQueryScalarType.Date));
        Assert.Equal(
            new DateTime(2026, 7, 31, 12, 34, 56, DateTimeKind.Unspecified)
                .AddTicks(123_400 * TimeSpan.TicksPerMicrosecond),
            PostgresRelationQueryScalarCatalog.ParsePgOutputText(
                "2026-07-31 12:34:56.1234",
                PostgresRelationQueryScalarType.Timestamp));
        Assert.Equal(
            new DateTimeOffset(2026, 7, 31, 12, 34, 56, TimeSpan.Zero)
                .AddTicks(123_400 * TimeSpan.TicksPerMicrosecond),
            PostgresRelationQueryScalarCatalog.ParsePgOutputText(
                "2026-07-31 05:34:56.1234-07",
                PostgresRelationQueryScalarType.TimestampWithTimeZone));
        Assert.Equal(
            [0x00, 0xaf, 0xff],
            Assert.IsType<byte[]>(PostgresRelationQueryScalarCatalog.ParsePgOutputText(
                "\\x00afff",
                PostgresRelationQueryScalarType.Bytea)));
        Assert.Equal(
            [(byte)'A', 0x01],
            Assert.IsType<byte[]>(PostgresRelationQueryScalarCatalog.ParsePgOutputText(
                "A\\001",
                PostgresRelationQueryScalarType.Bytea)));
        Assert.Equal(
            [(byte)'\\'],
            Assert.IsType<byte[]>(PostgresRelationQueryScalarCatalog.ParsePgOutputText(
                "\\\\",
                PostgresRelationQueryScalarType.Bytea)));
    }

    [Theory]
    [InlineData(PostgresRelationQueryScalarType.Boolean, "true")]
    [InlineData(PostgresRelationQueryScalarType.Int32, "+1")]
    [InlineData(PostgresRelationQueryScalarType.Int64, "01")]
    [InlineData(PostgresRelationQueryScalarType.Numeric, "1e2")]
    [InlineData(PostgresRelationQueryScalarType.Numeric, "NaN")]
    [InlineData(PostgresRelationQueryScalarType.Numeric, "1.23456789012345678901234567890")]
    [InlineData(PostgresRelationQueryScalarType.Uuid, "11111111-2222-3333-4444-55555555555A")]
    [InlineData(PostgresRelationQueryScalarType.Date, "infinity")]
    [InlineData(PostgresRelationQueryScalarType.Timestamp, "2026-07-31T12:34:56")]
    [InlineData(PostgresRelationQueryScalarType.TimestampWithTimeZone, "2026-07-31 12:34:56")]
    [InlineData(PostgresRelationQueryScalarType.TimestampWithTimeZone, "2026-07-31 12:34:56-00")]
    [InlineData(PostgresRelationQueryScalarType.Bytea, "\\x00AF")]
    public void PgOutputTextParserRejectsNonCanonicalProviderText(
        PostgresRelationQueryScalarType scalarType,
        string value) => Assert.Throws<FormatException>(() =>
            PostgresRelationQueryScalarCatalog.ParsePgOutputText(value, scalarType));

    sealed class ChunkedTextReader(string value, int maximumCharactersPerRead) : TextReader
    {
        int offset;

        public override ValueTask<int> ReadAsync(
            Memory<char> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (offset == value.Length)
                return ValueTask.FromResult(0);
            var length = Math.Min(
                Math.Min(maximumCharactersPerRead, buffer.Length),
                value.Length - offset);
            value.AsSpan(offset, length).CopyTo(buffer.Span);
            offset += length;
            return ValueTask.FromResult(length);
        }
    }

    sealed class ShortReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            return await base.ReadAsync(buffer[..Math.Min(503, buffer.Length)], cancellationToken);
        }
    }

    sealed class CancellationObservingStream : Stream
    {
        internal TaskCompletionSource Started { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool ReceivedCancelableToken { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ReceivedCancelableToken = cancellationToken.CanBeCanceled;
            Started.TrySetResult();
            return AwaitCancellation(cancellationToken);
        }

        static async ValueTask<int> AwaitCancellation(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
