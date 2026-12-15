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
