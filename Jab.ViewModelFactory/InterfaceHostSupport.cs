using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Jab.ViewModelFactory;

/// <summary>
/// Detects whether VMF may emit/prefer <strong>static factory methods on interface modules</strong>.
/// </summary>
/// <remarks>
/// The supported Jab interface-module workflow requires:
/// <list type="bullet">
/// <item><description><b>C# 11+</b> because Jab registrations use generic attributes</description></item>
/// <item><description>A runtime with default interface members (DIM), e.g. .NET Core 3+, .NET 5+, netstandard2.1+</description></item>
/// </list>
/// When unsupported, hosts stay class-only (partial stubs + class emission).
/// </remarks>
internal static class InterfaceHostSupport
{
    /// <summary>Minimum language version for the supported Jab module syntax.</summary>
    internal const LanguageVersion MinimumLanguageVersion = LanguageVersion.CSharp11;

    /// <summary>
    /// True when the compilation's language version and target runtime can host static interface factories.
    /// </summary>
    public static bool IsSupported(Compilation compilation, SyntaxTree? syntaxTree = null)
        => SupportsLanguage(compilation, syntaxTree) && SupportsRuntime(compilation);

    /// <summary>
    /// Language-version check only (C# 11+ effective).
    /// </summary>
    public static bool SupportsLanguage(Compilation compilation, SyntaxTree? syntaxTree = null)
    {
        var tree = syntaxTree ?? compilation.SyntaxTrees.FirstOrDefault();
        if (tree?.Options is not CSharpParseOptions parseOptions)
            return false;

        var effective = parseOptions.LanguageVersion.MapSpecifiedToEffectiveVersion();
        return effective >= MinimumLanguageVersion;
    }

    /// <summary>
    /// Runtime / TFM check: default interface members available.
    /// </summary>
    public static bool SupportsRuntime(Compilation compilation)
    {
        // Best signal: RuntimeFeature.DefaultImplementationsOfInterfaces (netcoreapp3.0+ / netstandard2.1+)
        var runtimeFeature = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.RuntimeFeature");
        if (runtimeFeature is not null
            && runtimeFeature.GetMembers("DefaultImplementationsOfInterfaces").Any(m => m is IFieldSymbol or IPropertySymbol))
            return true;

        // mscorlib / classic .NET Framework — no DIM
        var corlib = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly?.Name;
        if (corlib is "mscorlib" or "netstandard")
        {
            // netstandard2.0 contracts lack DIM; netstandard2.1 should expose RuntimeFeature above
            return false;
        }

        // Incomplete reference sets (unit tests): do not assume modern Core without the feature flag
        return false;
    }

    /// <summary>
    /// Whether a specific type may be treated as an interface VMF host in this compilation.
    /// </summary>
    public static bool CanUseInterfaceHost(Compilation compilation, INamedTypeSymbol type, SyntaxTree? tree = null)
    {
        if (type.TypeKind != TypeKind.Interface)
            return true;

        return IsSupported(compilation, tree ?? type.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree);
    }
}
