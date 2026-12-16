using System.Net;
using System.Net.Http.Json;
using Cohesive.Integrations.Authoring;
using Decision = Cohesive.Integrations.Authoring.ProviderDecision<ExportReceipt, RenderError>;

#region BindIdempotentJson
using var client = new HttpClient(new Renderer()) { BaseAddress = new("https://render.example/") };
var render = new Studio().Render.BindIdempotentJson<RenderError>(
    client, "exports", "exports/by-key", "unsupported", HttpStatusCode.UnprocessableEntity);
#endregion BindIdempotentJson

#region ExecuteAsync
// In production, durably bind the key to immutable input before calling the provider.
var input = new Render("poster", "tiff");
foreach (var attempt in new[] { 1, 2 })
{
    var decision = await render.ExecuteAsync("export-42", input);
    Console.WriteLine(decision switch
    {
        Decision.Accepted { Receipt.Url: { Length: > 0 } url } => url,
        Decision.Rejected { Reason.Code: "format" } => "Unsupported format",
        _ => throw new InvalidDataException("Unrecognized provider decision")
    });
}
#endregion ExecuteAsync

public sealed record Render(string Asset, string Format);
public sealed record ExportReceipt(string Url);
public sealed record RenderError(string Code);

#region Request
sealed class Studio : IntegrationModel<Render>
{
    public RequestHandle<Render, ExportReceipt> Render { get; }

    public Studio() : base("studio", "1")
    {
        Render = Request<Render>("render").Result<ExportReceipt>("exported")
            .Failure<RenderError>("unsupported")
            .Recovery(Recovery("keyed").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1)));
    }
}
#endregion Request

// Offline demo of a provider that retains a terminal rejection for the original key.
sealed class Renderer : HttpMessageHandler
{
    bool submitted;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method == HttpMethod.Post)
        {
            if (submitted || request.Headers.GetValues("Idempotency-Key").Single() != "export-42")
                throw new InvalidOperationException("Unexpected submission");
            submitted = true;
        }
        else if (request.RequestUri!.AbsolutePath != "/exports/by-key/export-42")
            throw new InvalidOperationException("Unexpected lookup");
        return Task.FromResult(submitted
            ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new RenderError("format")) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
