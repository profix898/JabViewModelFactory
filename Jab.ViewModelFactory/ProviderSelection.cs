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
/// <item><description><c>[ViewModelFactoryTarget]</c></description></item>
/// <item><description>Same project as the view source file (when known)</description></item>
/// <item><description>Interface modules (Jab offload) — only when C# 11+ and DIM runtime</description></item>
/// <item><description>Name hint (default <c>UI</c>; case-insensitive; empty disables)</description></item>
/// <item><description>Folder proximity to the view file</description></item>
/// <item><description>Stable type name</description></item>
/// </list>
/// Containers with <c>[IgnoreViewModelFactoryContainer]</c> are never selected.
/// When interface hosts are unsupported, selection is class-only.
/// </remarks>
internal static class ProviderSelection
{
    internal const string ServiceProviderAttribute = "Jab.ServiceProviderAttribute";
    internal const string ServiceProviderModuleAttribute = "Jab.ServiceProviderModuleAttribute";
    internal const string IgnoreViewModelFactoryContainerAttribute = "Jab.ViewModelFactory.IgnoreViewModelFactoryContainerAttribute";
    internal const string ViewModelFactoryTargetAttribute = "Jab.ViewModelFactory.ViewModelFactoryTargetAttribute";

    /// <summary>Default substring for the preferred-provider name heuristic.</summary>
    internal const string DefaultPreferredProviderNameHint = "UI";

    internal const string PreferredProviderNameHintProperty = "build_property.Jab.ViewModelFactory_PreferredProviderNameHint";
    internal const string PreferredProviderNameHintPropertyAlt = "build_property.JabViewModelFactory_PreferredProviderNameHint";

    /// <summary>
    /// Reads <c>Jab.ViewModelFactory_PreferredProviderNameHint</c> from analyzer config.
    /// Default is <c>UI</c>. Explicit empty string disables the name heuristic.
    /// </summary>
    public static string GetPreferredProviderNameHint(AnalyzerConfigOptionsProvider? optionsProvider)
    {
        if (optionsProvider is null)
            return DefaultPreferredProviderNameHint;

        if (optionsProvider.GlobalOptions.TryGetValue(PreferredProviderNameHintProperty, out var value)
            || optionsProvider.GlobalOptions.TryGetValue(PreferredProviderNameHintPropertyAlt, out value))
            return value?.Trim() ?? "";

        return DefaultPreferredProviderNameHint;
    }

    /// <summary>
    /// Reads the name hint from <see cref="AnalyzerOptions" />.
    /// </summary>
    public static string GetPreferredProviderNameHint(AnalyzerOptions? options)
        => GetPreferredProviderNameHint(options?.AnalyzerConfigOptionsProvider);

    /// <summary>
    /// Collects eligible Jab provider/module types in the solution.
    /// Interface modules are included only when the project supports static interface factories
    /// (C# 11+ and DIM runtime); they remain listed as sources for mass-move when unsupported
    /// if <paramref name="includeUnsupportedInterfacesAsSources"/> is true.
    /// </summary>
    public static async Task<IReadOnlyList<ProviderInfo>> CollectProvidersAsync(Solution solution, string preferredNameHint, CancellationToken cancellationToken,
                                                                                bool includeUnsupportedInterfacesAsSources = true)
    {
        var result = new List<ProviderInfo>();

        foreach (var project in solution.Projects)
        {
            Compilation? compilation = null;
            var interfaceHostsOk = false;
            try
            {
                compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                compilation = null;
            }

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

                foreach (var typeDecl in root.DescendantNodes().Where(n => n is ClassDeclarationSyntax or InterfaceDeclarationSyntax))
                {
                    var symbol = model.GetDeclaredSymbol(typeDecl, cancellationToken) as INamedTypeSymbol;
                    if (symbol is null || !IsServiceProvider(symbol))
                        continue;

                    if (HasAttribute(symbol, IgnoreViewModelFactoryContainerAttribute))
                        continue;

                    var isInterface = symbol.TypeKind == TypeKind.Interface;
                    interfaceHostsOk = compilation is not null && InterfaceHostSupport.IsSupported(compilation, typeDecl.SyntaxTree);
                    if (isInterface && !interfaceHostsOk && !includeUnsupportedInterfacesAsSources)
                        continue;

                    var typeName = typeDecl is BaseTypeDeclarationSyntax btd ? btd.Identifier.Text : symbol.Name;

                    result.Add(new ProviderInfo(doc, typeName, doc.FilePath, symbol.ToDisplayString(),
                                                HasAttribute(symbol, ViewModelFactoryTargetAttribute),
                                                MatchesNameHint(symbol.Name, preferredNameHint), isInterface, project.Id,
                                                interfaceHostsOk || !isInterface));
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Selects the preferred provider for adding/moving registrations near <paramref name="sourceFilePath" />.
    /// Infers the source project from the document that owns that path when possible.
    /// </summary>
    public static ProviderInfo? SelectPreferred(IReadOnlyList<ProviderInfo> providers, string? sourceFilePath)
    {
        ProjectId? sourceProjectId = null;
        if (!String.IsNullOrEmpty(sourceFilePath))
        {
            foreach (var p in providers)
            {
                if (p.Document.Project.Documents.Any(d => String.Equals(d.FilePath, sourceFilePath, StringComparison.OrdinalIgnoreCase)))
                {
                    sourceProjectId = p.Document.Project.Id;
                    break;
                }
            }
        }

        return SelectPreferred(providers, sourceFilePath, sourceProjectId);
    }

    /// <summary>
    /// Selects preferred provider using an explicit source <see cref="ProjectId" /> (more reliable than path heuristics).
    /// Interface destinations are only chosen when <see cref="ProviderInfo.IsEligibleHost"/> is true.
    /// </summary>
    public static ProviderInfo? SelectPreferred(IReadOnlyList<ProviderInfo> providers, string? sourceFilePath, ProjectId? sourceProjectId)
    {
        var destinations = providers.Where(p => p.IsEligibleHost).ToList();
        if (destinations.Count == 0)
            return null;

        if (destinations.Count == 1)
            return destinations[0];

        var sourceDir = String.IsNullOrEmpty(sourceFilePath) ? "" : Path.GetDirectoryName(sourceFilePath) ?? "";

        return destinations.OrderBy(p => p.IsTarget ? 0 : 1)
                           .ThenBy(p => sourceProjectId is not null && p.ProjectId == sourceProjectId ? 0 : 1)
                           .ThenBy(p => p.IsInterface ? 0 : 1)
                           .ThenBy(p => p.MatchesNameHint ? 0 : 1)
                           .ThenBy(p => ComputeFolderDistance(sourceDir, Path.GetDirectoryName(p.FilePath) ?? ""))
                           .ThenBy(p => p.ClassName, StringComparer.Ordinal)
                           .First();
    }

    /// <summary>
    /// Selects the preferred provider for the compilation without a source path.
    /// Returns null when no clear preference exists.
    /// </summary>
    /// <param name="providers">Candidate Jab providers/modules.</param>
    /// <param name="preferredNameHint">Configured provider name hint.</param>
    /// <param name="allowInterfaceHosts">When false, interface modules are never preferred (class-only).</param>
    public static INamedTypeSymbol? SelectPreferredSymbol(IEnumerable<INamedTypeSymbol> providers, string preferredNameHint, bool allowInterfaceHosts = true)
    {
        var list = FilterProviders(providers, allowInterfaceHosts);
        if (list.Count == 0)
            return null;

        if (list.Count == 1)
            return list[0];

        var targets = list.Where(p => HasAttribute(p, ViewModelFactoryTargetAttribute)).ToList();
        if (targets.Count == 1)
            return targets[0];
        if (targets.Count > 1)
            return PreferInterfaceThenName(targets, allowInterfaceHosts);

        if (allowInterfaceHosts)
        {
            var interfaces = list.Where(p => p.TypeKind == TypeKind.Interface).ToList();
            if (interfaces.Count == 1)
                return interfaces[0];
            if (interfaces.Count > 1)
                return interfaces.OrderBy(p => MatchesNameHint(p.Name, preferredNameHint) ? 0 : 1)
                                 .ThenBy(p => p.Name, StringComparer.Ordinal).First();
        }

        if (!String.IsNullOrEmpty(preferredNameHint))
        {
            var named = list.Where(p => MatchesNameHint(p.Name, preferredNameHint)).ToList();
            if (named.Count == 1)
                return named[0];
            if (named.Count > 1)
                return named.OrderBy(p => p.Name, StringComparer.Ordinal).First();
        }

        return null;
    }

    /// <summary>
    /// Prefers a module in the same assembly as <paramref name="viewType" /> when choosing among candidates.
    /// </summary>
    /// <param name="providers">Candidate Jab providers/modules.</param>
    /// <param name="preferredNameHint">Configured provider name hint.</param>
    /// <param name="viewType">View whose assembly should be preferred.</param>
    /// <param name="allowInterfaceHosts">When false, interface modules are never preferred (class-only).</param>
    public static INamedTypeSymbol? SelectPreferredSymbolForView(IEnumerable<INamedTypeSymbol> providers, string preferredNameHint, INamedTypeSymbol? viewType,
                                                                 bool allowInterfaceHosts = true)
    {
        var list = FilterProviders(providers, allowInterfaceHosts);
        if (list.Count == 0)
            return null;

        if (list.Count == 1)
            return list[0];

        INamedTypeSymbol Rank(IEnumerable<INamedTypeSymbol> candidates)
        {
            return candidates.OrderBy(p => HasAttribute(p, ViewModelFactoryTargetAttribute) ? 0 : 1)
                             .ThenBy(p => viewType is not null && SymbolEqualityComparer.Default.Equals(p.ContainingAssembly, viewType.ContainingAssembly) ? 0 : 1)
                             .ThenBy(p => allowInterfaceHosts && p.TypeKind == TypeKind.Interface ? 0 : 1)
                             .ThenBy(p => MatchesNameHint(p.Name, preferredNameHint) ? 0 : 1)
                             .ThenBy(p => p.Name, StringComparer.Ordinal)
                             .First();
        }

        var targets = list.Where(p => HasAttribute(p, ViewModelFactoryTargetAttribute)).ToList();
        if (targets.Count > 0)
            return Rank(targets);

        if (viewType is not null)
        {
            var sameAsm = list.Where(p => SymbolEqualityComparer.Default.Equals(p.ContainingAssembly, viewType.ContainingAssembly)).ToList();
            if (sameAsm.Count == 1)
                return sameAsm[0];
            if (sameAsm.Count > 1)
                return Rank(sameAsm);
        }

        if (allowInterfaceHosts)
        {
            var interfaces = list.Where(p => p.TypeKind == TypeKind.Interface).ToList();
            if (interfaces.Count == 1)
                return interfaces[0];
            if (interfaces.Count > 1)
                return Rank(interfaces);
        }

        if (!String.IsNullOrEmpty(preferredNameHint))
        {
            var named = list.Where(p => MatchesNameHint(p.Name, preferredNameHint)).ToList();
            if (named.Count > 0)
                return Rank(named);
        }

        return null;
    }

    private static List<INamedTypeSymbol> FilterProviders(IEnumerable<INamedTypeSymbol> providers, bool allowInterfaceHosts)
        => providers.Where(p => p is not null && IsServiceProvider(p) && !HasAttribute(p, IgnoreViewModelFactoryContainerAttribute)
                                && (allowInterfaceHosts || p.TypeKind != TypeKind.Interface)).ToList();

    private static INamedTypeSymbol PreferInterfaceThenName(List<INamedTypeSymbol> types, bool allowInterfaceHosts)
        => types.OrderBy(p => allowInterfaceHosts && p.TypeKind == TypeKind.Interface ? 0 : 1).ThenBy(p => p.Name, StringComparer.Ordinal).First();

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

    public static bool MatchesNameHint(string typeName, string? hint)
    {
        if (String.IsNullOrEmpty(hint))
            return false;
        return typeName.IndexOf(hint, StringComparison.OrdinalIgnoreCase) >= 0;
    }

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
        public ProviderInfo(Document document, string className, string filePath, string metadataName, bool isTarget, bool matchesNameHint,
                            bool isInterface, ProjectId projectId, bool isEligibleHost = true)
        {
            Document = document;
            ClassName = className;
            FilePath = filePath;
            MetadataName = metadataName;
            IsTarget = isTarget;
            MatchesNameHint = matchesNameHint;
            IsInterface = isInterface;
            ProjectId = projectId;
            IsEligibleHost = isEligibleHost;
        }

        public string ClassName { get; }

        public Document Document { get; }

        public string FilePath { get; }

        /// <summary>
        /// False for interface modules when the project cannot host static interface factories.
        /// Such entries may still appear as mass-move <em>sources</em>, never preferred destinations.
        /// </summary>
        public bool IsEligibleHost { get; }

        public bool IsInterface { get; }

        public bool IsTarget { get; }

        public bool MatchesNameHint { get; }

        public string MetadataName { get; }

        public ProjectId ProjectId { get; }

        public string DisplayName => Path.GetFileName(FilePath) is { Length: > 0 } name ? $"{ClassName} ({name})" : ClassName;
    }
}
