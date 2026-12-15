using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Cohesive.Transitions.Authoring;

/// <summary>Projects staged discovery into the participating model's public, privately set auto-properties.</summary>
internal static class DiscoveredHandleProperties
{
    [RequiresUnreferencedCode("Preserve the domain's entity handle properties and private setters.")]
    [RequiresDynamicCode("Handle selection closes the typed discovery method for each declared entity type.")]
    internal static void Initialize(DomainModel model, DomainDiscovery catalog, DiscoveredDomainEntities staged)
    {
        var properties = model.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DomainEntity<>))
            .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
        var included = catalog.IncludedDeclarations.Select(pair => pair.Key).ToHashSet();
        var values = new object[properties.Length];
        var select = typeof(DiscoveredDomainEntities).GetMethod(nameof(DiscoveredDomainEntities.Entity))!;
        for (var i = 0; i < properties.Length; i++)
        {
            var property = properties[i];
            if (property.GetIndexParameters().Length != 0 || property.GetMethod?.IsDefined(typeof(CompilerGeneratedAttribute)) != true ||
                property.SetMethod is not { IsPrivate: true } setter || !setter.IsDefined(typeof(CompilerGeneratedAttribute)))
                throw new ArgumentException($"Handle '{property.Name}' must be an auto-property with a private setter.");
            var type = property.PropertyType.GenericTypeArguments[0];
            if (!included.Remove(type))
                throw new ArgumentException($"Handle '{property.Name}' has a duplicate or undiscovered entity type '{type}'.");
            if (property.GetValue(model) is not null)
                throw new InvalidOperationException($"Handle '{property.Name}' was already initialized.");
            values[i] = select.MakeGenericMethod(type).Invoke(staged, null)!;
        }
        if (included.Count != 0)
            throw new ArgumentException($"Missing entity handle properties for {string.Join(", ", included.OrderBy(t => t.FullName))}.");
        // All lookups and ownership checks succeed before a compiler-synthesized setter is invoked.
        for (var i = 0; i < properties.Length; i++) properties[i].SetValue(model, values[i]);
    }
}
