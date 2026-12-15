extern alias analyzers;

using analyzers::Cohesive.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Cohesive.Tests.Analyzers;

public sealed class RequestEffectUsageTests
{
    [Fact]
    public async Task OnlyImplicitDiscardsOfTheSdkDeclarationWarn()
    {
        const string source = """
            using Cohesive.Integrations.Authoring;
            using Cohesive.Model;
            using Cohesive.Transitions.Authoring;
            using Cohesive.Transitions.Model;
            public sealed record Job(string Id);
            public class Fixture
            {
                void RequestEffect() { }
                void Configure(DomainEntity<Job> jobs, RequestHandle<Job,Job> api, Transition<Job,Job,bool> record)
                {
                    jobs.RequestEffect(api, j => j.Id, j => j, record, j => j.Id, r => r.Id);
                    EntityEffects.RequestEffect(jobs, api, j => j.Id, j => j, record, j => j.Id, r => r.Id);
                    _ = jobs.RequestEffect(api, j => j.Id, j => j, record, j => j.Id, r => r.Id);
                    var used = jobs.RequestEffect(api, j => j.Id, j => j, record, j => j.Id, r => r.Id);
                    _ = used.Definition;
                    RequestEffect();
                }
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Studio", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));
        var diagnostics = await compilation.WithAnalyzers([new RequestEffectUsageAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        Assert.All(diagnostics, d => Assert.Equal("COHINT001", d.Id));
        Assert.Equal([10, 11], diagnostics.Select(d => d.Location.GetLineSpan().StartLinePosition.Line).Order());
    }
}
