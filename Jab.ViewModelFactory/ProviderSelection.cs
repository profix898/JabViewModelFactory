using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Jab.ViewModelFactory;

/// <summary>
/// Shared multi-provider resolution for code fixes and analyzers.
/// </summary>
/// <remarks>
/// Preference order when choosing where to add or move VMF registrations:
/// <list type="number">
/// <item><description><c>[ViewModelFactoryTarget]</c> on the provider/module</description></item>
/// <item><description>Type name contains the configured name hint (default <c>UI</c>; match is case-insensitive; empty disables)</description></item>
/// <item><description>Folder proximity to the view source file (when a path is available)</description></item>
/// <item><description>Stable type name order</description></item>
/// </list>
/// Containers with <c>[IgnoreViewModelFactoryContainer]</c> are never selected.
/// </remarks>
internal static class ProviderSelection
{
    internal const string ServiceProviderAttribute = "Jab.ServiceProviderAttribute";
    internal const string ServiceProviderModuleAttribute = "Jab.ServiceProviderModuleAttribute";
    internal const string IgnoreViewModelFactoryContainerAttribute = "Jab.ViewModelFactory.IgnoreViewModelFactoryContainerAttribute";
    internal const string ViewModelFactoryTargetAttribute = "Jab.ViewModelFactory.ViewModelFactoryTargetAttribute";

    /// <summary>Default substring for the preferred-provider name heuristic.</summary>
    internal const string DefaultPreferredProviderNameHint = "UI";

    /// <summary>MSBuild / .editorconfig build_property key (dotted form).</summary>
    internal const string PreferredProviderNameHintProperty = "build_property.Jab.ViewModelFactory_PreferredProviderNameHint";

    /// <summary>Alternate key without dots (matches some analyzer config emitters).</summary>
    internal const string PreferredProviderNameHintPropertyAlt = "build_property.JabViewModelFactory_PreferredProviderNameHint";

    /// <summary>
    /// Reads <c>Jab.ViewModelFactory_PreferredProviderNameHint</c> from analyzer config.
    /// Default is <c>Ui</c>. Whitespace-only or missing uses the default.
    /// Explicit empty string disables the name heuristic.
    /// </summary>
    public static string GetPreferredProviderNameHint(AnalyzerConfigOptionsProvider? optionsProvider)
    {
        if (optionsProvider is null)
            return DefaultPreferredProviderNameHint;

        if (optionsProvider.GlobalOptions.TryGetValue(PreferredProviderNameHintProperty, out var value)
            || optionsProvider.GlobalOptions.TryGetValue(PreferredProviderNameHintPropertyAlt, out value))
        {
            // Property present: empty/whitespace disables; otherwise use as-is (match is case-insensitive)
            return value?.Trim() ?? "";
        }

        return DefaultPreferredProviderNameHint;
    }

    /// <summary>
    /// Reads the name hint from <see cref="AnalyzerOptions" />.
    /// </summary>
    public static string GetPreferredProviderNameHint(AnalyzerOptions? options)
        => GetPreferredProviderNameHint(options?.AnalyzerConfigOptionsProvider);

    /// <summary>
    /// Collects all eligible Jab provider/module classes in the solution.
    /// </summary>
    public static async Task<IReadOnlyList<ProviderInfo>> CollectProvidersAsync(Solution solution, string preferredNameHint, CancellationToken cancellationToken)
    {
        var result = new List<ProviderInfo>();

        foreach (var project in solution.Projects)
        {
            foreach (var doc in project.Documents)
            {
                if (doc.FilePath is null)
                    continue;

                var root = await doc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                if (root is null)
                    continue;

                var model = await doc.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                if (model is null)
                    continue;

                foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
                {
                    var symbol = model.GetDeclaredSymbol(classDecl, cancellationToken) as INamedTypeSymbol;
                    if (symbol is null || !IsServiceProvider(symbol))
                        continue;

                    if (HasAttribute(symbol, IgnoreViewModelFactoryContainerAttribute))
                        continue;

                    result.Add(new ProviderInfo(doc, classDecl.Identifier.Text, doc.FilePath, symbol.ToDisplayString(),
                                                HasAttribute(symbol, ViewModelFactoryTargetAttribute),
                                                MatchesNameHint(symbol.Name, preferredNameHint)));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Selects the preferred provider for adding registrations near <paramref name="sourceFilePath" />.
    /// </summary>
    public static ProviderInfo? SelectPreferred(IReadOnlyList<ProviderInfo> providers, string? sourceFilePath)
    {
        if (providers.Count == 0)
            return null;

        if (providers.Count == 1)
            return providers[0];

        var sourceDir = String.IsNullOrEmpty(sourceFilePath) ? "" : Path.GetDirectoryName(sourceFilePath) ?? "";

        return providers.OrderBy(p => p.IsTarget ? 0 : 1)
                        .ThenBy(p => p.MatchesNameHint ? 0 : 1)
                        .ThenBy(p => ComputeFolderDistance(sourceDir, Path.GetDirectoryName(p.FilePath) ?? ""))
                        .ThenBy(p => p.ClassName, StringComparer.Ordinal)
                        .First();
    }

    /// <summary>
    /// Selects the preferred provider for the compilation without a source path
    /// (target attribute, then name hint). Returns null when no clear preference exists.
    /// </summary>
    public static INamedTypeSymbol? SelectPreferredSymbol(IEnumerable<INamedTypeSymbol> providers, string preferredNameHint)
    {
        var list = providers.Where(p => IsServiceProvider(p) && !HasAttribute(p, IgnoreViewModelFactoryContainerAttribute)).ToList();
        if (list.Count == 0)
            return null;

        if (list.Count == 1)
            return list[0];

        var targets = list.Where(p => HasAttribute(p, ViewModelFactoryTargetAttribute)).ToList();
        if (targets.Count == 1)
            return targets[0];
        if (targets.Count > 1)
            return targets.OrderBy(p => p.Name, StringComparer.Ordinal).First();

        if (!String.IsNullOrEmpty(preferredNameHint))
        {
            var named = list.Where(p => MatchesNameHint(p.Name, preferredNameHint)).ToList();
            if (named.Count == 1)
                return named[0];
            if (named.Count > 1)
                return named.OrderBy(p => p.Name, StringComparer.Ordinal).First();
        }

        // No target and no name-hint match: no preferred host for mass-move diagnostics
        return null;
    }

    public static bool IsServiceProvider(INamedTypeSymbol type)
    {
        return type.GetAttributes().Any(a =>
        {
            var name = a.AttributeClass?.ToDisplayString();
            return name == ServiceProviderAttribute || name == ServiceProviderModuleAttribute;
        });
    }

    public static bool HasAttribute(ISymbol symbol, string attributeFullName)
        => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attributeFullName);

    /// <summary>
    /// True when <paramref name="typeName" /> contains <paramref name="hint" /> (case-insensitive).
    /// Empty or null hint never matches (heuristic disabled).
    /// </summary>
    public static bool MatchesNameHint(string typeName, string? hint)
    {
        if (String.IsNullOrEmpty(hint))
            return false;
        return typeName.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>
    /// Folder distance: same folder = 0, parent/child = 1, sibling = 2, etc.
    /// </summary>
    public static int ComputeFolderDistance(string sourceDir, string targetDir)
    {
        if (String.Equals(sourceDir, targetDir, StringComparison.OrdinalIgnoreCase))
            return 0;

        var sourceParts = sourceDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var targetParts = targetDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var commonLength = 0;
        var minLen = Math.Min(sourceParts.Length, targetParts.Length);
        for (var i = 0; i < minLen; i++)
        {
            if (String.Equals(sourceParts[i], targetParts[i], StringComparison.OrdinalIgnoreCase))
                commonLength++;
            else
                break;
        }

        return sourceParts.Length - commonLength + (targetParts.Length - commonLength);
    }

    /// <summary>
    /// Information about a Jab provider/module discovered in the solution.
    /// </summary>
    internal sealed class ProviderInfo
    {
        public ProviderInfo(Document document, string className, string filePath, string metadataName, bool isTarget, bool matchesNameHint)
        {
            Document = document;
            ClassName = className;
            FilePath = filePath;
            MetadataName = metadataName;
            IsTarget = isTarget;
            MatchesNameHint = matchesNameHint;
        }

        public string ClassName { get; }

        public Document Document { get; }

        public string FilePath { get; }

        public bool IsTarget { get; }

        public bool MatchesNameHint { get; }

        public string MetadataName { get; }

        public string DisplayName => Path.GetFileName(FilePath) is { Length: > 0 } name ? $"{ClassName} ({name})" : ClassName;
    }
}
