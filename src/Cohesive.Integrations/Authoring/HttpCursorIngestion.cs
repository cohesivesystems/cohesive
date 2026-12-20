using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cohesive.Contracts;
using Cohesive.Execution;

namespace Cohesive.Integrations.Authoring;

/// <summary>Runs a live or finite HTTP cursor feed through an acquire, publish, advance and settle Process.</summary>
/// <typeparam name="TPage">JSON response, including its opaque continuation.</typeparam>
/// <typeparam name="TRecord">One unit of idempotent publication.</typeparam>
/// <remarks>Use a single active consumer per address. Publication and checkpointing are separate commits.
/// A failed page can redeliver earlier records. Only the supplied ledger owns persistent progress.
/// The Process and local completion receipts are transient. No remote acknowledgement is sent.</remarks>
public sealed class HttpCursorIngestion<TPage, TRecord> where TPage : class
{
    readonly CursorProtocol<TPage> model;
    readonly IngestionProcess process;
    readonly IngestionLedgerAddress address;
    readonly IIngestionLedger ledger;
    readonly string format;
    readonly Uri endpoint;
    readonly Func<TPage, IReadOnlyList<TRecord>> records;
    readonly Func<TPage, string?> nextCursor;
    readonly Func<TRecord, CancellationToken, ValueTask<PublicationDecision>> publish;
    readonly int maxConcurrency;
    /// <summary>Optional ordered isolation policy pinned on the next successful checkpoint.</summary>
    public IngestionRecordIsolation<TRecord>? Isolation { get; }
    // Retain at most one exact selection. Repeated idle polls reuse its verified closure.
    (string? Token, IntegrationCompilation Compilation) cached;
    int active;

    /// <summary>Bind once. The caller owns the client, ledger and sink lifetime.</summary>
    /// <param name="address">Consumer identity, including trusted source and partition.</param>
    /// <param name="client">Configured HTTP client with a base address.</param>
    /// <param name="path">Relative GET path without a query or fragment.</param>
    /// <param name="format">Stable identity of the source cursor format.</param>
    /// <param name="records">Ordered records on the received page.</param>
    /// <param name="nextCursor">Opaque next token. An idle page repeats the current token.</param>
    /// <param name="publish">Complete only after committing this record or confirming its prior acceptance.</param>
    /// <param name="ledger">Receipt-aware progress store. Reuse it across host replacements.</param>
    /// <param name="revision">Change this when the protocol or publication semantics change.</param>
    /// <param name="maxConcurrency">One preserves order. Use larger values only for independent records.</param>
    public HttpCursorIngestion(IngestionLedgerAddress address, HttpClient client, string path, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        Func<TRecord, CancellationToken, Task> publish, IIngestionLedger ledger, string revision = "1",
        int maxConcurrency = 1)
        : this(address, client, path, format, records, nextCursor, ledger, revision, maxConcurrency, null,
            publish ?? throw new ArgumentNullException(nameof(publish)), null) { }

    /// <summary>Bind publication to an exact Process in the feed destination and partition.
    /// Rejected outcomes take the publication failure branch and stop this page before progress.</summary>
    public HttpCursorIngestion(IngestionLedgerAddress address, HttpClient client, string path, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        IProcessPublication<TRecord> publish, IIngestionLedger ledger, string revision = "1",
        int maxConcurrency = 1, IngestionRecordIsolation<TRecord>? isolation = null)
        : this(address, client, path, format, records, nextCursor, ledger, revision, maxConcurrency, null,
            null, publish ?? throw new ArgumentNullException(nameof(publish)), isolation: isolation) { }

    /// <summary>Bind a finite source and a callback that confirms each record after commit.</summary>
    public HttpCursorIngestion(IngestionLedgerAddress address, HttpClient client, string path, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        Func<TRecord, CancellationToken, Task> publish, IIngestionLedger ledger, CursorEnd until,
        string revision = "1", int maxConcurrency = 1)
        : this(address, client, path, format, records, nextCursor, ledger, revision, maxConcurrency, until,
            publish ?? throw new ArgumentNullException(nameof(publish)), null) { }

    /// <summary>Bind a finite source to a typed Process publication and explicit end rule.</summary>
    public HttpCursorIngestion(IngestionLedgerAddress address, HttpClient client, string path, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        IProcessPublication<TRecord> publish, IIngestionLedger ledger, CursorEnd until,
        string revision = "1", int maxConcurrency = 1, IngestionRecordIsolation<TRecord>? isolation = null)
        : this(address, client, path, format, records, nextCursor, ledger, revision, maxConcurrency, until,
            null, publish ?? throw new ArgumentNullException(nameof(publish)), isolation: isolation) { }

    /// <summary>Read a live or finite source via an explicitly repeatable POST and publish to a bound Process.</summary>
    public HttpCursorIngestion(IngestionLedgerAddress address, HttpClient client, CursorPost post, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        IProcessPublication<TRecord> publish, IIngestionLedger ledger, CursorEnd? until = null,
        string revision = "1", int maxConcurrency = 1, IngestionRecordIsolation<TRecord>? isolation = null)
        : this(address, client, post?.Path ?? throw new ArgumentNullException(nameof(post)), format, records, nextCursor,
            ledger, revision, maxConcurrency, until, null, publish ?? throw new ArgumentNullException(nameof(publish)), post, isolation: isolation) { }

    /// <summary>Read a live or finite source via an explicitly repeatable POST and confirm records after commit.</summary>
    public HttpCursorIngestion(IngestionLedgerAddress address, HttpClient client, CursorPost post, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        Func<TRecord, CancellationToken, Task> publish, IIngestionLedger ledger, CursorEnd? until = null,
        string revision = "1", int maxConcurrency = 1)
        : this(address, client, post?.Path ?? throw new ArgumentNullException(nameof(post)), format, records, nextCursor,
            ledger, revision, maxConcurrency, until, publish ?? throw new ArgumentNullException(nameof(publish)), null, post) { }

    HttpCursorIngestion(IngestionLedgerAddress address, HttpClient client, string path, string format,
        Func<TPage, IReadOnlyList<TRecord>> records, Func<TPage, string?> nextCursor,
        IIngestionLedger ledger, string revision, int maxConcurrency, CursorEnd? until,
        Func<TRecord, CancellationToken, Task>? callback, IProcessPublication<TRecord>? publication, CursorPost? post = null,
        IngestionRecordIsolation<TRecord>? isolation = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(client);
        address.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);
        this.address = address;
        this.ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        this.records = records ?? throw new ArgumentNullException(nameof(records));
        this.nextCursor = nextCursor ?? throw new ArgumentNullException(nameof(nextCursor));
        if (publication is not null)
        {
            if (publication.Scope != new InteractionAuthorityScope(address.Destination, address.Partition)
                || publication.Document.Reference != publication.Target.Process)
                throw new ArgumentException("Publication command must match the destination, partition and Process reference.", nameof(publication));
            publish = (item, ct) => publication.PublishAsync(address.Source, item, ct);
        }
        else
        {
            publish = async (item, ct) =>
            {
                await callback!(item, ct).ConfigureAwait(false);
                return PublicationDecision.Accepted;
            };
        }
        if (isolation is not null && maxConcurrency != 1)
            throw new ArgumentException("Record isolation requires sequential publication.", nameof(isolation));
        Isolation = isolation;
        this.maxConcurrency = maxConcurrency;
        this.format = format;
        var site = client.BaseAddress ?? throw new ArgumentException("A feed base address is required.", nameof(client));
        endpoint = new Uri(site, ProviderJsonPath.RequireRelative(path));
        if (site.Scheme != Uri.UriSchemeHttp && site.Scheme != Uri.UriSchemeHttps || endpoint.Authority != site.Authority)
            throw new ArgumentException("The read must use the configured HTTP site.", nameof(client));
        model = new(address, client, path, format, revision, until, post, publication?.Target, publication?.Document, isolation?.Policy);
        cached = (null, Compile(null));
        process = new(cached.Compilation);
    }

    /// <summary>The compiled source termination rule, or null for a live feed.</summary>
    public CursorEnd? End => process.Definition.End;

    /// <summary>Opt into a checked command upgrade before acquisition. Invalid declarations fail at binding.
    /// Storage errors and conflicting migrations stop polling. A replacement reads the committed result.</summary>
    public CursorCommandMigration? Migration
    {
        get;
        init
        {
            value?.Validate(process.Definition);
            field = value;
        }
    }

    /// <summary>Inspect the actual provider binding, page scope, requests and lowered Process without I/O.</summary>
    public IntegrationCompilation Compile(string? after) => model.Compile(after);

    /// <summary>Run one page. Return the number of accounted records, including isolated records. Errors leave unconfirmed progress unresolved.</summary>
    public async Task<int> PollAsync(CancellationToken cancellationToken = default) =>
        (await ReadPageAsync(cancellationToken).ConfigureAwait(false)).Count;

    /// <summary>Drain a finite source through confirmed exhaustion. Restart with the same ledger to resume.
    /// Acquisition, publication and ledger errors propagate to the host.</summary>
    public async Task RunBackfillAsync(CancellationToken cancellationToken = default)
    {
        if (End is null) throw new InvalidOperationException("Backfill requires an explicit cursor end rule.");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((await ReadPageAsync(cancellationToken).ConfigureAwait(false)).Exhausted) return;
        }
    }

    async Task<(int Count, bool Exhausted)> ReadPageAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref active, 1) != 0)
            throw new InvalidOperationException("A poll is already in progress for this host.");
        try
        {
            var current = await ledger.ReadAsync(address, cancellationToken).ConfigureAwait(false);
            var cursor = current?.Position as IngestionCursorPosition;
            if (current is not null && (current.Address != address
                || current.Isolation is not null && current.Isolation != Isolation?.Policy
                || current.Revision < 1 || cursor is null || cursor.Format != format
                || cursor.ValidUntilUtc <= DateTimeOffset.UtcNow))
                throw new InvalidOperationException("Incompatible or expired feed checkpoint.");
            if (current is not null && current.Definition != process.Reference)
            {
                if (Migration is null)
                    throw new InvalidOperationException("Incompatible or expired feed checkpoint.");
                var change = new IngestionCommandChange(Migration.Previous, process.Definition)
                    { Page = Migration.Page(process.Definition) };
                var proposal = change.Prepare(current, process.Reference, process.Origin);
                var result = await ledger.AdvanceAsync(proposal, cancellationToken).ConfigureAwait(false);
                if (result.Disposition is not (IngestionLedgerDisposition.Advanced or IngestionLedgerDisposition.Replayed)
                    || result.Receipt?.Advance != proposal.Reference)
                    throw new InvalidOperationException($"Checkpoint migration failed: {result.DiagnosticCode}.");
                // A retained receipt can be older than the head. Never resume from that receipt alone.
                current = await ledger.ReadAsync(address, cancellationToken).ConfigureAwait(false);
                if (current != result.Receipt.Entry)
                    throw new InvalidOperationException("Checkpoint moved during migration.");
            }
            if (cursor is { Token: null })
            {
                if (End is null) throw new InvalidOperationException("A live feed cannot resume an exhausted cursor.");
                return (0, true);
            }

            var selection = new CursorSelection(address.Source, cursor?.Token);
            if (selection.After != cached.Token) cached = (selection.After, Compile(selection.After));
            var binding = cached.Compilation;
            var definition = process.Definition;
            var count = 0;
            var exhausted = false;
            async Task<object> Dispatch(RequestEnvelope request)
            {
                var payload = request.Payload.Value ?? throw new InvalidDataException("Missing ingestion payload.");
                if (request.Contract == definition.Acquire)
                    return await AcquireAsync(model.Resolve(binding), payload.Deserialize<CursorSelection>()!, cancellationToken).ConfigureAwait(false);
                if (request.Contract == definition.Publish)
                    return await PublishAsync(payload.Deserialize<TPage>()!, current, cancellationToken).ConfigureAwait(false);
                if (request.Contract == definition.AdvanceLedger)
                {
                    var page = payload.Deserialize<CursorPublication>()!;
                    var progress = await AdvanceAsync(page, current, cancellationToken).ConfigureAwait(false);
                    exhausted = End is not null && page.Next is null;
                    return progress;
                }
                if (request.Contract != definition.Settle)
                    throw new InvalidOperationException("Unbound ingestion request.");
                count = payload.Deserialize<CursorProgress>()!.Count;
                return new CursorSettlement(count);
            }
            await process.ExecuteAsync(selection, Dispatch, cancellationToken).ConfigureAwait(false);
            return (count, exhausted);
        }
        finally { Volatile.Write(ref active, 0); }
    }

    /// <summary>Poll immediately, then once per tick without overlap. Retry transient read failures on the next
    /// tick. Invalid data, publication failures and ambiguous ledger results propagate to the supervisor.</summary>
    public async Task RunAsync(TimeSpan interval, Action<Exception> onRetry, CancellationToken cancellationToken)
    {
        if (End is not null) throw new InvalidOperationException("Use RunBackfillAsync for a finite cursor.");
        ArgumentNullException.ThrowIfNull(onRetry);
        using var timer = new PeriodicTimer(interval);
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { await PollAsync(cancellationToken).ConfigureAwait(false); }
            catch (TransientReadException error) { onRetry(error.InnerException!); }
        } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
    }

    sealed class TransientReadException(Exception cause) : HttpRequestException("Retryable feed acquisition failure.", cause);

    async Task<TPage> AcquireAsync(HttpClient http, CursorSelection selection, CancellationToken ct)
    {
        try
        {
            if (process.Definition.Post is { } post)
            {
                var body = new Dictionary<string, string?> { [post.CursorProperty] = selection.After };
                using var response = await http.PostAsJsonAsync(endpoint, body, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException("Expected a completed cursor query.");
                return await response.Content.ReadFromJsonAsync<TPage>(ct).ConfigureAwait(false)
                    ?? throw new InvalidDataException("Missing feed page.");
            }
            var url = selection.After is null ? endpoint
                : new Uri(endpoint.AbsoluteUri + "?cursor=" + Uri.EscapeDataString(selection.After));
            return await http.GetFromJsonAsync<TPage>(url, ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("Missing feed page.");
        }
        catch (HttpRequestException error) when (error.StatusCode is null or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError)
        { throw new TransientReadException(error); }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested)
        { throw new TransientReadException(error); }
    }

    async Task<object> PublishAsync(TPage page, IngestionLedgerEntry? current, CancellationToken ct)
    {
        var items = records(page) ?? throw new InvalidDataException("Missing feed records.");
        var next = nextCursor(page);
        var previous = (current?.Position as IngestionCursorPosition)?.Token;
        var emptyRepeat = items.Count == 0 && next == previous;
        if (End is null && emptyRepeat)
            return new CursorPublication(0, null, null);

        // Only the declared terminal signal may become a retained null cursor.
        var terminal = End switch
        {
            CursorEnd.EmptyPage => emptyRepeat,
            CursorEnd.NullCursor => next is null,
            _ => false
        };
        if (terminal) next = null;
        if ((!terminal && (next is null || next == previous))
            || !IngestionLedgerReduction.ValidateSelection(current, address, process.Reference, current?.Revision ?? 0,
                new IngestionCursorPosition(format, next), Isolation?.Policy).IsValid)
            throw new InvalidDataException("Expected an advancing cursor or the declared end of the source.");

        var content = IngestionContentReference.Describe("page", JsonSerializer.SerializeToUtf8Bytes(page), "application/json");
        if (maxConcurrency == 1)
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var decision = Isolation is null
                    ? await publish(item, ct).ConfigureAwait(false)
                    : await Isolation.ProcessAsync(address, item, publish, ct).ConfigureAwait(false);
                if (decision is { } result && result != PublicationDecision.Accepted) return new CursorRefusal(result);
            }
        }
        else
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct };
            CursorRefusal? refusal = null;
            await Parallel.ForEachAsync(items, options, async (item, token) =>
            {
                if (Volatile.Read(ref refusal) is not null) return;
                var decision = await publish(item, token).ConfigureAwait(false);
                if (decision != PublicationDecision.Accepted)
                    Interlocked.CompareExchange(ref refusal, new CursorRefusal(decision), null);
            }).ConfigureAwait(false);
            if (refusal is not null) return refusal;
        }
        return new CursorPublication(items.Count, next, content.Sha256);
    }

    async Task<CursorProgress> AdvanceAsync(CursorPublication page, IngestionLedgerEntry? current, CancellationToken ct)
    {
        if (End is null && page.Next is null) return new(0);
        var revision = current?.Revision ?? 0;
        var receipt = new IngestionPublicationReceipt(FormattableString.Invariant($"page/{revision}/{page.Digest}"),
            page.Digest!, FormattableString.Invariant($"local/{revision}"));
        var document = IngestionLedgerDocuments.Create(new(address, process.Reference, revision,
            new IngestionCursorPosition(format, page.Next), receipt) { Isolation = Isolation?.Policy }, process.Origin);
        var result = await ledger.AdvanceAsync(document, ct).ConfigureAwait(false);
        if (result.Disposition is not (IngestionLedgerDisposition.Advanced or IngestionLedgerDisposition.Replayed)
            || result.Receipt?.Advance != document.Reference)
            throw new InvalidOperationException($"Feed progress was not confirmed: {result.Disposition} ({result.DiagnosticCode}).");
        return new(page.Count);
    }
}

internal sealed record CursorSelection(string Source, string? After);
internal sealed record CursorPublication(int Count, string? Next, string? Digest);
internal sealed record CursorRefusal(
    [property: JsonConverter(typeof(JsonStringEnumConverter<PublicationDecision>))] PublicationDecision Decision);
internal sealed record CursorProgress(int Count);
internal sealed record CursorSettlement(int Count);

internal sealed class CursorProtocol<TPage> : IntegrationModel<CursorSelection>
{
    readonly IngestionHandle<CursorSelection> pages;
    readonly IntegrationProvider<CursorSelection> provider;
    readonly ConnectionReference connection = ConnectionReference.Named("source");
    readonly ConnectionBindings bindings;
    readonly IntegrationRuntime runtime;
    readonly IngestionLedgerAddress address;

    public CursorProtocol(IngestionLedgerAddress address, HttpClient client, string path, string format, string revision,
        CursorEnd? until, CursorPost? post, ProcessPublicationTarget? target, ExecutionDefinitionDocument? command, IngestionIsolationPolicy? isolation)
        : base(address.Flow, revision)
    {
        this.address = address;
        var profile = post is null
            ? ProviderOperationProfile.Define(address.Flow + "/get", revision, address.Source, "GET " + path, "HTTP")
            : ProviderOperationProfile.Define(address.Flow + "/post", revision, address.Source, post.Operation, "HTTP");
        var source = IntegrationConnection.Define(address.Flow + "/site", revision, address.Source, address.Source, "HTTP", client.BaseAddress!.AbsoluteUri);
        bindings = new ConnectionBindings().Bind(connection, source);
        runtime = new IntegrationRuntime().Register(profile, source, client);
        var recovery = Recovery("retry").StableRequestIdentity().ReconcileAmbiguousOutcomes()
            .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1));
        var read = Request<CursorSelection>("read").Result<TPage>("page").Recovery(recovery);
        var publish = Request<TPage>("publish").Result<CursorPublication>("accepted").Recovery(recovery);
        if (target is not null) publish.Failure<CursorRefusal>("rejected");
        var advance = Request<CursorPublication>("progress").Result<CursorProgress>("confirmed").Recovery(recovery);
        var settle = Request<CursorProgress>("settle").Result<CursorSettlement>("complete").Recovery(recovery);
        var coverage = Property("coverage").Kind(ContractPropertyKinds.DataIntegrity).Invariant()
            .Predicate(new { AllRecords = true }).Assume(new { StableRevisions = true })
            .Subject(p => p.Source).KeyDomain(address.Flow).Boundary(publish).Cursor(p => p.After, format);
        pages = Ingestion("pages").Acquire(read).Publish(publish).AdvanceProgress(advance).Settle(settle).Requires(coverage);
        if (isolation is not null) pages.IsolateInvalid(isolation);
        if (post is not null) pages.ReadByPost(post);
        if (until is { } rule) pages.EndAt(rule);
        if (target is not null) pages.BindDestination(target, command!);
        provider = pages.Provider(profile);
    }

    internal IntegrationCompilation Compile(string? after)
    {
        var compilation = pages.For(new(address.Source, after)).Use(provider).Through(connection).ForConsumer(address).Compile(bindings);
        if (!compilation.IsSuccessful)
            throw new InvalidOperationException(string.Join("; ", compilation.Validation.Diagnostics.Select(d => d.Message)));
        return compilation;
    }

    internal HttpClient Resolve(IntegrationCompilation compilation) => runtime.Resolve<HttpClient>(compilation);
}
