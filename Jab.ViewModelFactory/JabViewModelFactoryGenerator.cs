using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Jab.ViewModelFactory;

/// <summary>
/// Incremental source generator that emits factory methods for ViewModels.
/// </summary>
/// <remarks>
/// <para>
/// This generator discovers classes with constructors that request a <c>Func&lt;..., TViewModel&gt;</c>
/// parameter and emits factory methods in the Jab service provider partial class.
/// </para>
/// <para>
/// For a view constructor like <c>MainView(Func&lt;MainViewModel&gt; factory)</c>, the generator
/// produces a factory method that returns a <c>Func</c> delegate:
/// </para>
/// <code>
/// public static Func&lt;MainViewModel&gt; CreateMainViewModel(IService dep)
///     =&gt; () =&gt; new MainViewModel(dep);
/// </code>
/// <para>
/// For views with runtime parameters like <c>DetailView(Func&lt;Guid, DetailViewModel&gt; factory)</c>:
/// </para>
/// <code>
/// public static Func&lt;Guid, DetailViewModel&gt; CreateDetailViewModel(IService dep)
///     =&gt; (Guid a0) =&gt; new DetailViewModel(a0, dep);
/// </code>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class JabViewModelFactoryGenerator : IIncrementalGenerator
{
    #region Implementation of IIncrementalGenerator

    #region IIncrementalGenerator

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Emit public attributes into the compilation (analyzer-only package has no lib/)
        context.RegisterPostInitializationOutput(static ctx => ctx.AddSource("Jab.ViewModelFactory.Attributes.g.cs", AttributeSource));

        // Step 1: Partial class providers/modules and partial interface modules (Jab ServiceProviderModule)
        var classContainers = context.SyntaxProvider.CreateSyntaxProvider(static (node, _) => node is ClassDeclarationSyntax, static (ctx, _) => ExtractClassContainerInfo(ctx))
                                     .Where(static x => x is not null).Select(static (x, _) => x!);

        var interfaceContainers = context.SyntaxProvider
                                         .CreateSyntaxProvider(static (node, _) => node is InterfaceDeclarationSyntax, static (ctx, _) => ExtractInterfaceContainerInfo(ctx))
                                         .Where(static x => x is not null).Select(static (x, _) => x!);

        var containers = classContainers.Collect().Combine(interfaceContainers.Collect()).Select(static (pair, _) => pair.Left.AddRange(pair.Right));

        // Step 2: Find all constructors requesting factory delegate parameters
        var factoryRequests = context.SyntaxProvider.CreateSyntaxProvider(static (node, _) => node is ConstructorDeclarationSyntax, static (ctx, _) => ExtractViewSpecs(ctx))
                                     .Where(static s => s is not null).Select(static (s, _) => s!);

        // Step 3: Factory name format from MSBuild
        var factoryFormat = context.AnalyzerConfigOptionsProvider.Select(static (opts, _) => FactoryNaming.GetFormat(opts));

        // Step 4: Emit into each container for views registered locally on that type
        var combined = containers.Combine(factoryRequests.Collect()).Combine(factoryFormat);
        context.RegisterSourceOutput(combined, static (ctx, data) => EmitFactoryMethods(ctx, data.Left.Left, data.Left.Right, data.Right));
    }

    #endregion

    #endregion

    #region Type Formatting

    /// <summary>
    /// Formats a type symbol using Jab's naming convention.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><description><c>System.*</c> types retain the <c>global::</c> prefix (e.g., <c>global::System.Guid</c>)</description></item>
    /// <item><description>Other types use fully qualified names without <c>global::</c> (e.g., <c>MyApp.ViewModels.MainViewModel</c>)</description></item>
    /// </list>
    /// </remarks>
    private static string FormatType(ITypeSymbol type)
    {
        var fullyQualified = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        return fullyQualified;
    }

    #endregion

    #region Constants

    private const string ServiceProviderAttribute = "Jab.ServiceProviderAttribute";
    private const string ServiceProviderModuleAttribute = "Jab.ServiceProviderModuleAttribute";
    private const string InjectionConstructorAttribute = "Jab.ViewModelFactory.InjectionConstructorAttribute";
    private const string IgnoreViewModelFactoryAttribute = "Jab.ViewModelFactory.IgnoreViewModelFactoryAttribute";
    private const string IgnoreViewModelFactoryContainerAttribute = "Jab.ViewModelFactory.IgnoreViewModelFactoryContainerAttribute";

    /// <summary>
    /// Attribute types shipped via generated source so consumers can reference them
    /// when the package is consumed as analyzer-only (no <c>lib/</c> assembly).
    /// </summary>
    private const string AttributeSource = """
                                           // <auto-generated/>
                                           #nullable enable

                                           namespace Jab.ViewModelFactory
                                           {

                                           /// <summary>
                                           /// Marks a constructor as the preferred injection target when multiple
                                           /// constructors match the runtime parameter prefix for ViewModel creation.
                                           /// </summary>
                                           /// <remarks>
                                           /// When a ViewModel has multiple public constructors that could match the
                                           /// <c>Func&lt;T1, ..., TN, ViewModel&gt;</c> signature, use this attribute
                                           /// to indicate which constructor should be used by the generated factory.
                                           /// </remarks>
                                           [global::System.AttributeUsage(global::System.AttributeTargets.Constructor)]
                                           public sealed class InjectionConstructorAttribute : global::System.Attribute
                                           {
                                           }

                                           /// <summary>
                                           /// Excludes a view (or a specific constructor / <c>Func&lt;...&gt;</c> parameter) from
                                           /// Jab.ViewModelFactory discovery, factory generation, and JVMF001/JVMF002 diagnostics.
                                           /// </summary>
                                           /// <remarks>
                                           /// Apply to a view class to skip it entirely, to a constructor to skip that constructor's
                                           /// factory parameters, or to a single <c>Func&lt;..., TViewModel&gt;</c> parameter.
                                           /// Use for intentional exceptions (e.g. shells created with <c>new()</c>) without removing the package.
                                           /// </remarks>
                                           [global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Constructor | global::System.AttributeTargets.Parameter, AllowMultiple = false)]
                                           public sealed class IgnoreViewModelFactoryAttribute : global::System.Attribute
                                           {
                                           }

                                           /// <summary>
                                           /// Prevents Jab.ViewModelFactory from emitting factory methods into a
                                           /// <c>[ServiceProvider]</c> or <c>[ServiceProviderModule]</c> type.
                                           /// </summary>
                                           /// <remarks>
                                           /// Skip factory emission and preferred-host selection for this provider/module
                                           /// (class or interface).
                                           /// </remarks>
                                           [global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Interface, AllowMultiple = false)]
                                           public sealed class IgnoreViewModelFactoryContainerAttribute : global::System.Attribute
                                           {
                                           }

                                           /// <summary>
                                           /// Marks a <c>[ServiceProvider]</c> or <c>[ServiceProviderModule]</c> as the preferred
                                           /// target for Jab.ViewModelFactory registrations (and class-host stubs).
                                           /// </summary>
                                           /// <remarks>
                                           /// When multiple hosts exist, code fixes prefer this attribute, then interface modules,
                                           /// then the configured name hint (default <c>UI</c>), then folder proximity.
                                           /// </remarks>
                                           [global::System.AttributeUsage(global::System.AttributeTargets.Class | global::System.AttributeTargets.Interface, AllowMultiple = false)]
                                           public sealed class ViewModelFactoryTargetAttribute : global::System.Attribute
                                           {
                                           }
                                           }
                                           """;

    #endregion

    #region Source Emission

    /// <summary>
    /// Emits factory methods for each container for views registered <em>locally</em> on that type.
    /// Class and interface hosts: <c>public static partial</c> implementations (user provides stubs).
    /// </summary>
    private static void EmitFactoryMethods(SourceProductionContext context, ImmutableArray<ContainerInfo> containers, ImmutableArray<ViewSpecGroup> specGroups,
                                           string factoryNameFormat)
    {
        var specs = specGroups.SelectMany(g => g.Specs).ToImmutableArray();
        if (containers.Length == 0 || specs.Length == 0)
            return;

        // Partial types yield one syntax node per file; keep one ContainerInfo per type (prefer richest local regs).
        var uniqueContainers = new Dictionary<string, ContainerInfo>(StringComparer.Ordinal);
        foreach (var container in containers)
        {
            if (!uniqueContainers.TryGetValue(container.HintName, out var existing) || container.RegisteredTypeNames.Count > existing.RegisteredTypeNames.Count)
                uniqueContainers[container.HintName] = container;
        }

        foreach (var container in uniqueContainers.Values)
        {
            var candidates = new List<(string FactoryName, ViewSpec Spec)>();
            foreach (var spec in specs)
            {
                if (!container.RegisteredTypeNames.Contains(spec.ViewMetadataName))
                    continue;

                var factoryName = FactoryNaming.FormatFactoryName(factoryNameFormat, spec.ViewModelShortName);

                // Class and interface hosts both need a user-visible partial stub so Jab can resolve Factory=nameof.
                if (!container.FactoryMethodKeys.Contains(spec.GetFactoryMethodKey(factoryName)))
                    continue;

                candidates.Add((factoryName, spec));
            }

            var uniqueSpecs = candidates.GroupBy(x => x.Spec.GetCallableMethodKey(x.FactoryName), StringComparer.Ordinal)
                                        .Where(g => g.Select(x => x.Spec.GetFactoryMethodKey(x.FactoryName)).Distinct(StringComparer.Ordinal).Count() == 1)
                                        .Select(g => g.First().Spec).ToList();

            if (uniqueSpecs.Count == 0)
                continue;

            var source = GenerateFactorySource(container, uniqueSpecs, factoryNameFormat);
            context.AddSource($"{SanitizeHintName(container.HintName)}.ViewModelFactories.g.cs", source);
        }
    }

    private static string SanitizeHintName(string hintName) => hintName.Replace('/', '_').Replace('\\', '_').Replace(':', '_');

    /// <summary>
    /// Generates factory method source for a class or interface container.
    /// </summary>
    private static string GenerateFactorySource(ContainerInfo container, IEnumerable<ViewSpec> specs, string factoryNameFormat)
    {
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        sb.AppendLine("using System;");
        sb.AppendLine();

        if (!String.IsNullOrEmpty(container.Namespace))
        {
            sb.Append("namespace ").Append(container.Namespace).AppendLine();
            sb.AppendLine("{");
            sb.AppendLine();
        }

        // Both hosts emit partial implementations. User code must declare matching partial stubs
        // so Jab (same compilation) can resolve Factory = nameof(...) — generators cannot see each other.
        var typeKeyword = container.IsInterface ? "interface" : "class";
        var methodModifiers = "public static partial";

        sb.Append(container.Accessibility).Append(' ');
        if (container.IsStatic)
            sb.Append("static ");
        sb.Append("partial ").Append(typeKeyword).Append(' ').AppendLine(container.TypeName);
        sb.AppendLine("{");

        var specList = specs as IList<ViewSpec> ?? specs.ToList();
        for (var i = 0; i < specList.Count; i++)
        {
            var spec = specList[i];
            var factoryName = FactoryNaming.FormatFactoryName(factoryNameFormat, spec.ViewModelShortName);

            sb.Append("    /// <summary>Factory method for <see cref=\"").Append(spec.ViewModelDisplayName).AppendLine("\"/>.</summary>");
            sb.Append("    ").Append(methodModifiers).Append(' ').Append(spec.FuncReturnType).Append(' ').Append(factoryName).Append('(').Append(spec.InjectedSignature)
              .AppendLine(")");
            sb.AppendLine("    {");
            sb.Append("        return ").Append(spec.LambdaSignature).Append(" => new ").Append(spec.ViewModelFullName).Append('(').Append(spec.CtorCallArgs).AppendLine(");");
            sb.AppendLine("    }");

            if (i < specList.Count - 1)
                sb.AppendLine();
        }

        sb.AppendLine("}");
        if (!String.IsNullOrEmpty(container.Namespace))
            sb.AppendLine("}");
        return sb.ToString();
    }

    #endregion

    #region Container Discovery

    /// <summary>
    /// Partial class <c>[ServiceProvider]</c> / <c>[ServiceProviderModule]</c> emission host.
    /// </summary>
    private static ContainerInfo? ExtractClassContainerInfo(GeneratorSyntaxContext context)
    {
        var classDecl = (ClassDeclarationSyntax) context.Node;
        var symbol = context.SemanticModel.GetDeclaredSymbol(classDecl);
        if (symbol is null || symbol.TypeKind != TypeKind.Class)
            return null;

        if (!HasAttribute(symbol, ServiceProviderAttribute) && !HasAttribute(symbol, ServiceProviderModuleAttribute))
            return null;

        if (HasAttribute(symbol, IgnoreViewModelFactoryContainerAttribute))
            return null;

        if (!classDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
            return null;

        if (symbol.ContainingType is not null || symbol.Arity != 0)
            return null;

        return CreateContainerInfo(symbol, false);
    }

    /// <summary>
    /// Partial interface <c>[ServiceProviderModule]</c> — Jab modules; factories are partial implementations.
    /// Requires C# 11+ and a DIM-capable runtime; otherwise skipped (class hosts only).
    /// </summary>
    private static ContainerInfo? ExtractInterfaceContainerInfo(GeneratorSyntaxContext context)
    {
        var ifaceDecl = (InterfaceDeclarationSyntax) context.Node;
        var symbol = context.SemanticModel.GetDeclaredSymbol(ifaceDecl);
        if (symbol is null || symbol.TypeKind != TypeKind.Interface)
            return null;

        // Jab modules are interfaces; root providers are classes
        if (!HasAttribute(symbol, ServiceProviderModuleAttribute) && !HasAttribute(symbol, ServiceProviderAttribute))
            return null;

        if (HasAttribute(symbol, IgnoreViewModelFactoryContainerAttribute))
            return null;

        if (!ifaceDecl.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
            return null;

        if (symbol.ContainingType is not null || symbol.Arity != 0)
            return null;

        if (!InterfaceHostSupport.IsSupported(context.SemanticModel.Compilation, ifaceDecl.SyntaxTree))
            return null;

        return CreateContainerInfo(symbol, true);
    }

    private static ContainerInfo CreateContainerInfo(INamedTypeSymbol symbol, bool isInterface)
    {
        var ns = symbol.ContainingNamespace?.IsGlobalNamespace == false ? symbol.ContainingNamespace.ToDisplayString() : null;
        var hintName = String.IsNullOrEmpty(ns) ? symbol.Name : $"{ns}.{symbol.Name}";
        var accessibility = symbol.DeclaredAccessibility == Accessibility.Public ? "public" : "internal";

        // Local registrations only — imported module views emit on the module, not duplicated on the host
        var registered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var reg in JabRegistrationHelper.ExtractRegistrations(symbol))
            registered.Add(reg.Type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));

        var methodKeys = symbol.GetMembers().OfType<IMethodSymbol>().Where(m => m.IsPartialDefinition).Select(CreateMethodKey).ToImmutableArray();
        return new ContainerInfo(ns, symbol.Name, hintName, registered.ToImmutableArray(), methodKeys, accessibility, symbol.IsStatic, isInterface);
    }

    private static string CreateMethodKey(IMethodSymbol method) => CreateMethodKey(method.Name, method.ReturnType, method.Parameters);

    private static string CreateMethodKey(string name, ITypeSymbol returnType, IEnumerable<IParameterSymbol> parameters)
    {
        var parameterText = String.Join(",", parameters.Select(p => $"{p.RefKind}:{p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}"));
        return $"{name}|{returnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}|{parameterText}";
    }

    /// <summary>
    /// Checks if the symbol has an attribute with the specified full name.
    /// </summary>
    private static bool HasAttribute(ISymbol symbol, string attributeFullName)
    {
        return symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attributeFullName);
    }

    #endregion

    #region Factory Discovery

    /// <summary>
    /// Extracts a <see cref="ViewSpec" /> from a constructor that requests a factory delegate parameter.
    /// Supports <c>System.Func&lt;...&gt;</c> and custom delegate types.
    /// </summary>
    private static ViewSpecGroup? ExtractViewSpecs(GeneratorSyntaxContext context)
    {
        var ctor = (ConstructorDeclarationSyntax) context.Node;
        if (ctor.ParameterList.Parameters.Count == 0)
            return null;

        var model = context.SemanticModel;
        var ctorSymbol = model.GetDeclaredSymbol(ctor);
        if (ctorSymbol is null)
            return null;

        // Class-level or constructor-level ignore
        if (HasAttribute(ctorSymbol.ContainingType, IgnoreViewModelFactoryAttribute) || HasAttribute(ctorSymbol, IgnoreViewModelFactoryAttribute))
            return null;

        var viewType = ctorSymbol.ContainingType;
        if (viewType is null)
            return null;

        var specs = ImmutableArray.CreateBuilder<ViewSpec>();
        for (var i = 0; i < ctor.ParameterList.Parameters.Count; i++)
        {
            var param = ctor.ParameterList.Parameters[i];
            if (param.Type is null)
                continue;

            if (i < ctorSymbol.Parameters.Length && HasAttribute(ctorSymbol.Parameters[i], IgnoreViewModelFactoryAttribute))
                continue;

            var typeInfo = model.GetTypeInfo(param.Type);
            if (typeInfo.ConvertedType is not INamedTypeSymbol delegateType || !DelegateTypeHelper.IsFactoryDelegateType(delegateType))
                continue;

            if (!DelegateTypeHelper.TryGetDelegateShape(delegateType, out var runtimeTypes, out var returnType) || returnType is not INamedTypeSymbol viewModel)
                continue;

            var ctorResult = SelectViewModelConstructor(viewModel, runtimeTypes);
            if (ctorResult.Error is null)
                specs.Add(BuildViewSpec(viewType, viewModel, runtimeTypes, ctorResult.InjectedParams, delegateType));
        }

        return specs.Count == 0 ? null : new ViewSpecGroup(specs.ToImmutable());
    }

    /// <summary>
    /// Selects the best ViewModel constructor matching the runtime parameter prefix.
    /// Prefers constructors marked with <c>[InjectionConstructor]</c>.
    /// </summary>
    private static (ImmutableArray<IParameterSymbol> InjectedParams, Diagnostic? Error) SelectViewModelConstructor(INamedTypeSymbol viewModel, ITypeSymbol[] runtimeTypes)
    {
        // Find all public constructors where first N params match the runtime types
        var candidates = viewModel.InstanceConstructors.Where(c => c.DeclaredAccessibility == Accessibility.Public).Where(c => c.Parameters.Length >= runtimeTypes.Length)
                                  .Where(c => ParameterPrefixMatches(c, runtimeTypes)).ToArray();

        if (candidates.Length == 0)
        {
            var error = Diagnostic.Create(Diagnostics.NoMatchingCtor, viewModel.Locations.FirstOrDefault(), viewModel.ToDisplayString(), runtimeTypes.Length);
            return (default(ImmutableArray<IParameterSymbol>), error);
        }

        // Prefer constructor marked with [InjectionConstructor]
        var preferred = candidates.Where(c => c.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == InjectionConstructorAttribute)).ToArray();

        var chosen = preferred.Length == 1 ? preferred[0] :
            preferred.Length == 0 && candidates.Length == 1 ? candidates[0] : null;

        if (chosen is null)
        {
            var error = Diagnostic.Create(Diagnostics.AmbiguousCtors, viewModel.Locations.FirstOrDefault(), viewModel.ToDisplayString());
            return (default(ImmutableArray<IParameterSymbol>), error);
        }

        // Return the injected parameters (those after the runtime prefix)
        var injected = chosen.Parameters.Skip(runtimeTypes.Length).ToImmutableArray();
        return (injected, null);
    }

    /// <summary>
    /// Checks if the first N parameters of the constructor match the runtime types.
    /// </summary>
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
    /// Builds a <see cref="ViewSpec" /> from the analyzed constructor information.
    /// </summary>
    private static ViewSpec BuildViewSpec(INamedTypeSymbol viewType, INamedTypeSymbol viewModel, ITypeSymbol[] runtimeTypes, ImmutableArray<IParameterSymbol> injectedParams,
                                          INamedTypeSymbol delegateType)
    {
        var runtimeSigParts = new List<string>(runtimeTypes.Length);
        var callParts = new List<string>(runtimeTypes.Length + injectedParams.Length);
        var injectedSigParts = new List<string>(injectedParams.Length);

        for (var i = 0; i < runtimeTypes.Length; i++)
        {
            var typeName = FormatType(runtimeTypes[i]);
            runtimeSigParts.Add($"{typeName} a{i}");
            callParts.Add($"a{i}");
        }

        for (var j = 0; j < injectedParams.Length; j++)
        {
            var typeName = FormatType(injectedParams[j].Type);
            injectedSigParts.Add($"{typeName} d{j}");
            callParts.Add($"d{j}");
        }

        // Return type: System.Func<...> or custom delegate type name
        string funcReturnType;
        if (DelegateTypeHelper.IsSystemFunc(delegateType))
        {
            var funcTypeArgs = runtimeTypes.Select(FormatType).ToList();
            funcTypeArgs.Add(FormatType(viewModel));
            funcReturnType = $"global::System.Func<{String.Join(", ", funcTypeArgs)}>";
        }
        else
            funcReturnType = FormatType(delegateType);

        var lambdaSig = runtimeSigParts.Count == 0 ? "()" : $"({String.Join(", ", runtimeSigParts)})";

        return new ViewSpec(viewType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), viewModel.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
                            viewModel.ToDisplayString(), FormatType(viewModel), viewModel.Name, String.Join(", ", injectedSigParts), String.Join(", ", callParts), funcReturnType,
                            lambdaSig, delegateType, injectedParams);
    }

    #endregion

    #region Nested Types

    /// <summary>
    /// Information about a Jab service provider/module container (class or interface).
    /// </summary>
    private sealed class ContainerInfo
    {
        public ContainerInfo(string? ns, string typeName, string hintName, ImmutableArray<string> registeredTypeNames, ImmutableArray<string> factoryMethodKeys,
                             string accessibility, bool isStatic, bool isInterface)
        {
            Namespace = ns;
            TypeName = typeName;
            HintName = hintName;
            RegisteredTypeNames = new HashSet<string>(registeredTypeNames, StringComparer.Ordinal);
            FactoryMethodKeys = new HashSet<string>(factoryMethodKeys, StringComparer.Ordinal);
            Accessibility = accessibility;
            IsStatic = isStatic;
            IsInterface = isInterface;
        }

        public string Accessibility { get; }

        public HashSet<string> FactoryMethodKeys { get; }

        /// <summary>A unique hint name for the generated file.</summary>
        public string HintName { get; }

        /// <summary>True when emission target is a partial interface module.</summary>
        public bool IsInterface { get; }

        public bool IsStatic { get; }

        /// <summary>The namespace of the container, or null if global.</summary>
        public string? Namespace { get; }

        /// <summary>Metadata names of types registered locally on this container.</summary>
        public HashSet<string> RegisteredTypeNames { get; }

        /// <summary>The type name of the container.</summary>
        public string TypeName { get; }
    }

    /// <summary>
    /// Specification for a ViewModel factory method to be generated.
    /// </summary>
    private sealed class ViewSpec
    {
        public ViewSpec(string viewMetadataName, string viewModelMetadataName, string viewModelDisplayName, string viewModelFullName, string viewModelShortName,
                        string injectedSignature, string ctorCallArgs, string funcReturnType, string lambdaSignature, INamedTypeSymbol delegateType,
                        ImmutableArray<IParameterSymbol> injectedParams)
        {
            ViewMetadataName = viewMetadataName;
            ViewModelMetadataName = viewModelMetadataName;
            ViewModelDisplayName = viewModelDisplayName;
            ViewModelFullName = viewModelFullName;
            ViewModelShortName = viewModelShortName;
            InjectedSignature = injectedSignature;
            CtorCallArgs = ctorCallArgs;
            FuncReturnType = funcReturnType;
            LambdaSignature = lambdaSignature;
            DelegateType = delegateType;
            InjectedParams = injectedParams;
        }

        /// <summary>Arguments to pass to the ViewModel constructor.</summary>
        public string CtorCallArgs { get; }

        public INamedTypeSymbol DelegateType { get; }

        /// <summary>Return type of the factory (Func&lt;...&gt; or custom delegate).</summary>
        public string FuncReturnType { get; }

        public ImmutableArray<IParameterSymbol> InjectedParams { get; }

        /// <summary>Parameters for the factory method (DI-injected dependencies).</summary>
        public string InjectedSignature { get; }

        /// <summary>Lambda parameter signature (e.g., "(global::System.Guid a0)").</summary>
        public string LambdaSignature { get; }

        /// <summary>Stable identifier for the view type (for registration matching).</summary>
        public string ViewMetadataName { get; }

        /// <summary>Human-readable ViewModel name for comments.</summary>
        public string ViewModelDisplayName { get; }

        /// <summary>Fully qualified ViewModel name for code generation.</summary>
        public string ViewModelFullName { get; }

        /// <summary>Stable identifier for deduplication (metadata name).</summary>
        public string ViewModelMetadataName { get; }

        /// <summary>Short ViewModel type name for factory naming.</summary>
        public string ViewModelShortName { get; }

        public string GetFactoryMethodKey(string factoryName) => CreateMethodKey(factoryName, DelegateType, InjectedParams);

        public string GetCallableMethodKey(string factoryName)
            => $"{factoryName}|{String.Join(",", InjectedParams.Select(p => $"{p.RefKind}:{p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}"))}";
    }

    private sealed class ViewSpecGroup
    {
        public ViewSpecGroup(ImmutableArray<ViewSpec> specs)
        {
            Specs = specs;
        }

        public ImmutableArray<ViewSpec> Specs { get; }
    }

    #endregion
}
