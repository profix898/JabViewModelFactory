using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Jab.ViewModelFactory;

/// <summary>
/// Centralized information about a ViewModel factory method.
/// Used by both the analyzer and code fix to ensure consistency.
/// </summary>
internal sealed class ViewModelFactoryInfo
{
    private const string InjectionConstructorAttribute = "Jab.ViewModelFactory.InjectionConstructorAttribute";

    private ViewModelFactoryInfo(INamedTypeSymbol viewModel, INamedTypeSymbol funcType, string factoryName, ImmutableArray<ITypeSymbol> runtimeTypes,
                                 ImmutableArray<IParameterSymbol> injectedParams, string funcTypeDisplay, string injectedSignature)
    {
        ViewModel = viewModel;
        FuncType = funcType;
        FactoryName = factoryName;
        RuntimeTypes = runtimeTypes;
        InjectedParams = injectedParams;
        FuncTypeDisplay = funcTypeDisplay;
        InjectedSignature = injectedSignature;
    }

    /// <summary>The factory method name (e.g., CreateMainViewModel).</summary>
    public string FactoryName { get; }

    /// <summary>The factory delegate type (Func&lt;...&gt; or custom delegate).</summary>
    public INamedTypeSymbol FuncType { get; }

    /// <summary>The factory delegate type as a display string for attributes.</summary>
    public string FuncTypeDisplay { get; }

    /// <summary>Injected parameters from the ViewModel constructor (after runtime params).</summary>
    public ImmutableArray<IParameterSymbol> InjectedParams { get; }

    /// <summary>The injected parameter signature for the factory method (e.g., "ApiClient d0, ILogger d1").</summary>
    public string InjectedSignature { get; }

    /// <summary>Runtime types passed to the factory delegate.</summary>
    public ImmutableArray<ITypeSymbol> RuntimeTypes { get; }

    /// <summary>The ViewModel type.</summary>
    public INamedTypeSymbol ViewModel { get; }

    /// <summary>
    /// Creates factory info from a ViewModel and its factory delegate type.
    /// Returns null if the ViewModel constructor cannot be resolved.
    /// </summary>
    /// <param name="viewModel">ViewModel type (return type of the delegate).</param>
    /// <param name="funcType">Func&lt;...&gt; or custom delegate type.</param>
    /// <param name="factoryNameFormat">Optional format; default <c>Create{ViewModel}</c>.</param>
    public static ViewModelFactoryInfo? Create(INamedTypeSymbol viewModel, INamedTypeSymbol funcType, string? factoryNameFormat = null)
    {
        if (viewModel is null || funcType is null)
            return null;

        if (!DelegateTypeHelper.TryGetDelegateShape(funcType, out var runtimeArr, out var returnType))
            return null;

        if (returnType is not INamedTypeSymbol returnedVm || !SymbolEqualityComparer.Default.Equals(returnedVm, viewModel))
        {
            // Allow caller to pass viewModel separately; prefer shape return type if it matches
            if (returnType is INamedTypeSymbol rt)
                viewModel = rt;
        }

        var runtimeTypes = runtimeArr.ToImmutableArray();

        var injectedParams = GetInjectedParameters(viewModel, runtimeTypes);
        if (injectedParams.IsDefault)
            return null;

        var factoryName = FactoryNaming.CreateFactoryName(viewModel.Name, factoryNameFormat);
        var funcTypeDisplay = funcType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        var injectedSigParts = new List<string>(injectedParams.Length);
        for (var i = 0; i < injectedParams.Length; i++)
        {
            var typeName = FormatType(injectedParams[i].Type);
            injectedSigParts.Add($"{typeName} d{i}");
        }
        var injectedSignature = String.Join(", ", injectedSigParts);

        return new ViewModelFactoryInfo(viewModel, funcType, factoryName, runtimeTypes, injectedParams, funcTypeDisplay, injectedSignature);
    }

    private static ImmutableArray<IParameterSymbol> GetInjectedParameters(INamedTypeSymbol viewModel, ImmutableArray<ITypeSymbol> runtimeTypes)
    {
        var candidates = viewModel.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public)
                                  .Where(c => c.Parameters.Length >= runtimeTypes.Length)
                                  .Where(c => ParameterPrefixMatches(c, runtimeTypes)).ToArray();

        if (candidates.Length == 0)
            return default(ImmutableArray<IParameterSymbol>);

        var preferred = candidates.Where(c => c.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == InjectionConstructorAttribute)).ToArray();
        var chosen = preferred.Length == 1 ? preferred[0] : preferred.Length == 0 && candidates.Length == 1 ? candidates[0] : null;
        if (chosen is null)
            return default(ImmutableArray<IParameterSymbol>);

        return chosen.Parameters.Skip(runtimeTypes.Length).ToImmutableArray();
    }

    private static bool ParameterPrefixMatches(IMethodSymbol ctor, ImmutableArray<ITypeSymbol> runtimeTypes)
    {
        for (var i = 0; i < runtimeTypes.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(runtimeTypes[i], ctor.Parameters[i].Type))
                return false;
        }
        return true;
    }

    private static string FormatType(ITypeSymbol type)
    {
        return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    /// <summary>
    /// Checks if a method symbol matches this factory's expected signature.
    /// Class hosts use partial definitions; interface modules use concrete static methods (Jab calls them directly).
    /// </summary>
    public bool MatchesMethod(IMethodSymbol method)
    {
        if (method.Name != FactoryName)
            return false;

        if (!method.IsStatic)
            return false;

        if (method.DeclaredAccessibility != Accessibility.Public || method.Arity != 0 || method.RefKind != RefKind.None)
            return false;

        // Class: user-written partial stub. Interface: generated (or hand-written) concrete static method.
        var onInterface = method.ContainingType?.TypeKind == TypeKind.Interface;
        if (!onInterface && !method.IsPartialDefinition)
            return false;

        if (method.Parameters.Length != InjectedParams.Length)
            return false;

        for (var i = 0; i < InjectedParams.Length; i++)
        {
            if (method.Parameters[i].RefKind != InjectedParams[i].RefKind
                || !SymbolEqualityComparer.Default.Equals(method.Parameters[i].Type, InjectedParams[i].Type))
                return false;
        }

        if (!SymbolEqualityComparer.Default.Equals(method.ReturnType, FuncType))
            return false;

        return true;
    }

    /// <summary>
    /// Serializes runtime types to a comma-separated string for diagnostic properties.
    /// </summary>
    public string GetRuntimeTypesString()
    {
        return RuntimeTypes.Length > 0 ? String.Join(",", RuntimeTypes.Select(t => t.ToDisplayString())) : "";
    }
}
