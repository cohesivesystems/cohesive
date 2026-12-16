using System.Globalization;
using Cohesive.Adapters.Sql;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Transactions;
using Cohesive.Model;
using Cohesive.Relations.IR;
using Cohesive.Relations.Authoring;
using Cohesive.Relations.Execution;
using Cohesive.Relations.Diagnostics;
using Cohesive.Relations.Realization;
using Cohesive.Relations.Compilation;
using Npgsql;

namespace Cohesive.Adapters.Postgres;

/// <summary>Executes one compiled native query-row branch and reconstructs its canonical scalar fields.</summary>
/// <remarks>Prepared once, safe for concurrent calls. Each call owns its parameters, connection, command and
/// result budget. The caller owns the data source. This is native statement execution, not a complete canonical
/// evaluation outcome or a paging API. It preserves outer-join absence separately from SQL null.</remarks>
public sealed class PostgresQueryRowsReader : IRelationQueryRowsReader
{
    readonly PostgresRelationQueryCompiledArtifact artifact;
    readonly PostgresNpgsqlRuntimeBinding runtime;
    readonly int maximumRows;
    readonly long maximumBytes;
    readonly bool permitTemporalValues;
    readonly PostgresRelationQueryScalarType[] scalarTypes;
    readonly PostgresRelationQueryScalarType?[] parameterTypes;
    readonly ImmutableArray<PostgresRelationQueryScalarType> resultTypes;
    readonly string commandText;
    readonly PostgresNpgsqlCommand? scalarTemplate;
    readonly PostgresNpgsqlCommand? reducedTemplate;
    readonly int[][] presenceOrdinals;
    readonly PostgresNpgsqlCommandExecutor executeCommand;
    readonly bool nativeExecution;
    NpgsqlCommand? idleCommand;
    readonly PostgresRelationQueryScalarType[] contributorTypes;
    readonly int[] contributorPresence;
    readonly string[] occurrencePrefixes;
    readonly ObservationLayout? ordinalLayout;
    readonly GraphShapeId outputShape;

    /// <summary>Prepares a bounded reader for a query-row or aggregate artifact and its exact database binding.</summary>
    /// <param name="artifact">Validated native artifact prepared by the PostgreSQL compiler.</param>
    /// <param name="runtime">Explicit database affinity and caller-owned data source.</param>
    /// <param name="maximumRows">Complete-result bound, between one and Int32.MaxValue minus one.</param>
    /// <param name="maximumBytes">Positive budget for all retrieved scalar values, including presence columns; excludes object overhead.</param>
    /// <exception cref="ArgumentNullException">Artifact or runtime is null.</exception>
    /// <exception cref="ArgumentException">Database affinity differs, scalar decoding is unsupported, or the artifact requires keyset or attributed page execution.</exception>
    /// <exception cref="NotSupportedException">A result field requires temporal policy.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A result bound is not positive, or the row bound cannot accommodate an overflow row.</exception>
    public PostgresQueryRowsReader(PostgresRelationQueryCompiledArtifact artifact, PostgresNpgsqlRuntimeBinding runtime,
        int maximumRows, long maximumBytes)
        : this(artifact, runtime, maximumRows, maximumBytes, PostgresNpgsqlTemporalSemantics.Unsupported) { }

    /// <summary>Prepare a typed row reader using the caller's exact PostgreSQL temporal policy.</summary>
    public PostgresQueryRowsReader(PostgresRelationQueryCompiledArtifact artifact, PostgresNpgsqlRuntimeBinding runtime,
        int maximumRows, long maximumBytes, PostgresNpgsqlTemporalSemantics temporalSemantics)
        : this(artifact, runtime, maximumRows, maximumBytes, temporalSemantics, classifyMatches: false) { }

    internal PostgresQueryRowsReader(PostgresRelationQueryCompiledArtifact artifact, PostgresNpgsqlRuntimeBinding runtime,
        int maximumRows, long maximumBytes, PostgresNpgsqlTemporalSemantics temporalSemantics, bool classifyMatches)
        : this(artifact, runtime, maximumRows, maximumBytes,
            (command, token) => PostgresNpgsqlExecution.ExecuteAsync(runtime.DataSource, command, token), temporalSemantics,
            classifyMatches) => nativeExecution = true;

    internal PostgresQueryRowsReader(PostgresRelationQueryCompiledArtifact artifact, PostgresNpgsqlRuntimeBinding runtime,
        int maximumRows, long maximumBytes, PostgresNpgsqlCommandExecutor executeCommand,
        PostgresNpgsqlTemporalSemantics temporalSemantics = PostgresNpgsqlTemporalSemantics.Unsupported, bool classifyMatches = false)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(runtime);
        if (artifact.StorageBinding.Database != runtime.Database)
            throw new ArgumentException("The native artifact and runtime must name the same database.", nameof(runtime));
        if (artifact.Branch.Kind is not (RelationQueryNativeResultKind.QueryRows or RelationQueryNativeResultKind.QueryAggregation)
            || artifact.Paging is { Kind: PostgresRelationQueryPagingKind.Keyset }
            || (artifact.Paging is not null && !artifact.Contributors.IsEmpty)
            || !artifact.SuppliedFields.IsEmpty || !artifact.Invariants.IsEmpty || artifact.RelationKey is not null)
            throw new ArgumentException("This reader requires query rows or aggregate values without supplied roots, relation invariants, keyset paging or attributed paging.", nameof(artifact));
        if (maximumRows <= 0 || maximumRows == int.MaxValue) throw new ArgumentOutOfRangeException(nameof(maximumRows));
        if (maximumBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        this.artifact = artifact;
        this.runtime = runtime;
        this.maximumRows = maximumRows;
        this.maximumBytes = maximumBytes;
        scalarTypes = artifact.ResultFields.Select(field =>
            PostgresRelationQueryScalarCatalog.TryFromSemanticType(field.ValueContract.Type, out var scalar)
                ? scalar : throw new ArgumentException("A result field has no exact PostgreSQL scalar decoder.", nameof(artifact))).ToArray();
        if (!Enum.IsDefined(temporalSemantics)) throw new ArgumentOutOfRangeException(nameof(temporalSemantics));
        permitTemporalValues = temporalSemantics != PostgresNpgsqlTemporalSemantics.Unsupported;
        if (permitTemporalValues) PostgresNpgsqlExecution.RequireExactTemporalSemantics(temporalSemantics);
        if (!permitTemporalValues && scalarTypes.Any(PostgresNpgsqlExecution.IsTemporal))
            throw new NotSupportedException("Temporal row fields require an explicit PostgreSQL temporal policy.");
        this.executeCommand = executeCommand ?? throw new ArgumentNullException(nameof(executeCommand));
        parameterTypes = ParameterTypes(artifact);
        var presenceIndex = artifact.PresenceBindings.Select((binding, index) => (binding.Binding, Ordinal: scalarTypes.Length + index))
            .ToDictionary(static pair => pair.Binding, static pair => pair.Ordinal);
        presenceOrdinals = artifact.ResultFields.Select(field => field.PresenceDependencies
            .Select(binding => presenceIndex[binding]).ToArray()).ToArray();
        contributorTypes = artifact.Contributors.Select(contributor => artifact.StorageBinding.ResolveTable(contributor.PlacementBinding).Identity!.ScalarType).ToArray();
        if (!permitTemporalValues && contributorTypes.Any(PostgresNpgsqlExecution.IsTemporal))
            throw new NotSupportedException("Contributor identities require an explicit temporal policy.");
        contributorPresence = artifact.Contributors.Select(contributor => presenceIndex.GetValueOrDefault(contributor.Binding, -1)).ToArray();
        occurrencePrefixes = artifact.Contributors.Select(contributor =>
            $"postgres/{Uri.EscapeDataString(contributor.PlacementBinding.Value)}/{Uri.EscapeDataString(contributor.Binding.Value)}/").ToArray();
        // Contributor-bearing readers require metadata first. The projection, SQL
        // and overflow bound are invariant for this reader, unlike bound values.
        var presenceTypes = Enumerable.Repeat(PostgresRelationQueryScalarType.Boolean, artifact.PresenceBindings.Length);
        resultTypes = artifact.Contributors.IsEmpty
            ? [.. scalarTypes, .. presenceTypes]
            : [.. presenceTypes, .. contributorTypes, .. scalarTypes];
        if (classifyMatches && (maximumRows < 2 || artifact.Paging is not null))
            throw new ArgumentException("Match requires an unpaged query and room for two rows.");
        // A second match proves ambiguity. No overflow sentinel or canonical order is needed.
        commandText = PrepareCommandText(artifact, maximumRows, classifyMatches: classifyMatches);
        scalarTemplate = PrepareScalarTemplate();
        reducedTemplate = classifyMatches ? null : PrepareReducedTemplate();
    }

    internal static string PrepareCommandText(PostgresRelationQueryCompiledArtifact artifact, int maximumRows, bool omitPresence = false, bool classifyMatches = false)
    {
        // Paging already has its own final LIMIT and ORDER BY.
        if (artifact.Paging is not null) return artifact.Statement.Text;
        // The validated reader bound is fixed for the entire lifetime of this SQL.
        // Expose it to generic plans and retain the extra row for overflow detection.
        var limit = classifyMatches ? "2" : checked(maximumRows + 1).ToString(CultureInfo.InvariantCulture);
        // The compiler emits lookup fields followed by all presence markers,
        // exactly the unmodified reader order. Rehydrated artifacts have no
        // lookup tree, so they still select the declared aliases explicitly.
        if (!omitPresence && artifact.LookupQuery is not null)
            return $"{artifact.Statement.Text} LIMIT {limit}";

        var fields = artifact.ResultFields.Select(field => field.Alias);
        var presence = omitPresence ? [] : artifact.PresenceBindings.Select(binding => binding.Alias);
        var aliases = artifact.Contributors.IsEmpty ? fields.Concat(presence)
            : presence.Concat(artifact.Contributors.Select(binding => binding.Alias)).Concat(fields);
        using var quote = new NpgsqlCommandBuilder();
        var projection = string.Join(", ", aliases.Select(alias => "bounded_result." + quote.QuoteIdentifier(alias)));
        return $"SELECT {projection} FROM ({artifact.Statement.Text}) AS bounded_result LIMIT {limit}";
    }

    // Only a strict C-collated comparison proves the returned text is the
    // caller's validated input. The plain index prefilter alone is insufficient.
    PostgresNpgsqlCommand? PrepareReducedTemplate()
    {
        if (scalarTemplate is null || !runtime.UsesUtf8 || artifact.LookupQuery is not { } lookup
            || resultTypes is not [PostgresRelationQueryScalarType.Text, ..]
            || artifact.Parameters is not [{ Encoding: PostgresRelationQueryValueEncoding.Text } input]
            || artifact.Statement.Parameters[input.Position - 1].Binding is not { } binding
            || lookup.FoldResultProjections().FoldLookupJoins()
                .WithoutBoundLeadingText(binding, new("C")) is not { } reduced) return null;
        var template = reduced.ToCommandTemplate(PostgresSqlDialect.Instance);
        if (!artifact.Statement.Parameters.SequenceEqual(template.Parameters)) return null;
        return scalarTemplate with { Text = FormattableString.Invariant($"{template.Text} LIMIT {checked(maximumRows + 1)}") };
    }

    // The artifact already proved a one-to-one correspondence between runtime
    // slots and binding positions. Only immutable constants can be shared.
    PostgresNpgsqlCommand? PrepareScalarTemplate()
    {
        if (artifact.Parameters is not [var input]
            || input.Encoding is not (PostgresRelationQueryValueEncoding.Text or PostgresRelationQueryValueEncoding.Boolean
                or PostgresRelationQueryValueEncoding.Int32 or PostgresRelationQueryValueEncoding.Int64)
            || artifact.Statement.Parameters.Any(slot => slot.Constant?.Kind == SqlConstantKind.Bytes))
            return null;

        var slots = new PostgresNpgsqlParameter[parameterTypes.Length];
        foreach (var slot in artifact.Statement.Parameters)
        {
            if (slot.Kind == SqlParameterBindingKind.Runtime) continue;
            var value = slot.ConstantValue;
            PostgresSqlDialect.Instance.ValidateParameter(value);
            slots[slot.Position - 1] = new(value ?? DBNull.Value, parameterTypes[slot.Position - 1], IsArray: false);
        }
        // The single runtime position is an immutable, typed SQL-null placeholder.
        // Its bound value always belongs to the invocation, never to the plan.
        var index = input.Position - 1;
        slots[index] = new(DBNull.Value, parameterTypes[index], IsArray: false);
        return new(commandText, System.Runtime.InteropServices.ImmutableCollectionsMarshal.AsImmutableArray(slots),
            resultTypes, maximumBytes, maximumRows, PermitTemporalValues: permitTemporalValues);
    }

    /// <summary>Prepares native ordinal query-row admission retaining exact join contributors.</summary>
    /// <param name="artifact">Contributor-bearing unpaged query-row artifact.</param>
    /// <param name="runtime">Exact database binding and caller-owned data source.</param>
    /// <param name="plan">Exact compiled semantic plan retained by the artifact, including its shape snapshots.</param>
    /// <param name="maximumRows">Positive complete-result row bound below Int32.MaxValue.</param>
    /// <param name="maximumBytes">Positive cumulative provider scalar byte budget, including hidden metadata.</param>
    /// <exception cref="ArgumentException">The plan revision differs, contributors or direct fields are absent, or required output fields are not demanded.</exception>
    /// <exception cref="ArgumentNullException">A required artifact, runtime or plan reference is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A bound is invalid.</exception>
    /// <exception cref="NotSupportedException">A scalar requires temporal policy.</exception>
    public PostgresQueryRowsReader(PostgresRelationQueryCompiledArtifact artifact, PostgresNpgsqlRuntimeBinding runtime,
        CompiledRelationQueryPlan plan, int maximumRows, long maximumBytes)
        : this(artifact, runtime, maximumRows, maximumBytes)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (!Equals(RelationQueryCompiledPlanReferenceFingerprinter.Compute(artifact.Provenance.Plan),
            RelationQueryCompiledPlanReferenceFingerprinter.Compute(RelationQueryCompiledPlanReference.From(plan))))
            throw new ArgumentException("Reader plan differs from the artifact's exact semantic revision.", nameof(plan));
        var graph = plan.Provenance.ShapeDocuments.Single(document => document.Graph.Id == artifact.Branch.Shape.GraphId).Graph;
        var shape = new GraphShapeId(graph, artifact.Branch.Shape.ShapeId);
        if (artifact.Contributors.IsEmpty || shape.QualifiedId != artifact.Branch.Shape
            || artifact.ResultFields.Any(field => !field.Field.Path.TryGetDirectFieldName(out _)))
            throw new ArgumentException("Ordinal query-row admission requires exact contributors and a matching direct-field shape.", nameof(plan));
        var names = artifact.ResultFields.Select(field => field.Field.Path.Segments[0].Segment!).ToHashSet(StringComparer.Ordinal);
        if (graph.GetShape(shape.ShapeId).Fields.Any(field => field.Presence == FieldPresence.Required && !names.Contains(field.Name.Value)))
            throw new ArgumentException("Complete-shape admission requires every required output field in the demand slice.", nameof(plan));
        outputShape = shape;
        ordinalLayout = ObservationLayout.Create(shape, artifact.ResultFields.Select(field => field.Field.Path.Segments[0].Segment!));
    }

    /// <summary>Bound ordinal output layout, or null for legacy value-only readers.</summary>
    public ObservationLayout? Layout => ordinalLayout;

    /// <summary>Exact native artifact retained for inspection and attribution.</summary>
    public PostgresRelationQueryCompiledArtifact Artifact => artifact;
    /// <inheritdoc />
    public RelationQueryCompiledPlanReference Plan => artifact.Provenance.Plan;

    /// <summary>Executes exactly one parameterized SELECT, failing rather than returning a truncated result.</summary>
    /// <param name="parameters">Invocation values validated by the compiled artifact.</param>
    /// <param name="cancellationToken">Cancels connection, command and result reads.</param>
    /// <returns>Complete canonical row observations within the configured bounds.</returns>
    /// <exception cref="InvalidOperationException">An ambient transaction exists, a result bound is exceeded, or provider metadata is incompatible.</exception>
    /// <exception cref="ArgumentException">Invocation parameters fail the artifact binding contract.</exception>
    /// <exception cref="NotSupportedException">An invocation value requires temporal policy.</exception>
    /// <exception cref="OperationCanceledException">The operation is canceled.</exception>
    /// <remarks>Provider and cancellation failures propagate. No retry is performed. Row and decoded-value byte bounds
    /// protect result buffering; they do not impose a database CPU budget. Native command timeout still applies.</remarks>
    public async Task<ImmutableArray<ObservationValue>> ReadAsync(IReadOnlyDictionary<QueryParameterId, ObservationValue> parameters,
        CancellationToken cancellationToken = default)
    {
        return await ReadValuesAsync(parameters, executeCommand, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<ImmutableArray<ObservationValue>> ReadValuesAsync(IReadOnlyDictionary<QueryParameterId, ObservationValue> parameters,
        PostgresNpgsqlCommandExecutor execute, CancellationToken cancellationToken)
    {
        RequireUnattributed();
        var command = CreateCommand(parameters, cancellationToken);
        return Observe(await ReadRawAsync(new(command), execute, cancellationToken).ConfigureAwait(false));
    }

    internal PostgresNestedProjection<TResult>? PrepareProjection<TInput, TResult>(RelationQuery<TInput, TResult> query, bool stream)
    {
        if (query.NestedResultGraph is not { } graph || query.CompilationRequest.DefinitionDocument.Definition.Assembly is not { } assembly
            || !artifact.Contributors.IsEmpty || artifact.Paging is not null
            || artifact.ResultFields.Any(f => !f.Field.Path.TryGetDirectFieldName(out _))) return null;
        return PostgresNestedProjection<TResult>.Prepare(assembly, graph,
            artifact.ResultFields.Select(f => f.Field.Path.Segments[0].Segment!).ToArray(), presenceOrdinals, stream);
    }

    // Sessions and ReadOnceAsync consume each operation once. ReadAsync converts
    // it to a reusable Task at the public boundary. Only suspended state is pooled.
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    internal async ValueTask<TResult> ReadTypedAsync<TInput, TResult>(PostgresQueryReader<TInput, TResult> reader,
        PostgresNestedProjection<TResult>? projection, TInput input, NpgsqlTransaction? transaction, CancellationToken token,
        NpgsqlCommand? session = null)
    {
        RequireUnattributed();
        if (transaction is not null && session is not null)
            throw new ArgumentException("A read session cannot borrow a transaction.", nameof(session));
        var invocation = BindInput(reader.Definition, input, token);
        if (projection is { CanStream: true })
        {
            var stream = projection.Begin();
            await PostgresNpgsqlExecution.ProjectAsync(runtime.DataSource, transaction, invocation.Materialize(), stream.Add, token, session: session).ConfigureAwait(false);
            if (stream.TryFinish(token, out var value)) return value;
            return reader.AssembleFallback(new(stream.FallbackRows), stream.Rejection);
        }
        // Only data-source commands can return to this reader. A session owns its
        // connector and a transaction owns its command context. Overlap never waits
        // for the spare or borrows another invocation's parameters.
        var independent = nativeExecution && session is null && transaction is null;
        string? restored = null;
        if (independent && projection is not null && reducedTemplate is not null
            && ReferenceEquals(invocation.Command, scalarTemplate) && invocation.Argument.Value is string text)
        {
            restored = text;
            invocation = new(reducedTemplate, invocation.Argument);
        }
        var pooled = independent
            ? Interlocked.Exchange(ref idleCommand, null) ?? runtime.DataSource.CreateCommand(invocation.Command.Text)
            : null;
        try
        {
            if (pooled is not null && pooled.CommandText != invocation.Command.Text)
                pooled.CommandText = invocation.Command.Text;
            if (reader.ArrayProjection is { } array)
            {
                using var page = array.Begin();
                if (nativeExecution || transaction is not null || session is not null)
                {
                    await PostgresNpgsqlExecution.ProjectArrayAsync<TResult>(runtime.DataSource, transaction, invocation,
                        page, token, session ?? pooled, runtime.UsesUtf8 && transaction is null).ConfigureAwait(false);
                }
                else
                {
                    // Injected executors receive an owned command and supply complete raw rows.
                    var supplied = await ReadRawAsync(invocation, executeCommand, token).ConfigureAwait(false);
                    foreach (var row in supplied.Rows) page.Add(row.AsSpan());
                }
                if (array.TryProject(page, token, out var values)) return values;
                return reader.AssembleFallback(page.Snapshot(), PostgresProjectionRejection.InvalidRowField);
            }
            if (projection is not null && (nativeExecution || transaction is not null || session is not null))
            {
                using var buffer = projection.BeginBuffer();
                await PostgresNpgsqlExecution.ProjectNestedAsync<TResult>(runtime.DataSource, transaction, invocation,
                    buffer, token, session ?? pooled, runtime.UsesUtf8 && transaction is null, restored).ConfigureAwait(false);
                if (buffer.TryProject(token, out var value, out var rejection)) return value;
                return reader.AssembleFallback(buffer.Snapshot(), rejection);
            }
            var execute = transaction is null ? executeCommand : PostgresNpgsqlExecution.CreateTransactionExecutor(
                transaction.Connection ?? throw new InvalidOperationException("The supplied transaction is no longer active."), transaction);
            var raw = await ReadRawAsync(invocation, execute, token, session ?? pooled).ConfigureAwait(false);
            var reason = PostgresProjectionRejection.Unavailable;
            if (projection is not null && projection.TryProject(raw.Rows, token, out var result, out reason)) return result;
            return reader.AssembleFallback(raw, reason);
        }
        catch
        {
            pooled?.Dispose();
            pooled = null;
            throw;
        }
        finally
        {
            if (pooled is not null)
            {
                PostgresNpgsqlExecution.ClearInputs(pooled);
                // Detach auto-preparation state before execution on another connector.
                pooled.CommandText = invocation.Command.Text;
                if (Interlocked.CompareExchange(ref idleCommand, pooled, null) is not null)
                    pooled.Dispose();
            }
        }
    }

    internal PostgresSingletonProjection? PrepareSingleton(PostgresPersistenceBindings bindings,
        LogicalQueryDefinition body, int[] parents, int identity, bool omitRepeatedFields, bool inferPresence = false, bool flattenJoins = false) =>
        maximumBytes == long.MaxValue && resultTypes.All(PostgresRelationQueryScalarCatalog.CanReadBuffered)
            ? PostgresSingletonProjection.Prepare(bindings, body, artifact, maximumRows, parents, identity, omitRepeatedFields, inferPresence, flattenJoins)
            : null;

    internal PostgresFactoredProjection? PrepareFactoring(int[] parents) =>
        maximumBytes == long.MaxValue ? new(commandText, resultTypes, parents) : null;

    internal void ValidateReadConcurrency(int concurrency)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        if (concurrency == 1) return;
        var settings = new NpgsqlConnectionStringBuilder(runtime.DataSource.ConnectionString);
        if (settings.Pooling && concurrency > settings.MaxPoolSize)
            throw new ArgumentOutOfRangeException(nameof(concurrency), "Concurrency exceeds the connection pool size.");
    }

    internal async ValueTask<NpgsqlCommand> OpenReadCommandAsync(PostgresSingletonProjection? singleton, CancellationToken token)
    {
        CheckExecution(token);
        var connection = await runtime.DataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        return new(singleton?.Sql ?? commandText, connection);
    }

    internal async Task<PostgresWebJson?> ReadJsonAsync<TInput, TResult>(PostgresQueryReader<TInput, TResult> reader,
        PostgresNestedProjection<TResult>.JsonPlan writer, TInput input, CancellationToken token,
        PostgresFactoredProjection? factor, PostgresSingletonProjection? singleton = null, NpgsqlCommand? session = null)
    {
        var command = BindInput(reader.Definition, input, token).Materialize();
        var stream = writer.Begin();
        if (factor is null)
            await PostgresNpgsqlExecution.ProjectAsync(runtime.DataSource, null, command, stream.Add, token, stream.TryBuffered, singleton, session).ConfigureAwait(false);
        else
            await factor.ReadAsync(runtime.DataSource, command, stream.Add, stream.TryChild, token).ConfigureAwait(false);
        if (stream.TryFinish(token, out var value)) return value;
        return writer.Fallback(reader.AssembleFallback(new(stream.FallbackRows), stream.Rejection));
    }

    void RequireUnattributed()
    {
        if (!artifact.Contributors.IsEmpty)
            throw new InvalidOperationException("Use ReadRowsAsync to retain contributor-bearing query results.");
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    async ValueTask<PostgresNpgsqlCommandResult> ReadRawAsync(PostgresNpgsqlInvocation invocation,
        PostgresNpgsqlCommandExecutor execute, CancellationToken cancellationToken, NpgsqlCommand? reusable = null)
    {
        if (reusable is not null && reusable.CommandText != invocation.Command.Text)
            throw new InvalidOperationException("The reusable command belongs to a different query.");
        var raw = reusable is null
            ? await execute(invocation.Materialize(), cancellationToken).ConfigureAwait(false)
            : await PostgresNpgsqlExecution.ExecuteCommandAsync(reusable, invocation, cancellationToken).ConfigureAwait(false);
        if (raw.Rows.Length > maximumRows) throw new PostgresNpgsqlResultRowLimitExceededException(maximumRows);
        foreach (var row in raw.Rows)
            if (row.Length != resultTypes.Length) throw new InvalidOperationException("The native row width differs from its compiled projection.");
        return raw;
    }

    internal ImmutableArray<ObservationValue> Observe(PostgresNpgsqlCommandResult raw)
    {
        var result = ImmutableArray.CreateBuilder<ObservationValue>(raw.Rows.Length);
        foreach (var row in raw.Rows)
        {
            result.Add(ObservationValue.FromFieldAssignments(Fields(row)));
        }
        return result.MoveToImmutable();
    }

    PostgresNpgsqlInvocation BindInput<TInput, TResult>(RelationQuery<TInput, TResult> query, TInput input,
        CancellationToken cancellationToken)
    {
        // The typed query declares exactly one key or none. Only bypass its dictionary
        // when the compiled artifact expects the very same scalar.
        if (scalarTemplate is null || query.InvocationParameter != artifact.Parameters[0].Parameter)
            return new(CreateCommand(query.BindParameters(input), cancellationToken));

        var supplied = input is int number ? ObservationValue.FromInt64(number) : ObservationValue.FromObject(input);
        CheckExecution(cancellationToken);
        return BindScalar(scalarTemplate, supplied);
    }

    static void CheckExecution(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Transaction.Current is not null) throw new InvalidOperationException("Native query execution does not enlist in an ambient transaction.");
    }

    PostgresNpgsqlInvocation BindScalar(PostgresNpgsqlCommand template, in ObservationValue supplied)
    {
        var binding = artifact.Parameters[0];
        var value = PostgresRelationQueryCompiledArtifact.BindParameter(binding, supplied);
        if (value is string text) SqlUtf8.RequireText(text, "parameters");
        PostgresSqlDialect.Instance.ValidateParameter(value);
        return new(template, new(binding.Position, value ?? DBNull.Value));
    }

    PostgresNpgsqlCommand CreateCommand(IReadOnlyDictionary<QueryParameterId, ObservationValue> parameters,
        CancellationToken cancellationToken)
    {
        CheckExecution(cancellationToken);
        if (scalarTemplate is not null && parameters is Dictionary<QueryParameterId, ObservationValue> { Count: 1 } input
            && input.Comparer == EqualityComparer<QueryParameterId>.Default
            && input.TryGetValue(artifact.Parameters[0].Parameter, out var supplied))
            return BindScalar(scalarTemplate, supplied).Materialize();

        var statement = artifact.Bind(parameters);
        var length = statement.Parameters.Length;
        var bound = ImmutableArray.CreateBuilder<PostgresNpgsqlParameter>(length);
        for (var index = 0; index < length; index++)
            bound.Add(new(statement.Parameters[index].Value ?? DBNull.Value, parameterTypes[index], IsArray: false));
        return new(commandText, bound.MoveToImmutable(), resultTypes, maximumBytes, maximumRows, PermitTemporalValues: permitTemporalValues);
    }

    /// <summary>Executes a bounded statement directly into validated ordinal values with exact source contributors.</summary>
    /// <param name="parameters">Canonical invocation parameters checked by the artifact.</param>
    /// <param name="cancellationToken">Cancels execution and provider reads.</param>
    /// <returns>Complete owned output rows, including contributing occurrence identities; no provider buffers escape.</returns>
    /// <remarks>Uses one statement snapshot. No retries or partial result publication. Hidden identity/presence columns
    /// consume the same byte budget as visible values. Pool acquisition and provider failures propagate.</remarks>
    /// <exception cref="InvalidOperationException">The reader lacks a bound shape, metadata is inconsistent, or a result bound is exceeded.</exception>
    /// <exception cref="ArgumentException">Invocation parameters or decoded values violate their governing contracts.</exception>
    /// <exception cref="PostgresNpgsqlResultByteLimitExceededException">Visible values and hidden metadata exceed the cumulative byte budget.</exception>
    /// <exception cref="OperationCanceledException">Execution is canceled.</exception>
    public Task<ImmutableArray<RelationQueryOutputRow>> ReadRowsAsync(
        IReadOnlyDictionary<QueryParameterId, ObservationValue> parameters, CancellationToken cancellationToken = default)
        => ReadRowsCoreAsync(parameters, ordinalStorage: true, cancellationToken);

    internal async Task<ImmutableArray<RelationQueryOutputRow>> ReadRowsCoreAsync(
        IReadOnlyDictionary<QueryParameterId, ObservationValue> parameters, bool ordinalStorage,
        CancellationToken cancellationToken = default)
    {
        if (ordinalLayout is null) throw new InvalidOperationException("Bind an output shape before reading attributed rows.");
        var command = CreateCommand(parameters, cancellationToken);
        return await PostgresNpgsqlExecution.ExecuteRowsAsync(runtime.DataSource, command, DecodeRow, cancellationToken).ConfigureAwait(false);

        async ValueTask<RelationQueryOutputRow> DecodeRow(NpgsqlDataReader reader, PostgresNpgsqlResultBudget budget, CancellationToken token)
        {
            // Metadata leads on the wire, so both storage realizations can admit fields directly without a staging vector.
            var present = new bool[artifact.PresenceBindings.Length];
            for (var index = 0; index < present.Length; index++)
            {
                var column = index;
                if (!await reader.IsDBNullAsync(column, token).ConfigureAwait(false))
                    present[index] = (bool)await PostgresRelationQueryScalarCatalog.ReadPositionedAsync(reader, column,
                        PostgresRelationQueryScalarType.Boolean, budget, token).ConfigureAwait(false);
            }
            ObservationValue? outputIdentity = null;
            var occurrences = ImmutableArray.CreateBuilder<RelationQueryObservationOccurrence>(artifact.Contributors.Length);
            for (var index = 0; index < artifact.Contributors.Length; index++)
            {
                var contributor = artifact.Contributors[index];
                var column = present.Length + index;
                var absent = contributorPresence[index] >= 0 && !present[contributorPresence[index] - scalarTypes.Length];
                var isNull = await reader.IsDBNullAsync(column, token).ConfigureAwait(false);
                if (absent != isNull)
                    throw new InvalidOperationException("Contributor identity disagrees with source presence.");
                if (absent) continue;
                var raw = await PostgresRelationQueryScalarCatalog.ReadPositionedAsync(reader, column, contributorTypes[index], budget, token).ConfigureAwait(false);
                var identity = PostgresRelationQueryScalarCatalog.FormatKey(raw, contributorTypes[index]);
                if (string.IsNullOrWhiteSpace(identity)) throw new InvalidOperationException("Contributor identity is empty.");
                if (contributor.Binding == artifact.Branch.Binding) outputIdentity = ObservationValue.FromString(identity);
                occurrences.Add(new(new(occurrencePrefixes[index] + Uri.EscapeDataString(identity)),
                    contributor.Binding, contributor.Shape, identity));
            }
            var values = ordinalStorage ? ImmutableArray.CreateBuilder<ObservationValue>(scalarTypes.Length) : null;
            var fields = ordinalStorage ? null : new Dictionary<string, ObservationValue>(scalarTypes.Length, StringComparer.Ordinal);
            for (var index = 0; index < scalarTypes.Length; index++)
            {
                var column = present.Length + contributorTypes.Length + index;
                var value = await reader.IsDBNullAsync(column, token).ConfigureAwait(false) ? ObservationValue.Null
                    : PostgresRelationQueryScalarCatalog.ToObservationValue(
                        await PostgresRelationQueryScalarCatalog.ReadPositionedAsync(reader, column, scalarTypes[index], budget, token).ConfigureAwait(false), scalarTypes[index]);
                var field = artifact.ResultFields[index];
                var available = true;
                foreach (var dependency in presenceOrdinals[index]) available &= present[dependency - scalarTypes.Length];
                if (!available)
                {
                    if (value.Kind != ObservationValueKind.Null)
                        throw new InvalidOperationException("An absent binding carries a visible payload.");
                    value = ObservationValue.Undefined;
                }
                else if (value.Kind == ObservationValueKind.Null && field.ValueContract.Nullability == FieldNullability.NonNullable)
                {
                    if (field.ValueContract.Presence == FieldPresence.Optional) value = ObservationValue.Undefined;
                    else throw new ArgumentException("Native result violates its compiled non-null contract.");
                }
                if (value.Kind is not (ObservationValueKind.Null or ObservationValueKind.Undefined)
                    && ValueContractSemantics.Evaluate(field.ValueContract.Type, value) != ValueConstantCompatibility.Compatible)
                    throw new ArgumentException("Native result violates its compiled semantic value type.");
                if (values is not null) values.Add(value);
                else if (value.Kind != ObservationValueKind.Undefined) fields!.Add(ordinalLayout.FieldIdentities[index], value);
            }
            token.ThrowIfCancellationRequested();
            var observation = values is not null ? Observation.Create(outputShape, ordinalLayout, values.MoveToImmutable())
                : Observation.Create(outputShape, fields!);
            return new(outputShape.QualifiedId, observation.Value, identity: outputIdentity, root: null,
                occurrences.Count == occurrences.Capacity ? occurrences.MoveToImmutable() : occurrences.ToImmutable(), unresolvedGaps: []);
        }
    }

    IEnumerable<KeyValuePair<FieldPath, ObservationValue>> Fields(ImmutableArray<object?> row)
    {
        for (var index = 0; index < artifact.ResultFields.Length; index++)
        {
            var field = artifact.ResultFields[index];
            if (!IsPresent(row, presenceOrdinals[index])) continue;
            yield return new(field.Field.Path, row[index] is { } raw
                ? PostgresRelationQueryScalarCatalog.ToObservationValue(raw, scalarTypes[index]) : ObservationValue.Null);
        }
    }

    static bool IsPresent(ImmutableArray<object?> row, int[] dependencies)
    {
        foreach (var ordinal in dependencies) if (row[ordinal] is not true) return false;
        return true;
    }

    internal static PostgresRelationQueryScalarType?[] ParameterTypes(PostgresRelationQueryCompiledArtifact artifact)
    {
        var contracts = artifact.Parameters.Select(p => (p.Position, p.ValueContract))
            .Concat(artifact.SuppliedFields.Select(f => (f.Position, f.ValueContract)))
            .ToDictionary(binding => binding.Position, binding => binding.ValueContract);
        return artifact.Statement.Parameters.Select(slot => slot.Kind == SqlParameterBindingKind.Runtime
            ? (PostgresRelationQueryScalarType?)RequireScalar(contracts[slot.Position])
            : ConstantScalar(slot.Constant!.Kind)).ToArray();
    }

    internal static PostgresRelationQueryScalarType RequireScalar(ValueContract contract) =>
        PostgresRelationQueryScalarCatalog.TryFromSemanticType(contract.Type, out var scalar)
            ? scalar : throw new ArgumentException("A parameter has no exact PostgreSQL scalar encoding.");

    static PostgresRelationQueryScalarType? ConstantScalar(SqlConstantKind kind) => kind switch
    {
        SqlConstantKind.Null => null,
        SqlConstantKind.Boolean => PostgresRelationQueryScalarType.Boolean,
        SqlConstantKind.Int32 => PostgresRelationQueryScalarType.Int32,
        SqlConstantKind.Int64 => PostgresRelationQueryScalarType.Int64,
        SqlConstantKind.Decimal => PostgresRelationQueryScalarType.Numeric,
        SqlConstantKind.String => PostgresRelationQueryScalarType.Text,
        SqlConstantKind.Uuid => PostgresRelationQueryScalarType.Uuid,
        SqlConstantKind.Date => PostgresRelationQueryScalarType.Date,
        SqlConstantKind.Timestamp => PostgresRelationQueryScalarType.Timestamp,
        SqlConstantKind.TimestampWithTimeZone => PostgresRelationQueryScalarType.TimestampWithTimeZone,
        SqlConstantKind.Bytes => PostgresRelationQueryScalarType.Bytea,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
