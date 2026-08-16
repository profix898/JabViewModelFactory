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
            Diagnostics.AmbiguousCtors, Diagnostics.RegistrationsOnNonPreferredProvider, Diagnostics.LifetimeMismatch];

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
            {
                ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotRegisteredAnywhere, classDecl.Identifier.GetLocation(), viewSymbol.ToDisplayString()));

                foreach (var ctor in classDecl.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    if (GetFactoryDelegateType(model, ctor) is null)
                        continue;
                    ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotRegisteredAnywhere, ctor.Identifier.GetLocation(), viewSymbol.ToDisplayString()));
                }
            }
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

        foreach (var classDecl in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var providerSymbol = model.GetDeclaredSymbol(classDecl) as INamedTypeSymbol;
            if (providerSymbol is null || !IsServiceProvider(providerSymbol))
                continue;

            if (HasIgnoreContainerAttribute(providerSymbol))
                continue;

            var regs = JabRegistrationHelper.ExtractRegistrations(providerSymbol);

            foreach (var pair in viewViewModelPairs)
            {
                var viewReg = regs.FirstOrDefault(r => SymbolEqualityComparer.Default.Equals(r.Type, pair.View));
                if (viewReg.Type is null)
                    continue;

                var factoryInfo = ViewModelFactoryInfo.Create(pair.ViewModel, pair.FuncType, factoryFormat);
                if (factoryInfo is null)
                    continue;

                var factoryRegs = regs.Where(r => IsFactoryReturningViewModel(r.Type, pair.ViewModel) && r.HasFactory).ToList();
                var hasViewModelFunc = factoryRegs.Count > 0;
                var hasStub = providerSymbol.GetMembers().OfType<IMethodSymbol>().Any(m => factoryInfo.MatchesMethod(m));

                if (!hasViewModelFunc || !hasStub)
                    ReportMissingViewModelRegistration(ctx, viewReg, providerSymbol, pair, factoryInfo, hasViewModelFunc, hasStub);

                // JVMF006: lifetime mismatch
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
            foreach (var location in typeSymbol.Locations.Where(l => l.IsInSource))
            {
                var syntaxTree = location.SourceTree;
                if (syntaxTree is null)
                    continue;

                var syntaxNode = syntaxTree.GetRoot()?.FindNode(location.SourceSpan);
                if (syntaxNode is not ClassDeclarationSyntax classDecl)
                    continue;

                var model = compilation.GetSemanticModel(syntaxTree);

                if (HasIgnoreAttribute(typeSymbol))
                    break;

                foreach (var ctor in classDecl.Members.OfType<ConstructorDeclarationSyntax>())
                {
                    var funcType = GetFactoryDelegateType(model, ctor);
                    if (funcType is null)
                        continue;

                    if (!DelegateTypeHelper.TryGetDelegateShape(funcType, out _, out var returnType))
                        continue;

                    if (returnType is INamedTypeSymbol viewModel)
                    {
                        pairs.Add((typeSymbol, viewModel, funcType));
                        break;
                    }
                }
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

        foreach (var location in typeSymbol.Locations.Where(l => l.IsInSource))
        {
            var syntaxNode = location.SourceTree?.GetRoot()?.FindNode(location.SourceSpan);
            if (syntaxNode is not ClassDeclarationSyntax classDecl)
                continue;

            var model = ctx.Compilation.GetSemanticModel(location.SourceTree!);

            foreach (var ctor in classDecl.Members.OfType<ConstructorDeclarationSyntax>())
            {
                var funcType = GetFactoryDelegateType(model, ctor);
                if (funcType is null)
                    continue;

                if (!DelegateTypeHelper.TryGetDelegateShape(funcType, out var runtimeTypes, out var returnType))
                    continue;

                if (returnType is not INamedTypeSymbol viewModel)
                    continue;

                lock (state.ViewViewModelPairs)
                {
                    state.ViewViewModelPairs.Add((classDecl, typeSymbol, viewModel, runtimeTypes, funcType));
                }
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
            ReportConstructorMatchingDiagnostics(ctx, state);

        ReportNonPreferredProviderRegistrations(ctx, state);
    }

    private static void ReportNonPreferredProviderRegistrations(CompilationAnalysisContext ctx, AnalysisState state)
    {
        if (state.Providers.Count < 2 || state.ViewViewModelPairs.Count == 0)
            return;

        var nameHint = ProviderSelection.GetPreferredProviderNameHint(ctx.Options);
        var preferred = ProviderSelection.SelectPreferredSymbol(state.Providers.Keys, nameHint);
        if (preferred is null)
            return;

        var vmfViews = new HashSet<INamedTypeSymbol>(state.ViewViewModelPairs.Select(p => p.View), SymbolEqualityComparer.Default);

        foreach (var kvp in state.Providers)
        {
            var provider = kvp.Key;
            if (SymbolEqualityComparer.Default.Equals(provider, preferred))
                continue;

            if (HasIgnoreContainerAttribute(provider))
                continue;

            var hasVmfViewReg = kvp.Value.Any(r => r.Type is not null && vmfViews.Contains(r.Type));
            if (!hasVmfViewReg)
                continue;

            var location = provider.Locations.FirstOrDefault(l => l.IsInSource) ?? provider.Locations.FirstOrDefault();
            if (location is null)
                continue;

            // Include view metadata names for semantic mass-move
            var viewsOnProvider = kvp.Value.Where(r => vmfViews.Contains(r.Type)).Select(r => r.Type.ToDisplayString()).Distinct().ToArray();
            var props = ImmutableDictionary<string, string?>.Empty.Add("sourceProvider", provider.ToDisplayString())
                                                            .Add("preferredProvider", preferred.ToDisplayString())
                                                            .Add("sourceProviderShort", provider.Name)
                                                            .Add("preferredProviderShort", preferred.Name)
                                                            .Add("viewNames", string.Join(";", viewsOnProvider));

            ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.RegistrationsOnNonPreferredProvider, location, props, provider.ToDisplayString(), preferred.ToDisplayString()));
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

            var anyMarked = candidates.Any(c => c.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == InjectionConstructorAttribute));
            if (anyMarked || !reportedAmbiguous.Add(viewModel))
                continue;

            foreach (var ctor in candidates)
            {
                foreach (var location in ctor.Locations.Where(l => l.IsInSource))
                    ctx.ReportDiagnostic(Diagnostic.Create(Diagnostics.AmbiguousCtors, location, viewModel.ToDisplayString()));
            }
        }
    }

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

    private static bool IsFactoryReturningViewModel(INamedTypeSymbol? type, INamedTypeSymbol expectedViewModel)
    {
        if (type is null)
            return false;

        if (!DelegateTypeHelper.TryGetDelegateShape(type, out _, out var returnType))
            return false;

        return returnType is INamedTypeSymbol last && SymbolEqualityComparer.Default.Equals(last, expectedViewModel);
    }

    #endregion

    #region Nested Types

    private sealed class AnalysisState
    {
        public Dictionary<INamedTypeSymbol, ImmutableArray<JabRegistrationHelper.Registration>> Providers { get; } = new(SymbolEqualityComparer.Default);

        public List<(ClassDeclarationSyntax ViewDecl, INamedTypeSymbol View, INamedTypeSymbol ViewModel, ITypeSymbol[] RuntimeTypes, INamedTypeSymbol FuncType)> ViewViewModelPairs
        {
            get;
        } = [];
    }

    #endregion
}
