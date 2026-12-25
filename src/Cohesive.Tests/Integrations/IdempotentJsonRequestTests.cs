using System.Net;
using System.Net.Http.Json;
using Cohesive.Integrations.Authoring;

namespace Cohesive.Tests.Integrations;

public sealed class IdempotentJsonRequestTests
{
    public sealed record Intent(string Sku);
    public sealed record Receipt(string Reference);
    sealed class Partner : IntegrationModel<Intent>
    {
        public RequestHandle<Intent, Receipt> Reserve { get; }
        public Partner(bool declareRecovery = true) : base("test/partner","1")
        {
            Reserve = Request<Intent>("reserve").Result<Receipt>("reserved");
            if (declareRecovery) Reserve.Recovery(Recovery("policy").StableRequestIdentity()
                .ReusePriorDisposition().ReconcileAmbiguousOutcomes().RetainEvidenceFor(TimeSpan.FromDays(1)));
        }
    }

    sealed class Transport(Func<HttpRequestMessage,HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct) =>
            Task.FromResult(send(request));
    }

    public sealed record Refusal(string Code, string Key);

    sealed class Accounts : IDisposable
    {
        public readonly List<string> Calls = [];
        public readonly Queue<Func<HttpResponseMessage>> Replies = new();
        readonly HttpClient a, b;
        public readonly RequestProviders<Intent,ProviderDecision<Receipt,Refusal>> Providers;
        public readonly RequestProviderFallback<Intent,Receipt,Refusal> Fallback;
        public readonly string Plan;

        public Accounts(string failure = "unavailable")
        {
            HttpClient Client(string name) => new(new Transport(request =>
            {
                if (request.Method == HttpMethod.Post)
                    Assert.Equal("wire:key", request.Headers.GetValues("Idempotency-Key").Single());
                else
                    Assert.EndsWith("/wire%3Akey", request.RequestUri!.AbsolutePath);
                Calls.Add(name + "/" + request.Method.Method);
                return Replies.Dequeue()();
            })) { BaseAddress = new("https://example.test") };
            a = Client("a");
            b = Client("b");
            var reserve = new Partner().Reserve.Failure<Refusal>(failure);
            IdempotentJsonRequest<Intent,ProviderDecision<Receipt,Refusal>> Bind(HttpClient client) =>
                reserve.BindIdempotentJson<Refusal>(client, "reserve", "lookup", failure,
                    HttpStatusCode.UnprocessableEntity);
            Providers = new(("a","1",Bind(a)), ("b","2",Bind(b)), ("c","3",Bind(a)));
            Fallback = new(Providers, (key, reason) => reason.Key == key && reason.Code == "NotAccepted");
            Plan = Providers.Selection([new("a", ["x"]), new("b", ["x"]), new("c", [])])
                .Choose(["x"], "b").PinFallback("wire:key");
        }

        public void Refuse(string key = "wire:key", string code = "NotAccepted") =>
            Replies.Enqueue(() => new(HttpStatusCode.UnprocessableEntity)
                { Content = JsonContent.Create(new Refusal(code, key)) });

        public void Dispose()
        {
            a.Dispose();
            b.Dispose();
        }
    }

    sealed class Charges : IProviderSpendLedger
    {
        public bool Full;
        public readonly List<(string Resource, long Price)> Holds = [];
        public readonly List<string> Credits = [];

        public ValueTask<bool> TryHoldAsync(string resource, string key, long price, long period,
            ProviderAllowance allowance, CancellationToken ct)
        {
            Holds.Add((resource, price));
            return ValueTask.FromResult(!Full);
        }

        public ValueTask RefuseAsync(string resource, string key, CancellationToken ct)
        {
            Credits.Add(resource);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task SharedSlotsAreLocalToTheResourceAndReleasedOnCancellation()
    {
        using var f = new Accounts();
        var a = f.Providers.Select("a");
        var b = f.Providers.Select("b");
        var c = f.Providers.Select("c");
        var policy = new ProviderAllowance(2, 1, 20);
        var ledger = new Charges();
        var gates = new ProviderAdmission(ledger, () => 1, (a, "shared", policy), (b, "shared", policy), (c, "other", policy));
        Assert.Throws<ArgumentException>(() => new ProviderAdmission(ledger, () => 1,
            (a, "shared", policy), (b, "shared", new(2, 2, 20))));
        using (var first = await gates.EnterAsync(a, "first", 1, default))
        {
            Assert.NotNull(first);
            Assert.Null(await gates.EnterAsync(b, "another", 1, default));
            using var other = await gates.EnterAsync(c, "independent", 1, default);
            Assert.NotNull(other);
            Assert.Equal(2, ledger.Holds.Count);
        }
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await gates.EnterAsync(b, "cancelled", 1, stop.Token));
        using var retry = await gates.EnterAsync(b, "another", 1, default);
        Assert.NotNull(retry);
    }

    [Fact]
    public async Task DeferralAndAmbiguityKeepTheWinnerAndOnlyProvenRefusalCreditsSpend()
    {
        using var f = new Accounts();
        var a = f.Providers.Select("a");
        var b = f.Providers.Select("b");
        var ledger = new Charges();
        var period = 0;
        var quote = new Partner(false).Reserve.SingleAttempt(TimeSpan.FromSeconds(2));
        var round = new ProviderQuoteRound<Intent,Receipt>(TimeSpan.FromSeconds(1), (_, reply) => int.Parse(reply.Reference),
            (a, quote.BindSingleAttempt((_, _) => Task.FromResult(new Receipt("10")))),
            (b, quote.BindSingleAttempt((_, _) => Task.FromResult(new Receipt("15")))));
        Assert.Throws<ArgumentException>(() => round.WithLimits(new(ledger, () => period, (a, "first", new(1, 1, 20)))));
        var limited = round.WithLimits(new(ledger, () => period, (a, "first", new(1, 1, 20)), (b, "second", new(1, 1, 20))));
        Task<ProviderFallbackStep<string>> Step(string? progress) =>
            limited.AdvanceAsync(f.Fallback, "quote1:" + f.Plan, new("x"), progress, ok => ok.Identity, _ => "no", () => "none");
        var choice = Assert.IsType<ProviderFallbackStep<string>.Continue>(await Step(null));
        Assert.IsType<ProviderFallbackStep<string>.Deferred>(await Step(choice.Checkpoint));
        Assert.Empty(ledger.Holds);
        period++;
        ledger.Full = true;
        Assert.IsType<ProviderFallbackStep<string>.Deferred>(await Step(choice.Checkpoint));
        Assert.Empty(f.Calls);
        ledger.Full = false;
        f.Replies.Enqueue(() => throw new HttpRequestException());
        await Assert.ThrowsAsync<HttpRequestException>(() => Step(choice.Checkpoint));
        f.Refuse("wrong");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => Step(choice.Checkpoint));
        Assert.Empty(ledger.Credits);
        f.Refuse();
        var next = Assert.IsType<ProviderFallbackStep<string>.Continue>(await Step(choice.Checkpoint));
        Assert.Equal(["first"], ledger.Credits);
        f.Replies.Enqueue(() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new Receipt("ok")) });
        Assert.IsType<ProviderFallbackStep<string>.Complete>(await Step(next.Checkpoint));
        Assert.Equal(["a/GET", "a/GET", "a/GET", "b/GET"], f.Calls);
        Assert.All(ledger.Holds.Take(4), charge => Assert.Equal(("first", 10L), charge));
        Assert.Equal(("second", 15L), ledger.Holds.Last());
    }

    [Fact]
    public async Task CompareAllEligibleAccountsAndResumeAfterARefusalWithoutRequoting()
    {
        using var fixture = new Accounts();
        var providers = fixture.Providers;
        var identity = providers.Selection([new("a", ["cold"]), new("b", ["cold"]), new("c", [])])
            .Choose(["cold"], "b").PinForQuotes("wire:key");
        var quote = new Partner(false).Reserve.SingleAttempt(TimeSpan.FromMinutes(1));
        var low = new TaskCompletionSource<Receipt>();
        var high = new TaskCompletionSource<Receipt>();
        var calls = new List<string>();
        SingleAttemptRequest<Intent, Receipt> Bind(string account, Task<Receipt> reply) =>
            quote.BindSingleAttempt((_, _) => { calls.Add(account); return reply; });
        var round = new ProviderQuoteRound<Intent, Receipt>(TimeSpan.FromSeconds(3),
            (_, response) => int.Parse(response.Reference),
            (providers.Select("a"), Bind("a", low.Task)), (providers.Select("b"), Bind("b", high.Task)));
        Task<ProviderFallbackStep<string>> Step(string? checkpoint, string? plan = null) =>
            round.AdvanceAsync(fixture.Fallback, plan ?? identity, new("x"), checkpoint,
                win => win.Identity, _ => "exhausted", () => "empty");
        var pending = Step(null);
        Assert.Equal(["b", "a"], calls);
        high.SetResult(new("12"));
        Assert.False(pending.IsCompleted);
        low.SetResult(new("7"));
        var selection = Assert.IsType<ProviderFallbackStep<string>.Continue>(await pending);
        Assert.Empty(fixture.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Step(selection.Checkpoint, identity + "-other"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Step("{}"));
        Assert.Empty(fixture.Calls);
        fixture.Refuse();
        var progress = Assert.IsType<ProviderFallbackStep<string>.Continue>(await Step(selection.Checkpoint));
        fixture.Replies.Enqueue(() => throw new HttpRequestException());
        await Assert.ThrowsAsync<HttpRequestException>(() => Step(progress.Checkpoint));
        fixture.Replies.Enqueue(() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new Receipt("yes")) });
        var winner = Assert.IsType<ProviderFallbackStep<string>.Complete>(await Step(progress.Checkpoint));
        Assert.Equal("route1:b:2:wire:key", winner.Decision);
        Assert.Equal(["a/GET", "b/GET", "b/GET"], fixture.Calls);
        Assert.Equal(["b", "a"], calls);
    }

    [Fact]
    public async Task TiesUseFrozenPreferenceAndLegacyDeliveriesBypassTheQuoteRound()
    {
        using var f = new Accounts();
        var quote = new Partner(false).Reserve.SingleAttempt(TimeSpan.FromMinutes(1));
        var calls = 0;
        var same = quote.BindSingleAttempt((_, _) => { calls++; return Task.FromResult(new Receipt("tie")); });
        var round = new ProviderQuoteRound<Intent, Receipt>(TimeSpan.FromSeconds(1), (_, _) => 12,
            (f.Providers.Select("a"), same), (f.Providers.Select("b"), same));
        Task<ProviderFallbackStep<string>> Step(string plan, string? checkpoint = null) =>
            round.AdvanceAsync(f.Fallback, plan, new("x"), checkpoint, win => win.Identity, _ => "no", () => "none");
        var plan = "quote1:" + f.Plan;
        await Assert.ThrowsAnyAsync<ArgumentException>(() => Step(plan.Replace("wire:key", "..")));
        Assert.Equal(0, calls);
        var saved = Assert.IsType<ProviderFallbackStep<string>.Continue>(await Step(plan));
        for (int i = 0; i < 2; i++)
            f.Replies.Enqueue(() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new Receipt("yes")) });
        await Step(plan, saved.Checkpoint);
        await Step(f.Plan);
        Assert.Equal(2, calls);
        Assert.Equal(["b/GET", "b/GET"], f.Calls);
    }

    [Fact]
    public async Task UnknownAndSlowOffersCannotHoldTheRoundOrHideCallerCancellation()
    {
        using var f = new Accounts();
        var quote = new Partner(false).Reserve.SingleAttempt(TimeSpan.FromMinutes(1));
        var never = new TaskCompletionSource<Receipt>();
        var a = f.Providers.Select("a");
        var b = f.Providers.Select("b");
        var round = new ProviderQuoteRound<Intent, Receipt>(TimeSpan.FromMilliseconds(50), (_, _) => 1,
            (a, quote.BindSingleAttempt((_, _) => never.Task)),
            (b, quote.BindSingleAttempt((_, _) => throw new HttpRequestException())));
        Task<ProviderFallbackStep<string>> Step(CancellationToken ct) =>
            round.AdvanceAsync(f.Fallback, "quote1:" + f.Plan, new("x"), null,
                win => win.Identity, _ => "no", () => "none", ct);
        var empty = Assert.IsType<ProviderFallbackStep<string>.Complete>(await Step(default).WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("none", empty.Decision);
        using var stop = new CancellationTokenSource();
        var pending = Step(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task ResumeValidatesEveryEdgeAndSkipsPreviouslyRefusedAccounts()
    {
        using var fixture = new Accounts();
        const string plan = "route2:b/2,c/3,a/1:wire:key";
        var graph = fixture.Fallback.Describe(plan);
        Assert.Equal(graph.Reference, fixture.Fallback.Describe(plan.Replace("wire:key", "other")).Reference);
        Assert.NotEqual(graph.Reference, fixture.Fallback.Describe(fixture.Plan).Reference);
        fixture.Refuse();
        fixture.Refuse();
        var first = Assert.IsType<ProviderFallbackStep<ProviderDecision<RoutedReceipt<Receipt>,Refusal>>.Continue>(
            await fixture.Fallback.AdvanceAsync(plan, new("item"), null));
        var second = Assert.IsType<ProviderFallbackStep<ProviderDecision<RoutedReceipt<Receipt>,Refusal>>.Continue>(
            await fixture.Fallback.AdvanceAsync(plan, new("item"), first.Checkpoint));
        Assert.Equal(["b/GET", "a/GET"], fixture.Calls);

        using var replacement = new Accounts();
        Task Resume(string checkpoint, string identity = plan) =>
            replacement.Fallback.AdvanceAsync(identity, new("item"), checkpoint);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(second.Checkpoint, fixture.Plan));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(first.Checkpoint, plan.Replace("wire:key", "other")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(second.Checkpoint.Replace("offer/c/3", "offer/b/2")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resume("{"));
        Assert.Empty(replacement.Calls);
        using var changed = new Accounts("different");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            changed.Fallback.AdvanceAsync(plan, new("item"), first.Checkpoint));
        Assert.Empty(changed.Calls);
        replacement.Refuse();
        var end = Assert.IsType<ProviderFallbackStep<ProviderDecision<RoutedReceipt<Receipt>,Refusal>>.Complete>(
            await replacement.Fallback.AdvanceAsync(plan, new("item"), second.Checkpoint));
        Assert.IsType<ProviderDecision<RoutedReceipt<Receipt>,Refusal>.Rejected>(end.Decision);
        Assert.Equal(["a/GET"], replacement.Calls);
    }

    [Fact]
    public async Task LostAlternateReceiptReconstructsThePinnedWinnerWithoutResubmission()
    {
        using var fixture = new Accounts();
        fixture.Replies.Enqueue(() => new(HttpStatusCode.NotFound));
        fixture.Refuse();
        fixture.Replies.Enqueue(() => new(HttpStatusCode.NotFound));
        fixture.Replies.Enqueue(() => throw new HttpRequestException("reply lost"));
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Fallback.ExecuteAsync(fixture.Plan, new("x")));
        fixture.Refuse();
        fixture.Replies.Enqueue(() => new(HttpStatusCode.OK) { Content = JsonContent.Create(new Receipt("hold")) });
        var decision = await fixture.Fallback.ExecuteAsync(fixture.Plan, new("x"));
        var winner = Assert.IsType<ProviderDecision<RoutedReceipt<Receipt>,Refusal>.Accepted>(decision).Receipt;
        Assert.Equal(fixture.Providers.Select("a").Pin("wire:key"), winner.Identity);
        Assert.Equal(new Receipt("hold"), winner.Receipt);
        Assert.Equal(["b/GET", "b/POST", "a/GET", "a/POST", "b/GET", "a/GET"], fixture.Calls);
    }

    [Fact]
    public async Task UnknownOutcomesNeverAuthorizeAnotherAccount()
    {
        using var fixture = new Accounts();
        Task Execute() => fixture.Fallback.ExecuteAsync(fixture.Plan, new("item"));
        fixture.Replies.Enqueue(() => new(HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(Execute);
        fixture.Replies.Enqueue(() => new(HttpStatusCode.NotFound));
        fixture.Replies.Enqueue(() => throw new TaskCanceledException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Execute);
        fixture.Refuse("another");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(Execute);
        fixture.Refuse(code: "Unknown");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(Execute);
        fixture.Replies.Enqueue(() => new(HttpStatusCode.Conflict));
        await Assert.ThrowsAsync<HttpRequestException>(Execute);
        fixture.Replies.Enqueue(() => new(HttpStatusCode.OK) { Content = new StringContent("{") });
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(Execute);
        Assert.Equal(["b/GET", "b/GET", "b/POST", "b/GET", "b/GET", "b/GET", "b/GET"], fixture.Calls);
    }

    [Fact]
    public async Task OnlyFrozenEligibleAccountsCanBeExhausted()
    {
        using var fixture = new Accounts();
        fixture.Refuse();
        fixture.Refuse();
        var result = await fixture.Fallback.ExecuteAsync(fixture.Plan, new("item"));
        Assert.IsType<ProviderDecision<RoutedReceipt<Receipt>,Refusal>.Rejected>(result);
        fixture.Refuse();
        var legacy = fixture.Providers.Select("b").Pin("wire:key");
        await fixture.Fallback.ExecuteAsync(legacy, new("item"));
        Assert.Equal(["b/GET", "a/GET", "b/GET"], fixture.Calls);
        Assert.Throws<InvalidOperationException>(() => fixture.Providers.Selection([]).Choose([]).PinFallback("key"));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Fallback.ExecuteAsync("route2:a/1,a/1:key", new("item")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Fallback.ExecuteAsync("route2:b/gone,a/1:key", new("item")));
        Assert.Equal(3, fixture.Calls.Count);
    }

    [Fact]
    public void RejectFallbackWithoutRetainedDecisionLookup()
    {
        using var client = new HttpClient { BaseAddress = new("https://example.test") };
        var request = new Partner().Reserve.Failure<Decline>("empty").BindIdempotentPost(client,
            "reserve", "empty", HttpStatusCode.UnprocessableEntity, new Decline("NoStock"));
        var providers = new RequestProviders<Intent,ProviderDecision<Receipt,Decline>>(("a","one",request));
        Assert.Throws<ArgumentException>(() =>
            new RequestProviderFallback<Intent,Receipt,Decline>(providers, (_, _) => true));
    }

    [Fact]
    public void AdmissionRequiresOnePermittedAccountForEveryService()
    {
        using var client = new HttpClient(new Transport(_ => throw new InvalidOperationException("Unexpected I/O")))
            { BaseAddress = new("https://partner.test") };
        var binding = new Partner().Reserve.BindIdempotentJson(client, "reserve", "lookup");
        var providers = new RequestProviders<Intent,Receipt>(
            ("a", "1", binding), ("b", "2", binding), ("c", "3", binding), ("excluded", "4", binding));
        string[] services = ["x", "x"];
        var selection = providers.Selection([new("a", services), new("b", ["y"]), new("c", ["y"])]);
        services[0] = "y";

        Assert.Equal("a", selection.Choose([], "excluded").Destination!.Provider);
        Assert.Equal("a", selection.Choose(["x"], "c").Destination!.Provider);
        Assert.Equal("b", selection.Choose(["y", "y"], "a").Destination!.Provider);
        Assert.Equal("c", selection.Choose(["y"], "c").Destination!.Provider);
        Assert.Null(providers.Selection([]).Choose([]).Destination);
        var split = selection.Choose(["y", "x", "X", "x"], "b");
        Assert.Null(split.Destination);
        Assert.Equal<string>(["X", "y"], split.Candidates[0].Missing);
        Assert.Equal<string>(["X", "x"], split.Candidates[1].Missing);
        Assert.All(split.Candidates, candidate => Assert.False(candidate.Eligible));
    }

    [Fact]
    public void OfflineOffersPreserveCatalogPriorityEligibilityAndAccountIdentity()
    {
        using var client = new HttpClient(new Transport(_ => throw new InvalidOperationException("Unexpected I/O")))
            { BaseAddress = new("https://partner.test") };
        var binding = new Partner().Reserve.BindIdempotentJson(client, "reserve", "lookup");
        var providers = new RequestProviders<Intent, Receipt>(
            ("a", "one", binding), ("a", "two", binding), ("b", "three", binding));
        string[] services = ["x", "x"];
        RequestProviderOffer[] offers = [new("a", services, "one"), new("a", ["y"], "two"), new("b", ["x"], "three")];
        var bound = providers.Selection(offers);
        var offline = new RequestProviderSelection(offers);
        services[0] = "y";
        offers[0] = new("b", [], "three");
        foreach (string[] required in new string[][] { [], ["x"], ["y"], ["y", "x", "x"] })
        foreach (var preference in new[] { null, "a", "b", "unknown" })
        {
            var expected = bound.Choose(required, preference);
            var actual = offline.Choose(required, preference);
            Assert.Equal(expected.Destination, actual.Destination);
            Assert.Equal(expected.Candidates.Length, actual.Candidates.Length);
            foreach (var (left, right) in expected.Candidates.Zip(actual.Candidates))
            {
                Assert.Equal(left.Destination, right.Destination);
                Assert.Equal<string>(left.Missing, right.Missing);
            }
        }
        Assert.Equal("one", offline.Choose(["x"]).Destination!.Connection);
        Assert.Null(new RequestProviderSelection([]).Choose([]).Destination);
    }

    [Fact]
    public void OfflineOffersRequireExplicitDistinctValidAccounts()
    {
        Assert.Throws<ArgumentNullException>(() => new RequestProviderSelection(null!));
        Assert.Throws<ArgumentException>(() => new RequestProviderSelection([new("a", [])]));
        Assert.Throws<ArgumentException>(() => new RequestProviderSelection([new("a", [], "bad/key")]));
        Assert.Throws<ArgumentException>(() => new RequestProviderSelection([new("a", [" "], "one")]));
        Assert.Throws<ArgumentException>(() => new RequestProviderSelection([new("a", [], "one"), new("a", ["x"], "one")]));
    }

    [Fact]
    public async Task SelectionResolvesExactAccountsAndRecoveryIgnoresPolicyChanges()
    {
        using var oldAccount = new HttpClient(new Transport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/lookup/key", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new Receipt("old")) };
        })) { BaseAddress = new("https://old.test") };
        using var other = new HttpClient(new Transport(_ => throw new InvalidOperationException("Wrong account")))
            { BaseAddress = new("https://other.test") };
        var operation = new Partner().Reserve;
        var providers = new RequestProviders<Intent,Receipt>(
            ("a", "1", operation.BindIdempotentJson(other, "reserve", "lookup")),
            ("a", "2", operation.BindIdempotentJson(oldAccount, "reserve", "lookup")));
        Assert.Throws<ArgumentException>(() => providers.Selection([new("a", [])]));
        Assert.Throws<ArgumentException>(() => providers.Selection([new("unknown", [])]));
        Assert.Throws<ArgumentException>(() => providers.Selection([new("a", [], "1"), new("a", ["x"], "1")]));
        Assert.Throws<ArgumentException>(() => providers.Selection([new("a", [" "], "1")]));
        var policy = providers.Selection([new("a", [], "1"), new("a", ["x"], "2")]);
        Assert.Throws<ArgumentException>(() => policy.Choose([""]));
        Assert.Equal("1", policy.Choose([], "a").Destination!.Connection);
        var identity = policy.Choose(["x"], "a").Destination!.Pin("key");
        Assert.Null(providers.Selection([new("a", [], "1")]).Choose(["x"]).Destination);
        Assert.Equal(new Receipt("old"), await providers.ExecuteAsync(identity, new Intent("item")));
    }

    [Fact]
    public async Task OriginalInputProjectsBothNewAndReconciledResponsesWithoutSubmittingOnLookup()
    {
        int submits = 0;
        using var client = new HttpClient(new Transport(request =>
        {
            if (request.Method == HttpMethod.Get && submits == 0) return new(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Post) submits++;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "123" }) };
        })) { BaseAddress = new("https://partner.test") };
        var binding = new Partner().Reserve.BindIdempotentJson<Wire>(client, "reserve", "lookup",
            (input, wire) => new Receipt($"{input.Sku}/{wire.Id}"));
        var intent = new Intent("widget");
        await Assert.ThrowsAsync<NotSupportedException>(() => binding.LookupAsync("key"));
        Assert.False((await binding.LookupForInputAsync("key", intent)).Found);
        Assert.Equal(0, submits);
        var expected = new Receipt("widget/123");
        Assert.Equal(expected, await binding.ExecuteAsync("key", intent));
        Assert.Equal(expected, await binding.ExecuteAsync("key", intent));
        Assert.Equal(expected, (await binding.LookupForInputAsync("key", intent)).Result);
        Assert.Equal(1, submits);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task ProjectedLookupRejectsMissingWireOrMappedReceiptWithoutPosting(string json)
    {
        using var client = new HttpClient(new Transport(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            return new(HttpStatusCode.OK) { Content = new StringContent(json) };
        })) { BaseAddress = new("https://partner.test") };
        var binding = new Partner().Reserve.BindIdempotentJson<Wire>(client, "reserve", "lookup", (_, _) => null!);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => binding.ExecuteAsync("key", new("widget")));
    }

    public sealed record Wire(string Id);

    public sealed record Decline(string Code);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturnsDeclaredDeclineOnLookupOrSubmission(bool retained)
    {
        int submits = 0;
        using var client = new HttpClient(new Transport(r =>
        {
            if (r.Method == HttpMethod.Get && !retained) return new(HttpStatusCode.NotFound);
            if (r.Method == HttpMethod.Post) submits++;
            return new(HttpStatusCode.UnprocessableEntity) {Content = JsonContent.Create(new Decline("declined"))};
        })){BaseAddress=new("https://partner.test")};
        var binding = new Partner().Reserve.Failure<Decline>("declined")
            .BindIdempotentJson<Decline>(client,"reserve","lookup","declined",HttpStatusCode.UnprocessableEntity);
        var result = await binding.ExecuteAsync("key",new("widget"));
        Assert.Equal(new ProviderDecision<Receipt,Decline>.Rejected(new("declined")),result);
        Assert.Equal(retained ? 0 : 1,submits);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task SamePostRecoversAfterLostReply(HttpStatusCode status)
    {
        int attempts = 0;
        using var client = new HttpClient(new Transport(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("stable", Assert.Single(request.Headers.GetValues("Idempotency-Key")));
            if (++attempts == 1) throw new HttpRequestException("lost after commit");
            return status == HttpStatusCode.OK
                ? new(status) { Content = JsonContent.Create(new Receipt("original")) } : new(status);
        })) { BaseAddress = new("https://partner.test") };
        var binding = new Partner().Reserve.Failure<Decline>("empty")
            .BindIdempotentPost(client, "replacements", "empty", HttpStatusCode.UnprocessableEntity, new Decline("NoStock"));
        await Assert.ThrowsAsync<HttpRequestException>(() => binding.ExecuteAsync("stable", new("widget")));
        var decision = await binding.ExecuteAsync("stable", new("widget"));
        if (status == HttpStatusCode.OK)
            Assert.Equal(new Receipt("original"), Assert.IsType<ProviderDecision<Receipt,Decline>.Accepted>(decision).Receipt);
        else
            Assert.Equal(new Decline("NoStock"), Assert.IsType<ProviderDecision<Receipt,Decline>.Rejected>(decision).Reason);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task UnexpectedBodyCannotBecomeAStatusOnlyFailure()
    {
        using var client = new HttpClient(new Transport(_ => new(HttpStatusCode.UnprocessableEntity)
            { Content = new StringContent("unexpected") })) { BaseAddress = new("https://partner.test") };
        var binding = new Partner().Reserve.Failure<Decline>("empty")
            .BindIdempotentPost(client, "replace", "empty", HttpStatusCode.UnprocessableEntity, new Decline("NoStock"));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => binding.ExecuteAsync("key", new("widget")));
    }

    [Fact]
    public async Task RepeatableQueryRecomputesAfterLostReplyWithoutRequestingAnExternalReceipt()
    {
        var count = 0;
        using var client = new HttpClient(new Transport(r =>
        {
            Assert.Equal(HttpMethod.Post,r.Method);
            Assert.Equal("/predict",r.RequestUri!.AbsolutePath);
            if (++count==1) throw new HttpRequestException("reply lost");
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new Receipt("score-v3"))};
        })){BaseAddress=new("https://predict.test")};
        var request=new Partner().Reserve.BindRepeatableJsonQuery(client,"predict");
        var input=new Intent("immutable-v3-snapshot");
        await Assert.ThrowsAsync<HttpRequestException>(()=>request.ExecuteAsync(input));
        Assert.Equal(new Receipt("score-v3"),await request.ExecuteAsync(input));
        Assert.Equal(2,count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task RepeatableQueryOnlyReturnsACompletedProviderResult(HttpStatusCode status)
    {
        using var client=new HttpClient(new Transport(_=>new(status))){BaseAddress=new("https://predict.test")};
        var request=new Partner().Reserve.BindRepeatableJsonQuery(client,"predict");
        Assert.Equal(status,(await Assert.ThrowsAsync<HttpRequestException>(()=>request.ExecuteAsync(new("v3")))).StatusCode);
    }

    [Fact]
    public void RejectsAnUnknownFailureOrAnAmbiguousLookupStatusAtBinding()
    {
        using var client=new HttpClient(){BaseAddress=new("https://partner.test")};
        var request = new Partner().Reserve.Failure<Decline>("declined");
        Assert.Throws<ArgumentException>(() => request.BindIdempotentJson<Receipt>(client,"reserve","lookup","declined", HttpStatusCode.UnprocessableEntity));
        Assert.Throws<ArgumentException>(() => request.BindIdempotentJson<Decline>(client,"reserve","lookup","unknown", HttpStatusCode.UnprocessableEntity));
        Assert.Throws<ArgumentException>(() => request.BindIdempotentJson<Decline>(client,"reserve","lookup","declined", HttpStatusCode.NotFound));
        Assert.Throws<ArgumentException>(() => request.BindIdempotentJson<Decline>(client,"reserve","lookup","declined", HttpStatusCode.ServiceUnavailable));
    }

    [Fact]
    public async Task AnUnreadableTerminalReplyCannotBecomeADecline()
    {
        using var client = new HttpClient(new Transport(_ => new(HttpStatusCode.UnprocessableEntity)
            { Content = new StringContent("null") })){BaseAddress=new("https://partner.test")};
        var binding = new Partner().Reserve.Failure<Decline>("declined")
            .BindIdempotentJson<Decline>(client,"reserve","lookup","declined",HttpStatusCode.UnprocessableEntity);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(()=>binding.ExecuteAsync("key",new("widget")));
    }

    [Fact]
    public async Task ANewBindingRecoversTheOriginalCommitByItsEscapedKey()
    {
        var committed = false;
        var posts = 0;
        using var client = new HttpClient(new Transport(r =>
        {
            if(r.Method == HttpMethod.Get)
            {
                Assert.Equal("/by-key/one%2Ftwo",r.RequestUri!.AbsolutePath);
                return committed ? new(HttpStatusCode.OK){Content=JsonContent.Create(new Receipt("original"))}
                    : new(HttpStatusCode.NotFound);
            }
            Assert.Equal("/reserve",r.RequestUri!.AbsolutePath);
            Assert.Equal("one/two",Assert.Single(r.Headers.GetValues("Idempotency-Key")));
            posts++;
            committed=true;
            throw new HttpRequestException("connection closed after provider commit");
        })){BaseAddress=new("https://partner.test")};
        var first = new Partner().Reserve.BindIdempotentJson(client,"reserve","by-key");
        await Assert.ThrowsAsync<HttpRequestException>(()=>first.ExecuteAsync("one/two",new("widget")));
        var restarted = new Partner().Reserve.BindIdempotentJson(client,"reserve","by-key");
        Assert.Equal(new Receipt("original"),await restarted.ExecuteAsync("one/two",new("widget")));
        Assert.Equal(1,posts);
        Assert.Equal(first.Definition,restarted.Definition);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Accepted)]
    public async Task UnknownLookupOutcomeCannotStartAnotherRequest(HttpStatusCode status)
    {
        using var client=new HttpClient(new Transport(r=>{
            Assert.Equal(HttpMethod.Get,r.Method);
            return new(status);
        })){BaseAddress=new("https://partner.test")};
        var request=new Partner().Reserve.BindIdempotentJson(client,"reserve","by-key");
        var error=await Assert.ThrowsAsync<HttpRequestException>(()=>request.ExecuteAsync("stable",new("x")));
        Assert.Equal(status,error.StatusCode);
    }

    [Fact]
    public void MissingRecoveryPolicyFailsBeforeTheFirstRequest()
    {
        using var client=new HttpClient(){BaseAddress=new("https://partner.test")};
        Assert.Throws<InvalidOperationException>(()=>new Partner(false).Reserve.BindIdempotentJson(client,"reserve","lookup"));
    }
}
