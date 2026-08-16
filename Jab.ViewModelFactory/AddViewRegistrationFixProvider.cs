using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Jab.ViewModelFactory;

/// <summary>
/// Code fix provider for JVMF001 that adds a view registration to the preferred
/// service provider or module.
/// </summary>
/// <remarks>
/// Host selection uses <see cref="ProviderSelection"/>:
/// <c>[ViewModelFactoryTarget]</c>, same project, interface modules, name hint, then folder proximity.
/// Also adds the ViewModel <c>Func</c> registration and (for class hosts) partial stub when resolvable.
/// </remarks>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AddViewRegistrationFixProvider))]
[Shared]
public sealed class AddViewRegistrationFixProvider : CodeFixProvider
{
    /// <summary>The diagnostic IDs this provider can fix.</summary>
    public override ImmutableArray<string> FixableDiagnosticIds => [Diagnostics.JVMF001];

    /// <summary>Cross-document registration edits do not currently support Fix All safely.</summary>
    public override FixAllProvider? GetFixAllProvider() => null;

    /// <summary>
    /// Registers code fixes for JVMF001 by finding the preferred service provider/module
    /// and offering to add a Transient registration for the unregistered view,
    /// along with the ViewModel registration and partial method stub.
    /// </summary>
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document;
        var root = await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
            return;

        var diagnostic = context.Diagnostics.First();
        var node = root.FindNode(diagnostic.Location.SourceSpan);

        // Find the view class declaration from the diagnostic location.
        var viewClassDecl = node.FirstAncestorOrSelf<ClassDeclarationSyntax>();
        if (viewClassDecl is null)
            return;

        var semanticModel = await document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (semanticModel is null)
            return;

        var viewSymbol = semanticModel.GetDeclaredSymbol(viewClassDecl, context.CancellationToken);
        if (viewSymbol is null)
            return;

        // Find the ViewModel info from the view's constructor
        var factoryFormat = FactoryNaming.GetFormat(document.Project.AnalyzerOptions);
        var viewModelInfo = GetViewModelInfoFromView(viewClassDecl, semanticModel, factoryFormat);

        // Preferred: target > same project > interface > name hint > folder proximity
        var nameHint = ProviderSelection.GetPreferredProviderNameHint(document.Project.AnalyzerOptions);
        var providers = await ProviderSelection.CollectProvidersAsync(document.Project.Solution, nameHint, context.CancellationToken).ConfigureAwait(false);
        var preferred = ProviderSelection.SelectPreferred(providers, document.FilePath, document.Project.Id);
        if (preferred is null)
            return;

        var viewFullName = viewSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var viewShortName = viewSymbol.Name;
        var providerDisplayName = preferred.DisplayName;

        // Offer Transient as default, but also Scoped and Singleton options.
        foreach (var lifetime in new[] { "Transient", "Scoped", "Singleton" })
        {
            var title = viewModelInfo is not null ? $"Register view + ViewModel as {lifetime} in {providerDisplayName}" : $"Register view as {lifetime} in {providerDisplayName}";

            var action = CodeAction.Create(title, ct => AddViewRegistrationAsync(preferred.Document, preferred.ClassName, viewFullName, viewShortName, viewModelInfo, lifetime, ct),
                                           $"AddView{lifetime}Registration_{viewFullName}");

            context.RegisterCodeFix(action, diagnostic);
        }
    }

    /// <summary>
    /// Extracts ViewModel information from the view's constructor factory-delegate parameter.
    /// </summary>
    private static ViewModelRegistrationInfo? GetViewModelInfoFromView(ClassDeclarationSyntax viewClassDecl, SemanticModel semanticModel, string factoryFormat)
    {
        foreach (var ctor in viewClassDecl.Members.OfType<ConstructorDeclarationSyntax>())
        {
            foreach (var param in ctor.ParameterList.Parameters)
            {
                if (param.Type is null)
                    continue;

                var typeInfo = semanticModel.GetTypeInfo(param.Type);
                if (typeInfo.Type is not INamedTypeSymbol namedType)
                    continue;

                if (!DelegateTypeHelper.IsFactoryDelegateType(namedType))
                    continue;

                if (!DelegateTypeHelper.TryGetDelegateShape(namedType, out _, out var returnType))
                    continue;

                if (returnType is not INamedTypeSymbol viewModel)
                    continue;

                var factoryInfo = ViewModelFactoryInfo.Create(viewModel, namedType, factoryFormat);
                if (factoryInfo is null)
                    continue;

                return new ViewModelRegistrationInfo(viewModel.Name, factoryInfo.FuncTypeDisplay, factoryInfo.InjectedSignature, factoryInfo.FactoryName);
            }
        }

        return null;
    }

    /// <summary>
    /// Adds view (+ optional Func factory) registration to a class or interface module.
    /// Class hosts also get a partial factory stub; interface modules rely on VMF-generated static methods.
    /// </summary>
    private static async Task<Solution> AddViewRegistrationAsync(Document providerDocument, string providerTypeName, string viewFullName, string viewShortName,
                                                                 ViewModelRegistrationInfo? viewModelInfo, string lifetime, CancellationToken cancellationToken)
    {
        var root = await providerDocument.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
            return providerDocument.Project.Solution;

        var classDecl = root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault(c => c.Identifier.Text == providerTypeName);
        var ifaceDecl = root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().FirstOrDefault(c => c.Identifier.Text == providerTypeName);
        TypeDeclarationSyntax? providerDecl = classDecl ?? (TypeDeclarationSyntax?) ifaceDecl;

        if (providerDecl is null)
            return providerDocument.Project.Solution;

        var isInterface = ifaceDecl is not null;
        var useGenericAttributes = providerDocument.Project.ParseOptions is CSharpParseOptions parseOptions
                                   && parseOptions.LanguageVersion.MapSpecifiedToEffectiveVersion() >= LanguageVersion.CSharp11;

        // Build the view attribute: [Transient<ViewType>] or [Lifetime<ViewType>]
        var viewAttr = CreateLifetimeAttribute(lifetime, viewFullName, null, useGenericAttributes);

        var existingLists = providerDecl.AttributeLists;
        var insertIndex = FindInsertionIndex(existingLists);

        var viewAttrList = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(viewAttr));

        if (viewModelInfo is not null)
        {
            var viewModelAttr = CreateLifetimeAttribute(lifetime, viewModelInfo.FuncType, viewModelInfo.FactoryName, useGenericAttributes);

            viewAttrList = SyntaxFactory.AttributeList(SyntaxFactory.SeparatedList(new[] { viewAttr, viewModelAttr }));
        }

        viewAttrList = viewAttrList.WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);

        SyntaxList<AttributeListSyntax> newLists;
        if (insertIndex >= 0 && insertIndex < existingLists.Count)
            newLists = existingLists.Insert(insertIndex + 1, viewAttrList);
        else
            newLists = existingLists.Add(viewAttrList);

        TypeDeclarationSyntax updatedProvider = providerDecl.WithAttributeLists(newLists);

        // Ensure partial so VMF can emit factories (especially interface modules)
        if (!updatedProvider.Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)))
            updatedProvider = updatedProvider.AddModifiers(SyntaxFactory.Token(SyntaxKind.PartialKeyword));

        // Class hosts need a partial stub; interface modules get a full static method from the generator
        if (viewModelInfo is not null && !isInterface)
        {
            var stub = CreatePartialMethodStub(viewModelInfo);
            if (stub is not null)
                updatedProvider = updatedProvider.AddMembers(stub);
        }

        var newRoot = root.ReplaceNode(providerDecl, updatedProvider);

        return providerDocument.Project.Solution.WithDocumentSyntaxRoot(providerDocument.Id, newRoot);
    }

    private static AttributeSyntax CreateLifetimeAttribute(string lifetime, string typeName, string? factoryName, bool useGenericAttributes)
    {
        var arguments = new List<AttributeArgumentSyntax>();
        NameSyntax name;
        if (useGenericAttributes)
        {
            name = SyntaxFactory.ParseName($"global::Jab.{lifetime}<{typeName}>");
        }
        else
        {
            name = SyntaxFactory.ParseName($"global::Jab.{lifetime}");
            arguments.Add(SyntaxFactory.AttributeArgument(SyntaxFactory.TypeOfExpression(SyntaxFactory.ParseTypeName(typeName))));
        }

        if (factoryName is not null)
        {
            arguments.Add(SyntaxFactory.AttributeArgument(SyntaxFactory.NameEquals("Factory"), null,
                                                           SyntaxFactory.ParseExpression($"nameof({factoryName})")));
        }

        return arguments.Count == 0
                   ? SyntaxFactory.Attribute(name)
                   : SyntaxFactory.Attribute(name, SyntaxFactory.AttributeArgumentList(SyntaxFactory.SeparatedList(arguments)));
    }

    /// <summary>
    /// Creates a partial method stub for the ViewModel factory.
    /// </summary>
    private static MethodDeclarationSyntax? CreatePartialMethodStub(ViewModelRegistrationInfo info)
    {
        if (String.IsNullOrEmpty(info.FuncType))
            return null;

        var parameters = SyntaxFactory.ParseParameterList($"({info.InjectedSignature})");

        return SyntaxFactory.MethodDeclaration(SyntaxFactory.ParseTypeName(info.FuncType), info.FactoryName)
                            .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PublicKeyword), SyntaxFactory.Token(SyntaxKind.StaticKeyword),
                                                                   SyntaxFactory.Token(SyntaxKind.PartialKeyword)))
                            .WithParameterList(parameters)
                            .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
    }

    /// <summary>
    /// Finds the best index to insert a new view registration attribute.
    /// Prefers inserting after the last lifetime attribute without a Factory argument.
    /// </summary>
    private static int FindInsertionIndex(SyntaxList<AttributeListSyntax> lists)
    {
        var lastViewAttrIndex = -1;

        for (var i = 0; i < lists.Count; i++)
        {
            var list = lists[i];
            foreach (var attr in list.Attributes)
            {
                var name = attr.Name.ToString();
                var isLifetime = name.Contains("Transient") || name.Contains("Scoped") || name.Contains("Singleton");
                var hasFactory = attr.ArgumentList?.Arguments.Any(arg => arg.NameEquals?.Name.Identifier.Text == "Factory") == true;

                if (isLifetime && !hasFactory)
                    lastViewAttrIndex = i;
            }
        }

        return lastViewAttrIndex;
    }

    #region Nested Type: ViewModelRegistrationInfo

    #region Helper Types

    /// <summary>
    /// Information needed to register a ViewModel.
    /// </summary>
    private sealed class ViewModelRegistrationInfo
    {
        public ViewModelRegistrationInfo(string viewModelShortName, string funcType, string injectedSignature, string factoryName)
        {
            ViewModelShortName = viewModelShortName;
            FuncType = funcType;
            InjectedSignature = injectedSignature;
            FactoryName = factoryName;
        }

        public string FactoryName { get; }

        public string FuncType { get; }

        public string InjectedSignature { get; }

        public string ViewModelShortName { get; }
    }

    #endregion

    #endregion
}
