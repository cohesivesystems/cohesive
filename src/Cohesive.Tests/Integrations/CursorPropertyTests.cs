using System.Text.Json.Serialization;
using Cohesive.Contracts;
using Cohesive.Execution;
using Cohesive.Integrations;
using Cohesive.Integrations.Authoring;
using Cohesive.Model.Serialization;
using Cohesive.Relations.IR;

namespace Cohesive.Tests.Integrations;

public sealed partial class IntegrationModelTests
{
    public sealed record CursorSelection(string Site, [property: JsonPropertyName("after_token")] string? After);

    sealed class CursorModel : IntegrationModel<CursorSelection>
    {
        public IngestionHandle<CursorSelection> Pages { get; }
        public PropertyHandle<CursorSelection> Coverage { get; }

        public CursorModel(string format = "feed/v1") : base("test/feed", "1")
        {
            var recovery = Recovery("safe").StableRequestIdentity().ReconcileAmbiguousOutcomes()
                .ReusePriorDisposition().RetainEvidenceFor(TimeSpan.FromDays(1));
            var acquire = Request<CursorSelection>("read").Result<string>("prepared").Recovery(recovery);
            var publish = Request<string>("publish").Result<string>("committed").Recovery(recovery);
            var settle = Request<string>("settle").Result<string>("done").Recovery(recovery);
            Coverage = Property("coverage").Kind(ContractPropertyKinds.DataIntegrity).Invariant()
                .Predicate(new PredicateSource()).Assume(new PredicateSource())
                .Subject(s => s.Site).KeyDomain("site/page").Boundary(publish).Cursor(s => s.After, format);
            Pages = Ingestion("pages").Acquire(acquire).Publish(publish).Settle(settle).Requires(Coverage);
        }

        public IntegrationCompilation Bind(string? token) => Pages.For(new("one", token))
            .Use(Pages.Provider("partner", "get", "HTTPS").Provides(Coverage))
            .WithAccount("account").ForConsumer(new("flow", "source", "sink", "one")).Compile();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  b+&/=漢?  ")]
    public void CursorIsAnExactPageSelectionAcrossAReopenedBinding(string? token)
    {
        var model = new CursorModel();
        var compiled = model.Bind(token);
        Valid(compiled);
        Assert.Equal(Json(compiled), Json(new CursorModel().Bind(token)));
        var documents = Json(compiled).Select(d => ExecutionDefinitionJsonSerializer.Deserialize(d)).ToArray();
        Assert.True(ExecutionDefinitionDocumentCatalog.TryCreate(documents, out var catalog).IsValid);
        Assert.True(InteractionContractCatalog.TryCreate(documents.Where(d => d.Kind == InteractionContractDocuments.Kind), out var requests).IsValid);
        Assert.True(IngestionProviderBindingDocuments.Inspect(compiled.Binding!, catalog!, requests!, out var binding).IsValid);
        var property = Assert.Single(binding!.Properties);
        Assert.Equal(property.Use.Property, Assert.Single(binding.ProviderProperties).Use.Property);
        Assert.Equal("one", Assert.Single(property.Definition.Scope.Subjects));
        Assert.Equal("source cursor", property.Definition.Scope.TimeBasis);
        Assert.True(catalog!.TryResolve(property.Definition.Scope.Interval, out var context));
        Assert.Equal(new IntegrationCursorPage("feed/v1", token), context!.GetDefinition<IntegrationCursorPage>());
        Assert.NotEqual(compiled.Binding!.Reference, model.Bind("different").Binding!.Reference);
        Assert.NotEqual(compiled.Binding.Reference, new CursorModel("feed/v2").Bind(token).Binding!.Reference);
        Assert.Throws<InvalidOperationException>(() => model.Coverage.Cursor(s => s.After, "x"));
    }

    [Fact]
    public void CursorAndCalendarAreExclusive()
    {
        Assert.Throws<ArgumentException>(() => new CursorModel(" "));
        var model = new CursorModel();
        Assert.Throws<InvalidOperationException>(() => model.Coverage.Cursor(s => s.After, "other"));
        Assert.Throws<InvalidOperationException>(() => model.Coverage.Interval(s => DateOnly.MinValue,
            s => DateOnly.MaxValue, TemporalBoundaryInclusion.Exclusive));
        Assert.Throws<InvalidOperationException>(() => new TestModel().Coverage.Cursor(s => s.Identity.Symbol, "format"));
    }

    [Fact]
    public void CursorSelectionUsesTheLedgerByteLimitAndRedactsInvalidTokens()
    {
        Valid(new CursorModel().Bind(new string('é', 8192)));
        foreach (var token in new[] { "", "private" + new string('é', 8192) })
        {
            var invalid = new CursorModel().Bind(token);
            Assert.False(invalid.IsSuccessful);
            var error = Assert.Single(invalid.Validation.Diagnostics);
            Assert.Contains("cursor", error.Message);
            Assert.DoesNotContain("private", error.Message);
        }
    }
}
