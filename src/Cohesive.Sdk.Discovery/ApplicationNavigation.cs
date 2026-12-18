using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cohesive.Sdk.Discovery;

internal sealed record ApplicationBinding(string At, string Kind, string Symbol, string[] Dependencies, string Excerpt = "");
internal sealed record ApplicationPage(string Snapshot, string Scope, ApplicationBinding[] Items, int? NextOffset);

internal static class ApplicationNavigation
{
    // The host publishes a flat set of reviewed sources. Never accept a path from the caller.
    internal static string Folder => Path.Combine(AppContext.BaseDirectory, "application-source");
    internal static bool Enabled => Directory.Exists(Folder);

    internal static ApplicationPage Read(string? query = null, int offset = 0)
    {
        var source = new Dictionary<string, string>();
        var remaining = 1_048_576;
        foreach (var file in new DirectoryInfo(Folder).EnumerateFiles("*.cs"))
        {
            if (source.Count == 64 || file.LinkTarget != null || file.Length > remaining)
                throw new InvalidDataException("Use up to 64 regular C# files and 1 MiB of source.");
            remaining -= (int)file.Length;
            source.Add(file.Name, File.ReadAllText(file.FullName));
        }
        return Inspect(source, query, offset);
    }

    internal static ApplicationPage Inspect(Dictionary<string, string> source, string? query = null, int offset = 0)
    {
        if (source.Count == 0 || query?.Length > 120 || offset < 0)
            throw new ArgumentException("Provide C# source, a query up to 120 characters and a nonnegative offset.");
        var files = source.OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        var trees = files.Select(x => CSharpSyntaxTree.ParseText(x.Value, path: x.Key)).ToArray();
        if (trees.Any(t => t.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)))
            throw new InvalidDataException("Fix C# syntax errors before publishing the source index.");
        var compilation = CSharpCompilation.Create("Navigation", trees,
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var rows = new List<ApplicationBinding>();
        foreach (var tree in trees)
            Collect(compilation.GetSemanticModel(tree), rows);
        var phrase = query?.Trim() ?? "";
        var terms = phrase.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        // Preserve literal paths. An unknown route must not match on its verb alone.
        var ranked = rows.Select(row => (Row: row, Score: Score(row, phrase, terms)))
            .Where(pair => pair.Score > 0).OrderByDescending(pair => pair.Score)
            .Select(pair => pair.Row).ToArray();
        var matches = ranked.Length == 0 && SyntaxFacts.IsValidIdentifier(phrase)
            ? Declarations(trees, phrase).ToArray() : ranked;
        var lines = trees.ToDictionary(tree => tree.FilePath, tree => tree.GetText().Lines);
        var size = terms.Length > 1 && !phrase.Contains('/') ? 6 : 24;
        var page = matches.Skip(offset).Take(size).Select(row =>
        {
            var split = row.At.LastIndexOf(':');
            var line = lines[row.At[..split]][int.Parse(row.At[(split + 1)..]) - 1].ToString().Trim();
            var length = Math.Min(159, line.Length);
            if (length > 0 && char.IsHighSurrogate(line[length - 1])) length--;
            return row with { Excerpt = line.Length <= 160 ? line : line[..length] + "…" };
        }).ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(files)));
        var result = new ApplicationPage(digest,
            "Host source snapshot, file:line. Conventional C# call sites and local symbols only. Dynamic routes, external bindings and runtime behavior may be missing.",
            page, offset < matches.Length - page.Length ? offset + page.Length : null);
        if (JsonSerializer.SerializeToUtf8Bytes(result).Length > 32768)
            throw new InvalidDataException("Narrow the navigation query.");
        return result;
    }

    static int Score(ApplicationBinding row, string phrase, string[] terms)
    {
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (phrase.Length == 0) return 1;
        if (row.Symbol.Equals(phrase, comparison)) return 1000;
        var fields = new[] { row.Symbol, row.Kind, row.At }.Concat(row.Dependencies).ToArray();
        if (fields.Any(value => value.Contains(phrase, comparison))) return 900;
        if (terms.Length < 2 || phrase.Contains('/')) return 0;
        // An explicit kind names the requested entity. Break ties with direct symbol hits.
        var hits = 0;
        var direct = 0;
        foreach (var term in terms)
        {
            if (!fields.Any(value => value.Contains(term, comparison))) continue;
            hits++;
            if (row.Symbol.Contains(term, comparison)) direct++;
        }
        var kind = terms.Contains(row.Kind, StringComparer.OrdinalIgnoreCase) ? 2 : 0;
        return (hits + kind) * 10 + Math.Min(9, direct);
    }

    static IEnumerable<ApplicationBinding> Declarations(SyntaxTree[] trees, string name)
    {
        foreach (var node in trees.SelectMany(tree => tree.GetRoot().DescendantNodes()))
        {
            if (node is MethodDeclarationSyntax method &&
                method.Identifier.ValueText.Equals(name, StringComparison.OrdinalIgnoreCase))
                yield return new(At(method), "method", method.Identifier.ValueText, []);
            if (node is PropertyDeclarationSyntax property &&
                property.Type.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
                    .Any(type => type.Identifier.ValueText.Equals(name, StringComparison.OrdinalIgnoreCase)))
                yield return new(At(property), "property", property.Identifier.ValueText, [property.Type.ToString()]);
        }
    }

    static string At(SyntaxNode node) => $"{node.SyntaxTree.FilePath}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";

    static string Reference(SemanticModel model, ExpressionSyntax expression)
    {
        var symbol = model.GetSymbolInfo(expression).Symbol;
        if (symbol?.DeclaringSyntaxReferences is [var declaration])
            return $"{symbol.Name}@{At(declaration.GetSyntax())}";
        return expression switch
        {
            SimpleNameSyntax name => name.Identifier.ValueText,
            MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
            _ => At(expression)
        };
    }

    static void Collect(SemanticModel model, List<ApplicationBinding> rows)
    {
        var root = model.SyntaxTree.GetRoot();
        foreach (var property in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
        {
            if (property.Type.DescendantNodesAndSelf().OfType<GenericNameSyntax>().Any(n => n.Identifier.ValueText == "RelationQuery"))
                rows.Add(new(At(property), "relation", property.Identifier.ValueText,
                    property.Initializer?.Value is InvocationExpressionSyntax build ? [Reference(model, build.Expression)] : []));
        }
        var calls = root.DescendantNodes().OfType<InvocationExpressionSyntax>().ToArray();
        foreach (var call in calls)
        {
            if (call.Expression is not MemberAccessExpressionSyntax member) continue;
            var name = member.Name.Identifier.ValueText;
            var args = call.ArgumentList.Arguments;
            var owner = call.Ancestors().OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();
            var context = owner == null ? "startup" : model.GetDeclaredSymbol(owner)?.ContainingType.Name ?? "method";
            string[] types = member.Name is GenericNameSyntax generic
                ? generic.TypeArgumentList.Arguments.Select(t => t.ToString()).ToArray() : [];
            switch (name)
            {
                case "MapGet" or "MapPut" or "MapPost" or "MapDelete" or "MapPatch" when args.Count >= 2:
                    var handler = args.Last().Expression;
                    var target = handler is LambdaExpressionSyntax lambda ? lambda.Body : handler;
                    var link = target switch
                    {
                        InvocationExpressionSyntax invoke => Reference(model, invoke.Expression),
                        SimpleNameSyntax id => Reference(model, id),
                        _ => $"handler@{At(handler)}"
                    };
                    foreach (var route in Routes(model, calls, args[0].Expression))
                        rows.Add(new(At(call), "route", name[3..].ToUpperInvariant() + " " + route, [link]));
                    break;
                case "DefinePerInput" when args.Count >= 2:
                    var key = args[0].Expression.DescendantNodesAndSelf().OfType<LiteralExpressionSyntax>()
                        .FirstOrDefault(n => n.IsKind(SyntaxKind.StringLiteralExpression));
                    rows.Add(new(At(member.Name), "publication", key?.Token.ValueText ?? context,
                        [context, Reference(model, args[1].Expression)]));
                    break;
                case "WatchMapped" or "WatchMappedThrough" or "PrepareIndex" or "PublishOnDemand" or "ObservePublication":
                    rows.Add(new(At(member.Name), "binding", context + "." + name,
                        [.. types, .. args.Where(a => a.Expression is IdentifierNameSyntax).Select(a => Reference(model, a.Expression))]));
                    break;
                case "AddHostedService" or "AddSingleton":
                    var services = args.SelectMany(a => a.DescendantNodes().OfType<GenericNameSyntax>())
                        .Where(n => n.Identifier.ValueText == "GetRequiredService")
                        .SelectMany(n => n.TypeArgumentList.Arguments).Select(t => t.ToString());
                    rows.Add(new(At(member.Name), "host", name, [.. types, .. services]));
                    break;
            }
        }
    }

    static IEnumerable<string> Routes(SemanticModel model, InvocationExpressionSyntax[] calls, ExpressionSyntax expression)
    {
        if (model.GetConstantValue(expression).Value is string route)
        {
            yield return route;
            yield break;
        }
        // Follow only the exact local function parameter, never another method with the same spelling.
        if (model.GetSymbolInfo(expression).Symbol is not IParameterSymbol parameter ||
            parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.LocalFunction } method)
            yield break;
        foreach (var invocation in calls)
        {
            if (invocation.Expression is not IdentifierNameSyntax id || id.Identifier.ValueText != method.Name ||
                !SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(invocation).Symbol, method)) continue;
            var args = invocation.ArgumentList.Arguments;
            var argument = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parameter.Name);
            if (argument == null && parameter.Ordinal < args.Count && args[parameter.Ordinal].NameColon == null)
                argument = args[parameter.Ordinal];
            if (argument != null && model.GetConstantValue(argument.Expression).Value is string path)
                yield return path;
        }
    }
}
