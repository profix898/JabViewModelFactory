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
    /// <summary>
    /// A single lifetime registration on a Jab provider.
    /// </summary>
    internal readonly struct Registration
    {
        public Registration(INamedTypeSymbol type, bool hasFactory, string? lifetime, Location? attributeLocation)
        {
            Type = type;
            HasFactory = hasFactory;
            Lifetime = lifetime;
            AttributeLocation = attributeLocation;
        }

        public Location? AttributeLocation { get; }

        public bool HasFactory { get; }

        /// <summary>Transient, Scoped, or Singleton; null if unknown.</summary>
        public string? Lifetime { get; }

        public INamedTypeSymbol Type { get; }
    }

    /// <summary>
    /// Extracts lifetime registrations from a Jab <c>[ServiceProvider]</c> / module type.
    /// </summary>
    public static ImmutableArray<Registration> ExtractRegistrations(INamedTypeSymbol provider)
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
            else if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Kind == TypedConstantKind.Type)
                registeredType = attr.ConstructorArguments[0].Value as INamedTypeSymbol;

            if (registeredType is null)
                continue;

            var hasFactory = attr.NamedArguments.Any(kv => kv.Key == "Factory");
            var location = attr.ApplicationSyntaxReference?.GetSyntax()?.GetLocation();
            list.Add(new Registration(registeredType, hasFactory, lifetime, location));
        }

        return [..list];
    }

    /// <summary>
    /// Returns true when <paramref name="type" /> is registered on <paramref name="provider" />.
    /// </summary>
    public static bool RegistersType(INamedTypeSymbol provider, INamedTypeSymbol type)
        => ExtractRegistrations(provider).Any(r => SymbolEqualityComparer.Default.Equals(r.Type, type));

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
