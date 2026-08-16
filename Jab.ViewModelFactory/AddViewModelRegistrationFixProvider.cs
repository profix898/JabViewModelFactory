using System;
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
/// Adds the missing factory-delegate registration and, for class hosts, the matching partial method definition.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AddViewModelRegistrationFixProvider))]
[Shared]
public sealed class AddViewModelRegistrationFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [Diagnostics.JVMF002];

    /// <inheritdoc />
    public override FixAllProvider? GetFixAllProvider() => null;

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var diagnostic = context.Diagnostics.First();
        var properties = diagnostic.Properties;
        if (!properties.TryGetValue("viewModelName", out var viewModelFull) || String.IsNullOrWhiteSpace(viewModelFull))
            return;

        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null || model is null)
            return;

        var node = root.FindNode(diagnostic.Location.SourceSpan);
        var container = node.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (container is null)
            return;

        if (container is InterfaceDeclarationSyntax && !InterfaceHostSupport.IsSupported(model.Compilation, container.SyntaxTree))
            return;

        var viewModelShort = properties.TryGetValue("viewModelShort", out var shortName) && !String.IsNullOrWhiteSpace(shortName)
                                 ? shortName!
                                 : viewModelFull!.Split('.').Last();
        var funcType = properties.TryGetValue("funcType", out var ft) && !String.IsNullOrWhiteSpace(ft)
                           ? ft!
                           : $"global::System.Func<{viewModelFull}>";
        var injectedSignature = properties.TryGetValue("injectedSignature", out var sig) ? sig ?? "" : "";
        var factoryFormat = FactoryNaming.GetFormat(context.Document.Project.AnalyzerOptions);
        var factoryName = properties.TryGetValue("factoryName", out var fn) && !String.IsNullOrWhiteSpace(fn)
                              ? fn!
                              : FactoryNaming.CreateFactoryName(viewModelShort, factoryFormat);
        var hasAttribute = properties.TryGetValue("hasAttribute", out var ha) && ha == "True";
        var hasStub = properties.TryGetValue("hasStub", out var hs) && hs == "True";
        var useGenericAttributes = context.Document.Project.ParseOptions is CSharpParseOptions parseOptions
                                   && parseOptions.LanguageVersion.MapSpecifiedToEffectiveVersion() >= LanguageVersion.CSharp11;

        var lifetimes = new[] { "Transient", "Scoped", "Singleton" };
        if (properties.TryGetValue("viewLifetime", out var viewLifetime) && lifetimes.Contains(viewLifetime))
            lifetimes = [viewLifetime!, ..lifetimes.Where(l => l != viewLifetime)];

        foreach (var lifetime in lifetimes)
        {
            context.RegisterCodeFix(CodeAction.Create($"Add {lifetime} ViewModel registration",
                                                       ct => InsertAsync(context.Document, diagnostic.Location, funcType, viewModelShort, factoryName,
                                                                         injectedSignature, lifetime, hasAttribute, hasStub, useGenericAttributes, ct),
                                                       $"Add{lifetime}ViewModelRegistration"), diagnostic);
        }
    }

    private static async Task<Document> InsertAsync(Document document, Location location, string funcType, string viewModelShort, string factoryName,
                                                    string injectedSignature, string lifetime, bool hasAttribute, bool hasStub,
                                                    bool useGenericAttributes, CancellationToken cancellationToken)
    {
        var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (root is null)
            return document;

        var node = root.FindNode(location.SourceSpan);
        var container = node.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (container is null)
            return document;

        var updated = container;
        if (!hasAttribute)
        {
            AttributeSyntax attribute;
            var factoryArgument = SyntaxFactory.AttributeArgument(SyntaxFactory.NameEquals("Factory"), null,
                                                                  SyntaxFactory.ParseExpression($"nameof({factoryName})"));
            if (useGenericAttributes)
            {
                attribute = SyntaxFactory.Attribute(SyntaxFactory.ParseName($"global::Jab.{lifetime}<{funcType}>"),
                                                    SyntaxFactory.AttributeArgumentList(SyntaxFactory.SingletonSeparatedList(factoryArgument)));
            }
            else
            {
                var typeArgument = SyntaxFactory.AttributeArgument(SyntaxFactory.TypeOfExpression(SyntaxFactory.ParseTypeName(funcType)));
                attribute = SyntaxFactory.Attribute(SyntaxFactory.ParseName($"global::Jab.{lifetime}"),
                                                    SyntaxFactory.AttributeArgumentList(SyntaxFactory.SeparatedList(new[] { typeArgument, factoryArgument })));
            }
            var match = FindViewAttribute(updated, InferViewName(viewModelShort));
            if (match is { } found)
            {
                var replacement = found.List.WithAttributes(found.List.Attributes.Insert(found.Index + 1, attribute));
                updated = updated.ReplaceNode(found.List, replacement);
            }
            else
            {
                updated = updated.WithAttributeLists(updated.AttributeLists.Add(
                    SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(attribute))));
            }
        }

        if (!updated.Modifiers.Any(SyntaxKind.PartialKeyword))
            updated = updated.AddModifiers(SyntaxFactory.Token(SyntaxKind.PartialKeyword));

        if (!hasStub && updated is ClassDeclarationSyntax)
        {
            var parameters = SyntaxFactory.ParseParameterList($"({injectedSignature})");
            var stub = SyntaxFactory.MethodDeclaration(SyntaxFactory.ParseTypeName(funcType), factoryName)
                                    .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.PublicKeyword),
                                                                           SyntaxFactory.Token(SyntaxKind.StaticKeyword),
                                                                           SyntaxFactory.Token(SyntaxKind.PartialKeyword)))
                                    .WithParameterList(parameters)
                                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
            updated = updated.AddMembers(stub);
        }

        return document.WithSyntaxRoot(root.ReplaceNode(container, updated));
    }

    private static (AttributeListSyntax List, int Index)? FindViewAttribute(TypeDeclarationSyntax container, string? viewName)
    {
        if (String.IsNullOrEmpty(viewName))
            return null;

        foreach (var list in container.AttributeLists)
        {
            for (var i = 0; i < list.Attributes.Count; i++)
            {
                var attribute = list.Attributes[i];
                if (attribute.ArgumentList?.Arguments.Any(a => a.NameEquals?.Name.Identifier.Text == "Factory") == true)
                    continue;
                if (attribute.Name is not GenericNameSyntax generic || generic.TypeArgumentList.Arguments.Count != 1)
                    continue;
                if (generic.TypeArgumentList.Arguments[0].ToString().Split('.').Last() == viewName)
                    return (list, i);
            }
        }

        return null;
    }

    private static string? InferViewName(string viewModelShort)
    {
        const string suffix = "ViewModel";
        return viewModelShort.EndsWith(suffix, StringComparison.Ordinal)
                   ? viewModelShort.Substring(0, viewModelShort.Length - suffix.Length) + "View"
                   : null;
    }
}
