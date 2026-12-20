using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Cohesive.Analyzers;

/// <summary>Detects discarded request effect declarations that cannot initiate delivery.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RequestEffectUsageAnalyzer : DiagnosticAnalyzer
{
    static readonly DiagnosticDescriptor Discarded = new(
        "COHINT001", "Use the request effect handle",
        "RequestEffect alone schedules nothing. Keep its handle for delivery or inspection, or explicitly discard it with '_ ='",
        "Cohesive.Integrations", DiagnosticSeverity.Warning, isEnabledByDefault: true,
        helpLinkUri: "https://github.com/cohesivesystems/cohesive/blob/main/src/Cohesive.Analyzers/docs/COHINT001.md");

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Discarded];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var owner = start.Compilation.GetTypeByMetadataName("Cohesive.Integrations.Authoring.EntityEffects");
            if (owner?.ContainingAssembly.Name != "Cohesive.Integrations") return;
            start.RegisterOperationAction(c =>
            {
                if (c.Operation is IExpressionStatementOperation { Operation: IInvocationOperation call } &&
                    call.TargetMethod.Name == "RequestEffect" &&
                    SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, owner))
                    c.ReportDiagnostic(Diagnostic.Create(Discarded, call.Syntax.GetLocation()));
            }, OperationKind.ExpressionStatement);
        });
    }
}
