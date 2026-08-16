using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Jab.ViewModelFactory;

/// <summary>
/// Shared helpers for reading Jab lifetime registrations from a provider/module type.
/// </summary>
internal static class JabRegistrationHelper
{
    private const string ImportAttributePrefix = "global::Jab.ImportAttribute";

    /// <summary>
    /// A single lifetime registration on a Jab provider.
    /// </summary>
    internal readonly struct Registration
    {
        public Registration(INamedTypeSymbol type, string? factoryName, string? lifetime, Location? attributeLocation)
        {
            Type = type;
            FactoryName = factoryName;
            Lifetime = lifetime;
            AttributeLocation = attributeLocation;
        }

        public Location? AttributeLocation { get; }

        public string? FactoryName { get; }

        public bool HasFactory => FactoryName is not null;

        /// <summary>Transient, Scoped, or Singleton; null if unknown.</summary>
        public string? Lifetime { get; }

        public INamedTypeSymbol Type { get; }
    }

    /// <summary>
    /// Extracts lifetime registrations declared directly on <paramref name="provider" />
    /// (does not follow <c>[Import]</c>).
    /// </summary>
    public static ImmutableArray<Registration> ExtractRegistrations(INamedTypeSymbol provider)
        => ExtractLocalRegistrations(provider);

    /// <summary>
    /// Registrations visible to <paramref name="provider" />: own lifetime attributes plus
    /// transitive modules from <c>[Import]</c> / <c>[Import&lt;T&gt;]</c>.
    /// </summary>
    /// <remarks>
    /// Matches Jab composition. For VMF emission, prefer <see cref="ExtractRegistrations"/> (local only):
    /// Jab resolves <c>Factory = nameof</c> on the declaring module type, so factories emit there.
    /// </remarks>
    public static ImmutableArray<Registration> ExtractVisibleRegistrations(INamedTypeSymbol provider)
    {
        var list = new List<Registration>();
        var seenTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var visitedModules = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        CollectVisible(provider, list, seenTypes, visitedModules);
        return [..list];
    }

    /// <summary>
    /// Metadata names (C# error format) of types visible via own attrs + imports.
    /// </summary>
    public static ImmutableArray<string> GetVisibleRegisteredTypeNames(INamedTypeSymbol provider)
    {
        var names = new HashSet<string>(System.StringComparer.Ordinal);
        foreach (var reg in ExtractVisibleRegistrations(provider))
            names.Add(reg.Type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
        return [..names];
    }

    /// <summary>
    /// Returns true when <paramref name="type" /> is visible on <paramref name="provider" />
    /// (own registration or imported module).
    /// </summary>
    public static bool RegistersType(INamedTypeSymbol provider, INamedTypeSymbol type)
        => ExtractVisibleRegistrations(provider).Any(r => SymbolEqualityComparer.Default.Equals(r.Type, type));

    private static void CollectVisible(INamedTypeSymbol module, List<Registration> list, HashSet<INamedTypeSymbol> seenTypes,
                                       HashSet<INamedTypeSymbol> visitedModules)
    {
        if (!visitedModules.Add(module))
            return;

        foreach (var reg in ExtractLocalRegistrations(module))
        {
            if (seenTypes.Add(reg.Type))
                list.Add(reg);
        }

        foreach (var imported in GetImportedModules(module))
            CollectVisible(imported, list, seenTypes, visitedModules);
    }

    private static ImmutableArray<Registration> ExtractLocalRegistrations(INamedTypeSymbol provider)
    {
        var list = new List<Registration>();

        foreach (var attr in provider.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null)
                continue;

            var fullName = attrClass.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!TryGetLifetime(fullName, out var lifetime))
                continue;

            INamedTypeSymbol? registeredType = null;
            if (attrClass.TypeArguments.Length == 1)
                registeredType = attrClass.TypeArguments[0] as INamedTypeSymbol;
            else if (attrClass.TypeArguments.Length == 2)
                registeredType = attrClass.TypeArguments[1] as INamedTypeSymbol;
            else if (attr.ConstructorArguments.Length > 0)
            {
                var typeArguments = attr.ConstructorArguments.Where(a => a.Kind == TypedConstantKind.Type)
                                        .Select(a => a.Value).OfType<INamedTypeSymbol>().ToArray();
                if (typeArguments.Length > 0)
                    registeredType = typeArguments[typeArguments.Length - 1];
            }

            if (registeredType is null)
                continue;

            var factoryName = attr.NamedArguments.FirstOrDefault(kv => kv.Key == "Factory").Value.Value as string;
            var location = attr.ApplicationSyntaxReference?.GetSyntax()?.GetLocation();
            list.Add(new Registration(registeredType, factoryName, lifetime, location));
        }

        return [..list];
    }

    /// <summary>
    /// Modules referenced by <c>[Import(typeof(T))]</c> or <c>[Import&lt;T&gt;]</c>.
    /// </summary>
    public static ImmutableArray<INamedTypeSymbol> GetImportedModules(INamedTypeSymbol provider)
    {
        var modules = new List<INamedTypeSymbol>();

        foreach (var attr in provider.GetAttributes())
        {
            var attrClass = attr.AttributeClass;
            if (attrClass is null)
                continue;

            var fullName = attrClass.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (!fullName.StartsWith(ImportAttributePrefix, System.StringComparison.Ordinal))
                continue;

            INamedTypeSymbol? moduleType = null;

            // [Import<TModule>]
            if (attrClass.TypeArguments.Length == 1)
                moduleType = attrClass.TypeArguments[0] as INamedTypeSymbol;
            // [Import(typeof(TModule))]
            else if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Kind == TypedConstantKind.Type)
                moduleType = attr.ConstructorArguments[0].Value as INamedTypeSymbol;

            if (moduleType is not null)
                modules.Add(moduleType);
        }

        return [..modules];
    }

    private static bool TryGetLifetime(string fullName, out string? lifetime)
    {
        // Match both Jab's TService naming and simplified stubs (T / T, TImpl)
        if (fullName.StartsWith("global::Jab.TransientAttribute", System.StringComparison.Ordinal))
        {
            lifetime = "Transient";
            return true;
        }

        if (fullName.StartsWith("global::Jab.ScopedAttribute", System.StringComparison.Ordinal))
        {
            lifetime = "Scoped";
            return true;
        }

        if (fullName.StartsWith("global::Jab.SingletonAttribute", System.StringComparison.Ordinal))
        {
            lifetime = "Singleton";
            return true;
        }

        lifetime = null;
        return false;
    }
}
