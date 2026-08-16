using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Jab.ViewModelFactory;

/// <summary>
/// Analyzer that validates View/ViewModel registrations in Jab service providers.
/// </summary>
/// <remarks>
/// <para>This analyzer reports the following diagnostics:</para>
/// <list type="bullet">
/// <item><description>JVMF001: View with factory delegate not registered in any provider</description></item>
/// <item><description>JVMF002: View registered but missing corresponding ViewModel factory registration</description></item>
/// <item><description>JVMF003: No matching ViewModel constructor for the factory runtime prefix</description></item>
/// <item><description>JVMF004: Multiple ViewModel constructors match the runtime parameter prefix</description></item>
/// <item><description>JVMF005: View/ViewModel registrations on a non-preferred provider</description></item>
/// <item><description>JVMF006: View and factory lifetime mismatch</description></item>
/// </list>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class JabViewModelFactoryAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics
        => [Diagnostics.NotRegisteredAnywhere, Diagnostics.MissingViewModelRegistration, Diagnostics.NoMatchingCtor,
            Diagnostics.AmbiguousCtors, Diagnostics.RegistrationsOnNonPreferredProvider, Diagnostics.LifetimeMismatch,
            Diagnostics.ConflictingFactorySignatures];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private static void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        var state = new AnalysisState();
        var factoryFormat = FactoryNaming.GetFormat(context.Options);

        context.RegisterSymbolAction(ctx => CollectTypeInfo(ctx, state, factoryFormat), SymbolKind.NamedType);
        context.RegisterSemanticModelAction(ctx => AnalyzeForJVMF001(ctx, context.Compilation));
        context.RegisterSemanticModelAction(ctx => AnalyzeForJVMF002And006(ctx, context.Compilation, factoryFormat));
        context.RegisterCompilationEndAction(ctx => ReportCrossFileDiagnostics(ctx, state));
    }

    #region Constants

    private const string ServiceProviderAttribute = "Jab.ServiceProviderAttribute";
    private const string ServiceProviderModuleAttribute = "Jab.ServiceProviderModuleAttribute";
    private const string InjectionConstructorAttribute = "Jab.ViewModelFactory.InjectionConstructorAttribute";
    private const string IgnoreViewModelFactoryAttribute = "Jab.ViewModelFactory.IgnoreViewModelFactoryAttribute";
    private const string IgnoreViewModelFactoryContainerAttribute = "Jab.ViewModelFactory.IgnoreViewModelFactoryContainerAttribute";

    #endregion

    #region JVMF001

    private static void AnalyzeForJVMF001(SemanticModelAnalysisContext ctx, Compilation compilation)
    {
        var model = ctx.SemanticModel;
        var root = model.SyntaxTree.GetRoot(ctx.CancellationToken);
        var registeredTypes = CollectAllRegisteredTypes(compilation);

        foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var viewSymbol = model.GetDeclaredSymbol(classDecl) as INamedTypeSymbol;
            if (viewSymbol is null)
                continue;

            if (HasIgnoreAttribute(viewSymbol))
                continue;

            if (!HasViewModelFactoryParameter(classDecl, model))
                continue;

            if (!registeredTypes.Contains(viewSymbol))
                ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotRegisteredAnywhere, classDecl.Identifier.GetLocation(), viewSymbol.ToDisplayString()));
        }
    }

    private static HashSet<INamedTypeSymbol> CollectAllRegisteredTypes(Compilation compilation)
    {
        var registered = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var type in GetAllNamedTypes(compilation))
        {
            if (!IsServiceProvider(type))
                continue;
            foreach (var reg in JabRegistrationHelper.ExtractRegistrations(type))
                registered.Add(reg.Type);
        }
        return registered;
    }

    private static bool HasViewModelFactoryParameter(ClassDeclarationSyntax classDecl, SemanticModel model)
        => classDecl.Members.OfType<ConstructorDeclarationSyntax>().Any(ctor => GetFactoryDelegateType(model, ctor) is not null);

    #endregion

    #region JVMF002 + JVMF006

    private static void AnalyzeForJVMF002And006(SemanticModelAnalysisContext ctx, Compilation compilation, string factoryFormat)
    {
        var model = ctx.SemanticModel;
        var root = model.SyntaxTree.GetRoot(ctx.CancellationToken);
        var viewViewModelPairs = CollectViewViewModelPairs(compilation);
        if (viewViewModelPairs.Count == 0)
            return;

        // Class providers and interface modules (Jab ServiceProviderModule is interface-only in 0.12+)
        var typeDecls = root.DescendantNodes().Where(n => n is ClassDeclarationSyntax or InterfaceDeclarationSyntax);

        foreach (var typeDecl in typeDecls)
        {
            var providerSymbol = model.GetDeclaredSymbol(typeDecl) as INamedTypeSymbol;
            if (providerSymbol is null || !IsServiceProvider(providerSymbol))
                continue;

            if (HasIgnoreContainerAttribute(providerSymbol))
                continue;

            // Local registrations only — factory + method must live on the same type (Jab Factory nameof rule)
            var regs = JabRegistrationHelper.ExtractRegistrations(providerSymbol);

            foreach (var pair in viewViewModelPairs)
            {
                var viewReg = regs.FirstOrDefault(r => SymbolEqualityComparer.Default.Equals(r.Type, pair.View));
                if (viewReg.Type is null)
                    continue;

                var factoryInfo = ViewModelFactoryInfo.Create(pair.ViewModel, pair.FuncType, factoryFormat);
                if (factoryInfo is null)
                    continue;

                var factoryRegs = regs.Where(r => SymbolEqualityComparer.Default.Equals(r.Type, pair.FuncType)
                                                  && r.FactoryName == factoryInfo.FactoryName).ToList();
                var hasViewModelFunc = factoryRegs.Count > 0;
                // Class: partial stub. Interface (C# 11+ / DIM): generated/hand static method (same type as Factory nameof)
                var hasFactoryMethod = providerSymbol.GetMembers().OfType<IMethodSymbol>().Any(m => factoryInfo.MatchesMethod(m));

                var interfaceHostOk = providerSymbol.TypeKind == TypeKind.Interface
                                      && typeDecl is TypeDeclarationSyntax declaration
                                      && declaration.Modifiers.Any(m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword))
                                      && InterfaceHostSupport.IsSupported(compilation, providerSymbol.Locations.FirstOrDefault(l => l.IsInSource)?.SourceTree);
                // Interface modules: generator emits the full static method — no user stub once Func is registered
                var needsUserStub = !interfaceHostOk;
                var missingMethod = needsUserStub && !hasFactoryMethod;
                if (!hasViewModelFunc || missingMethod)
                    ReportMissingViewModelRegistration(ctx, viewReg, providerSymbol, pair, factoryInfo, hasViewModelFunc, !missingMethod);

                if (hasViewModelFunc && viewReg.Lifetime is not null)
                {
                    foreach (var fr in factoryRegs)
                    {
                        if (fr.Lifetime is null || fr.Lifetime == viewReg.Lifetime)
                            continue;

                        var loc = fr.AttributeLocation ?? viewReg.AttributeLocation ?? providerSymbol.Locations.FirstOrDefault();
                        if (loc is null)
                            continue;

                        ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.LifetimeMismatch, loc, pair.View.ToDisplayString(), viewReg.Lifetime, fr.Lifetime));
                    }
                }
            }
        }
    }

    private static List<(INamedTypeSymbol View, INamedTypeSymbol ViewModel, INamedTypeSymbol FuncType)> CollectViewViewModelPairs(Compilation compilation)
    {
        var pairs = new List<(INamedTypeSymbol, INamedTypeSymbol, INamedTypeSymbol)>();

        foreach (var typeSymbol in GetAllNamedTypes(compilation))
        {
            if (!typeSymbol.Locations.Any(l => l.IsInSource) || HasIgnoreAttribute(typeSymbol))
                continue;

            foreach (var funcType in GetFactoryDelegateTypes(typeSymbol))
            {
                if (DelegateTypeHelper.TryGetDelegateShape(funcType, out _, out var returnType)
                    && returnType is INamedTypeSymbol viewModel)
                    pairs.Add((typeSymbol, viewModel, funcType));
            }
        }

        return pairs;
    }

    private static void ReportMissingViewModelRegistration(SemanticModelAnalysisContext ctx, JabRegistrationHelper.Registration viewReg, INamedTypeSymbol provider,
                                                           (INamedTypeSymbol View, INamedTypeSymbol ViewModel, INamedTypeSymbol FuncType) pair, ViewModelFactoryInfo factoryInfo,
                                                           bool hasAttribute, bool hasStub)
    {
        var props = ImmutableDictionary<string, string?>.Empty.Add("viewModelName", pair.ViewModel.ToDisplayString()).Add("viewModelShort", pair.ViewModel.Name)
                                                        .Add("viewName", pair.View.ToDisplayString()).Add("funcType", factoryInfo.FuncTypeDisplay)
                                                        .Add("runtimeTypes", factoryInfo.GetRuntimeTypesString()).Add("injectedSignature", factoryInfo.InjectedSignature)
                                                         .Add("factoryName", factoryInfo.FactoryName)
                                                         .Add("viewLifetime", viewReg.Lifetime)
                                                         .Add("hasAttribute", hasAttribute.ToString()).Add("hasStub", hasStub.ToString());

        var location = viewReg.AttributeLocation ?? provider.Locations.FirstOrDefault();
        if (location is not null)
            ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.MissingViewModelRegistration, location, props, pair.ViewModel.ToDisplayString(), pair.ViewModel.Name));
    }

    #endregion

    #region Symbol Collection

    private static void CollectTypeInfo(SymbolAnalysisContext ctx, AnalysisState state, string factoryFormat)
    {
        if (ctx.Symbol is not INamedTypeSymbol typeSymbol)
            return;

        if (IsServiceProvider(typeSymbol) && !HasIgnoreContainerAttribute(typeSymbol))
        {
            var regs = JabRegistrationHelper.ExtractRegistrations(typeSymbol);
            lock (state.Providers)
            {
                state.Providers[typeSymbol] = regs;
            }
        }

        if (HasIgnoreAttribute(typeSymbol))
            return;

        foreach (var funcType in GetFactoryDelegateTypes(typeSymbol))
        {
            if (!DelegateTypeHelper.TryGetDelegateShape(funcType, out var runtimeTypes, out var returnType))
                continue;

            if (returnType is not INamedTypeSymbol viewModel)
                continue;

            lock (state.ViewViewModelPairs)
            {
                state.ViewViewModelPairs.Add((typeSymbol, viewModel, runtimeTypes, funcType));
            }
        }

        _ = factoryFormat;
    }

    private static IEnumerable<INamedTypeSymbol> GetAllNamedTypes(Compilation compilation)
    {
        var stack = new Stack<INamespaceOrTypeSymbol>();
        stack.Push(compilation.GlobalNamespace);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var member in current.GetMembers())
            {
                switch (member)
                {
                    case INamespaceSymbol childNs:
                        stack.Push(childNs);
                        break;
                    case INamedTypeSymbol type:
                        yield return type;
                        stack.Push(type);
                        break;
                }
            }
        }
    }

    #endregion

    #region Cross-File Diagnostics

    private static void ReportCrossFileDiagnostics(CompilationAnalysisContext ctx, AnalysisState state)
    {
        if (state.ViewViewModelPairs.Count > 0)
        {
            ReportConstructorMatchingDiagnostics(ctx, state);
            ReportConflictingFactorySignatures(ctx, state);
        }

        ReportNonPreferredProviderRegistrations(ctx, state);
    }

    private static void ReportNonPreferredProviderRegistrations(CompilationAnalysisContext ctx, AnalysisState state)
    {
        if (state.Providers.Count < 2 || state.ViewViewModelPairs.Count == 0)
            return;

        var nameHint = ProviderSelection.GetPreferredProviderNameHint(ctx.Options);
        var vmfViews = new HashSet<INamedTypeSymbol>(state.ViewViewModelPairs.Select(p => p.View), SymbolEqualityComparer.Default);
        var allProviders = state.Providers.Keys;
        var allowInterfaceHosts = InterfaceHostSupport.IsSupported(ctx.Compilation);

        foreach (var kvp in state.Providers)
        {
            var provider = kvp.Key;
            if (HasIgnoreContainerAttribute(provider))
                continue;

            var viewsOnProvider = kvp.Value.Where(r => r.Type is not null && vmfViews.Contains(r.Type)).Select(r => r.Type!).Distinct(SymbolEqualityComparer.Default)
                                           .Cast<INamedTypeSymbol>().ToList();
            if (viewsOnProvider.Count == 0)
                continue;

            var location = provider.Locations.FirstOrDefault(l => l.IsInSource) ?? provider.Locations.FirstOrDefault();
            if (location is null)
                continue;

            var grouped = viewsOnProvider.Select(view => new
                                         {
                                             View = view,
                                             Preferred = ProviderSelection.SelectPreferredSymbolForView(allProviders, nameHint, view, allowInterfaceHosts)
                                                         ?? ProviderSelection.SelectPreferredSymbol(allProviders, nameHint, allowInterfaceHosts)
                                         })
                                         .Where(x => x.Preferred is not null && !SymbolEqualityComparer.Default.Equals(provider, x.Preferred))
                                         .GroupBy(x => x.Preferred!, SymbolEqualityComparer.Default);

            foreach (var group in grouped)
            {
                var preferred = group.Key!;
                var props = ImmutableDictionary<string, string?>.Empty.Add("sourceProvider", provider.ToDisplayString())
                                                                .Add("preferredProvider", preferred.ToDisplayString())
                                                                .Add("sourceProviderShort", provider.Name)
                                                                .Add("preferredProviderShort", preferred.Name)
                                                                .Add("viewNames", string.Join(";", group.Select(x => x.View.ToDisplayString())));

                ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.RegistrationsOnNonPreferredProvider, location, props, provider.ToDisplayString(), preferred.ToDisplayString()));
            }
        }
    }

    private static void ReportConstructorMatchingDiagnostics(CompilationAnalysisContext ctx, AnalysisState state)
    {
        var reportedNoMatch = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var reportedAmbiguous = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var pair in state.ViewViewModelPairs)
        {
            var viewModel = pair.ViewModel;
            var candidates = viewModel.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public)
                                      .Where(c => c.Parameters.Length >= pair.RuntimeTypes.Length)
                                      .Where(c => ParameterPrefixMatches(c, pair.RuntimeTypes)).ToArray();

            if (candidates.Length == 0)
            {
                if (!reportedNoMatch.Add(viewModel))
                    continue;

                var location = viewModel.Locations.FirstOrDefault(l => l.IsInSource) ?? viewModel.Locations.FirstOrDefault();
                if (location is not null)
                    ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.NoMatchingCtor, location, viewModel.ToDisplayString(), pair.RuntimeTypes.Length));
                continue;
            }

            if (candidates.Length == 1)
                continue;

            var markedCount = candidates.Count(c => c.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == InjectionConstructorAttribute));
            if (markedCount == 1 || !reportedAmbiguous.Add(viewModel))
                continue;

            foreach (var ctor in candidates)
            {
                foreach (var location in ctor.Locations.Where(l => l.IsInSource))
                    ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.AmbiguousCtors, location, viewModel.ToDisplayString()));
            }
        }
    }

    private static void ReportConflictingFactorySignatures(CompilationAnalysisContext ctx, AnalysisState state)
    {
        var format = FactoryNaming.GetFormat(ctx.Options);
        foreach (var provider in state.Providers)
        {
            var registeredViews = new HashSet<INamedTypeSymbol>(provider.Value.Select(r => r.Type), SymbolEqualityComparer.Default);
            var requests = state.ViewViewModelPairs.Where(pair => registeredViews.Contains(pair.View))
                                .Select(pair => new { Pair = pair, Info = ViewModelFactoryInfo.Create(pair.ViewModel, pair.FuncType, format) })
                                .Where(x => x.Info is not null).ToList();

            foreach (var collision in requests.GroupBy(x => GetCallableFactoryKey(x.Info!))
                                               .Where(g => g.Select(x => x.Info!.FuncType).Distinct(SymbolEqualityComparer.Default).Count() > 1))
            {
                var location = provider.Key.Locations.FirstOrDefault(l => l.IsInSource) ?? provider.Key.Locations.FirstOrDefault();
                if (location is not null)
                    ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.ConflictingFactorySignatures, location, provider.Key.ToDisplayString(), collision.Key));
            }
        }
    }

    private static string GetCallableFactoryKey(ViewModelFactoryInfo info)
        => $"{info.FactoryName}({string.Join(",", info.InjectedParams.Select(p => $"{p.RefKind}:{p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}"))})";

    #endregion

    #region Helpers

    private static bool IsServiceProvider(INamedTypeSymbol type)
    {
        return type.GetAttributes().Any(a =>
        {
            var name = a.AttributeClass?.ToDisplayString();
            return name == ServiceProviderAttribute || name == ServiceProviderModuleAttribute;
        });
    }

    private static bool HasIgnoreAttribute(ISymbol symbol)
        => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == IgnoreViewModelFactoryAttribute);

    private static bool HasIgnoreContainerAttribute(INamedTypeSymbol type)
        => type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == IgnoreViewModelFactoryContainerAttribute);

    private static bool ParameterPrefixMatches(IMethodSymbol ctor, ITypeSymbol[] runtimeTypes)
    {
        for (var i = 0; i < runtimeTypes.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(runtimeTypes[i], ctor.Parameters[i].Type))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Gets the first non-ignored factory delegate type from a constructor.
    /// </summary>
    private static INamedTypeSymbol? GetFactoryDelegateType(SemanticModel model, ConstructorDeclarationSyntax ctor)
    {
        var ctorSymbol = model.GetDeclaredSymbol(ctor) as IMethodSymbol;
        if (ctorSymbol is null)
            return null;

        if (HasIgnoreAttribute(ctorSymbol) || HasIgnoreAttribute(ctorSymbol.ContainingType))
            return null;

        for (var i = 0; i < ctor.ParameterList.Parameters.Count; i++)
        {
            var param = ctor.ParameterList.Parameters[i];
            if (param.Type is null)
                continue;

            if (i < ctorSymbol.Parameters.Length && HasIgnoreAttribute(ctorSymbol.Parameters[i]))
                continue;

            var type = model.GetTypeInfo(param.Type).ConvertedType as INamedTypeSymbol;
            if (type is not null && DelegateTypeHelper.IsFactoryDelegateType(type))
                return type;
        }
        return null;
    }

    private static IEnumerable<INamedTypeSymbol> GetFactoryDelegateTypes(INamedTypeSymbol viewType)
    {
        foreach (var ctor in viewType.InstanceConstructors)
        {
            if (!ctor.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ConstructorDeclarationSyntax))
                continue;

            if (HasIgnoreAttribute(ctor))
                continue;

            foreach (var parameter in ctor.Parameters)
            {
                if (HasIgnoreAttribute(parameter))
                    continue;

                if (parameter.Type is INamedTypeSymbol named && DelegateTypeHelper.IsFactoryDelegateType(named))
                    yield return named;
            }
        }
    }

    #endregion

    #region Nested Types

    private sealed class AnalysisState
    {
        public Dictionary<INamedTypeSymbol, ImmutableArray<JabRegistrationHelper.Registration>> Providers { get; } = new(SymbolEqualityComparer.Default);

        public List<(INamedTypeSymbol View, INamedTypeSymbol ViewModel, ITypeSymbol[] RuntimeTypes, INamedTypeSymbol FuncType)> ViewViewModelPairs
        {
            get;
        } = [];
    }

    #endregion
}
