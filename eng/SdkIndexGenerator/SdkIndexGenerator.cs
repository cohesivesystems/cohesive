using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cohesive.Development;

/// <summary>Capture public SDK declarations from compiler references without loading user assemblies.</summary>
[Generator]
public sealed class SdkIndexGenerator : IIncrementalGenerator
{
    static readonly SymbolDisplayFormat Signature = new(
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier
            | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypes,
        memberOptions: SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeModifiers | SymbolDisplayMemberOptions.IncludeConstantValue,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeTypeConstraints,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName
            | SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeParamsRefOut
            | SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor);

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        context.RegisterSourceOutput(context.CompilationProvider, static (output, compilation) =>
        {
            var rows = compilation.SourceModule.ReferencedAssemblySymbols
                .Where(assembly => assembly.Name == "Cohesive" || assembly.Name.StartsWith("Cohesive.", StringComparison.Ordinal))
                .SelectMany(assembly => Declarations(assembly.GlobalNamespace, output.CancellationToken))
                .OrderBy(row => row, StringComparer.Ordinal);
            // Emit compact data, avoiding a generated method or initializer per SDK member.
            var text = SymbolDisplay.FormatLiteral(string.Join("\n", rows), quote: true);
            output.AddSource("SdkDeclarations.g.cs",
                "namespace Cohesive.Adapters.Mcp.Development; internal static class SdkDeclarations { internal const string Data = " + text + "; }");
        });
    }

    static IEnumerable<string> Declarations(INamespaceOrTypeSymbol scope, CancellationToken token)
    {
        foreach (var symbol in scope.GetMembers())
        {
            token.ThrowIfCancellationRequested();
            if (symbol is INamespaceSymbol ns)
            {
                foreach (var row in Declarations(ns, token)) yield return row;
                continue;
            }
            if (symbol.DeclaredAccessibility != Accessibility.Public || !symbol.CanBeReferencedByName) continue;
            if (symbol is INamedTypeSymbol type)
            {
                foreach (var row in Declarations(type, token)) yield return row;
                continue;
            }
            if (symbol is not (IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IFieldSymbol)) continue;
            if (symbol.ContainingType.IsRecord && symbol.Name is "Equals" or "GetHashCode" or "ToString" or "Deconstruct") continue;
            var owner = symbol.ContainingType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            yield return owner + "\t" + symbol.Name + "\t" + symbol.ToDisplayString(Signature);
        }
    }
}
