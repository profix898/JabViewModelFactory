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
using Microsoft.CodeAnalysis.Formatting;

namespace Jab.ViewModelFactory;

/// <summary>
/// Code fix for JVMF005 that moves VMF view/ViewModel factory registrations
/// (and partial factory stubs) from a non-preferred host to the preferred class or interface module.
/// </summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(MoveRegistrationsToPreferredProviderFixProvider))]
[Shared]
public sealed class MoveRegistrationsToPreferredProviderFixProvider : CodeFixProvider
{
    /// <inheritdoc />
    public override ImmutableArray<string> FixableDiagnosticIds => [Diagnostics.JVMF005];

    /// <inheritdoc />
    public override FixAllProvider? GetFixAllProvider() => null;

    /// <inheritdoc />
    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var document = context.Document;
        var root = await document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
            return;

        var diagnostic = context.Diagnostics.First();
        var node = root.FindNode(diagnostic.Location.SourceSpan);
        var sourceType = node.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (sourceType is null || sourceType is not (ClassDeclarationSyntax or InterfaceDeclarationSyntax))
            return;

        var preferredShort = diagnostic.Properties.TryGetValue("preferredProviderShort", out var ps) ? ps : null;
        var preferredFull = diagnostic.Properties.TryGetValue("preferredProvider", out var pf) ? pf : null;
        if (String.IsNullOrEmpty(preferredShort) && String.IsNullOrEmpty(preferredFull))
            return;

        var title = preferredShort is not null ? $"Move ViewModelFactory registrations to {preferredShort}" : "Move ViewModelFactory registrations to preferred provider";

        var viewNamesRaw = diagnostic.Properties.TryGetValue("viewNames", out var vn) ? vn : null;
        var viewNames = String.IsNullOrEmpty(viewNamesRaw) ? Array.Empty<string>() : viewNamesRaw!.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);

        context.RegisterCodeFix(CodeAction.Create(title, ct => MoveAsync(document, sourceType.Identifier.Text, preferredShort, preferredFull, viewNames, ct),
                                                  "MoveRegistrationsToPreferredProvider"), diagnostic);
    }

    private static async Task<Solution> MoveAsync(Document sourceDocument, string sourceTypeName, string? preferredShort, string? preferredFull, string[] viewNames,
                                                  CancellationToken cancellationToken)
    {
        var solution = sourceDocument.Project.Solution;
        var nameHint = ProviderSelection.GetPreferredProviderNameHint(sourceDocument.Project.AnalyzerOptions);
        var factoryFormat = FactoryNaming.GetFormat(sourceDocument.Project.AnalyzerOptions);
        var providers = await ProviderSelection.CollectProvidersAsync(solution, nameHint, cancellationToken).ConfigureAwait(false);

        var sourceInfo = providers.FirstOrDefault(p => p.Document.Id == sourceDocument.Id && p.ClassName == sourceTypeName)
                         ?? providers.FirstOrDefault(p => p.ClassName == sourceTypeName);
        if (sourceInfo is null)
            return solution;

        var preferredInfo = !String.IsNullOrEmpty(preferredFull) ? providers.FirstOrDefault(p => p.MetadataName == preferredFull) : null;
        preferredInfo ??= !String.IsNullOrEmpty(preferredShort) ? providers.FirstOrDefault(p => p.ClassName == preferredShort) : null;
        preferredInfo ??= ProviderSelection.SelectPreferred(providers, sourceDocument.FilePath, sourceDocument.Project.Id);

        if (preferredInfo is null || !preferredInfo.IsEligibleHost || (preferredInfo.Document.Id == sourceInfo.Document.Id && preferredInfo.ClassName == sourceInfo.ClassName))
            return solution;

        var sourceRoot = await sourceInfo.Document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (sourceRoot is null)
            return solution;

        var sourceDecl = FindTypeDeclaration(sourceRoot, sourceInfo.ClassName);
        if (sourceDecl is null)
            return solution;

        var preferredDoc = solution.GetDocument(preferredInfo.Document.Id) ?? preferredInfo.Document;
        var preferredRoot = await preferredDoc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (preferredRoot is null)
            return solution;

        var preferredDecl = FindTypeDeclaration(preferredRoot, preferredInfo.ClassName);
        if (preferredDecl is null)
            return solution;

        var movePlan = BuildMovePlan(sourceDecl, viewNames, factoryFormat);
        if (movePlan.OriginalAttributes.Count == 0 && movePlan.OriginalStubs.Count == 0)
            return solution;

        var newSourceDecl = RemoveMovedMembers(sourceDecl, movePlan);
        solution = solution.WithDocumentSyntaxRoot(sourceInfo.Document.Id, sourceRoot.ReplaceNode(sourceDecl, newSourceDecl));

        preferredDoc = solution.GetDocument(preferredInfo.Document.Id) ?? preferredInfo.Document;
        preferredRoot = await preferredDoc.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
        if (preferredRoot is null)
            return solution;

        preferredDecl = FindTypeDeclaration(preferredRoot, preferredInfo.ClassName);
        if (preferredDecl is null)
            return solution;

        var newPreferredDecl = AddMovedMembers(preferredDecl, movePlan);
        preferredRoot = preferredRoot.ReplaceNode(preferredDecl, newPreferredDecl);

        if (preferredRoot is CompilationUnitSyntax cu)
        {
            foreach (var ns in movePlan.NamespacesToImport)
            {
                if (String.IsNullOrEmpty(ns))
                    continue;
                if (cu.Usings.Any(u => u.Name?.ToString() == ns))
                    continue;
                cu = cu.AddUsings(SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(ns)));
            }
            preferredRoot = cu;
        }

        preferredRoot = Formatter.Format(preferredRoot, solution.Workspace, cancellationToken: cancellationToken);
        solution = solution.WithDocumentSyntaxRoot(preferredDoc.Id, preferredRoot);

        return solution;
    }

    private static TypeDeclarationSyntax? FindTypeDeclaration(SyntaxNode root, string typeName)
    {
        return root.DescendantNodes().OfType<ClassDeclarationSyntax>().FirstOrDefault(c => c.Identifier.Text == typeName)
               ?? (TypeDeclarationSyntax?) root.DescendantNodes().OfType<InterfaceDeclarationSyntax>().FirstOrDefault(c => c.Identifier.Text == typeName);
    }

    private static MovePlan BuildMovePlan(TypeDeclarationSyntax sourceDecl, string[] viewNames, string factoryFormat)
    {
        var plan = new MovePlan();

        if (viewNames.Length == 0)
            return plan;

        var viewShortNames = new HashSet<string>(viewNames.Select(n => n.Split('.').Last()), StringComparer.Ordinal);
        var viewFullNames = new HashSet<string>(viewNames, StringComparer.Ordinal);

        var expectedFactoryNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var shortView in viewShortNames)
        {
            var vm = InferViewModelNameFromView(shortView);
            if (vm is not null)
                expectedFactoryNames.Add(FactoryNaming.CreateFactoryName(vm, factoryFormat));
        }

        // Class partial stubs and any static Create* methods on interfaces
        var factoryStubs = sourceDecl.Members.OfType<MethodDeclarationSyntax>()
                                     .Where(m => m.Modifiers.Any(SyntaxKind.StaticKeyword)
                                                 && (m.Modifiers.Any(SyntaxKind.PartialKeyword) || sourceDecl is InterfaceDeclarationSyntax)).ToList();

        foreach (var list in sourceDecl.AttributeLists)
        {
            for (var i = 0; i < list.Attributes.Count; i++)
            {
                var attr = list.Attributes[i];
                if (!IsLifetimeAttr(attr))
                    continue;

                if (HasFactory(attr))
                {
                    var factoryName = GetFactoryName(attr);
                    var typeName = GetGenericTypeName(attr) ?? "";
                    var matchesFactory = factoryName is not null && expectedFactoryNames.Contains(factoryName);
                    var factoryViewModel = ExtractLastTypeArg(typeName)?.Split('.').Last();
                    var matchesVm = viewShortNames.Any(v =>
                    {
                        var vm = InferViewModelNameFromView(v);
                        return vm is not null && factoryViewModel == vm;
                    });

                    if (!matchesFactory && !matchesVm && viewNames.Length > 0)
                        continue;

                    plan.OriginalAttributes.Add(attr);
                    CollectNamespacesFromAttr(attr, plan);
                    if (factoryName is not null)
                    {
                        var stub = factoryStubs.FirstOrDefault(s => s.Identifier.Text == factoryName);
                        if (stub is not null && plan.OriginalStubs.All(s => s.Identifier.Text != stub.Identifier.Text))
                            plan.OriginalStubs.Add(stub);
                    }
                    continue;
                }

                var regTypeName = GetGenericTypeName(attr);
                if (regTypeName is null)
                    continue;

                var shortName = regTypeName.Split('.').Last();
                var isVmfView = viewShortNames.Contains(shortName) || viewFullNames.Contains(regTypeName);
                if (!isVmfView)
                    continue;

                plan.OriginalAttributes.Add(attr);
                CollectNamespacesFromAttr(attr, plan);

                if (i + 1 < list.Attributes.Count && HasFactory(list.Attributes[i + 1]) && MatchesFactoryAttribute(list.Attributes[i + 1], expectedFactoryNames, viewShortNames))
                {
                    var next = list.Attributes[i + 1];
                    plan.OriginalAttributes.Add(next);
                    CollectNamespacesFromAttr(next, plan);
                    var factoryName = GetFactoryName(next);
                    if (factoryName is not null)
                    {
                        var stub = factoryStubs.FirstOrDefault(s => s.Identifier.Text == factoryName);
                        if (stub is not null && plan.OriginalStubs.All(s => s.Identifier.Text != stub.Identifier.Text))
                            plan.OriginalStubs.Add(stub);
                    }
                    i++;
                }
                else
                {
                    var inferredVm = InferViewModelNameFromView(shortName);
                    if (inferredVm is not null)
                    {
                        var stubName = FactoryNaming.CreateFactoryName(inferredVm, factoryFormat);
                        var stub = factoryStubs.FirstOrDefault(s => s.Identifier.Text == stubName);
                        if (stub is not null && plan.OriginalStubs.All(s => s.Identifier.Text != stub.Identifier.Text))
                            plan.OriginalStubs.Add(stub);
                    }
                }
            }
        }

        return plan;
    }

    private static TypeDeclarationSyntax RemoveMovedMembers(TypeDeclarationSyntax sourceDecl, MovePlan plan)
    {
        var removeSet = new HashSet<AttributeSyntax>(plan.OriginalAttributes);
        var stubs = new HashSet<MethodDeclarationSyntax>(plan.OriginalStubs);

        var newLists = new List<AttributeListSyntax>();
        foreach (var list in sourceDecl.AttributeLists)
        {
            var kept = list.Attributes.Where(a => !removeSet.Contains(a)).ToList();
            if (kept.Count == 0)
                continue;
            if (kept.Count == list.Attributes.Count)
                newLists.Add(list);
            else
                newLists.Add(list.WithAttributes(SyntaxFactory.SeparatedList(kept)));
        }

        var newMembers = sourceDecl.Members.Where(m => m is not MethodDeclarationSyntax method || !stubs.Contains(method)).ToList();

        return sourceDecl.WithAttributeLists(SyntaxFactory.List(newLists)).WithMembers(SyntaxFactory.List(newMembers));
    }

    private static TypeDeclarationSyntax AddMovedMembers(TypeDeclarationSyntax preferredDecl, MovePlan plan)
    {
        var existingAttrTexts = new HashSet<string>(preferredDecl.AttributeLists.SelectMany(l => l.Attributes).Select(NormalizeAttrText), StringComparer.Ordinal);
        var existingStubNames = new HashSet<string>(preferredDecl.Members.OfType<MethodDeclarationSyntax>().Select(m => m.Identifier.Text), StringComparer.Ordinal);

        var attrsToAdd = plan.OriginalAttributes.Where(a => !existingAttrTexts.Contains(NormalizeAttrText(a)))
                             .Select(a => a.WithoutTrivia().WithAdditionalAnnotations(Formatter.Annotation)).ToList();

        var stubsToAdd = plan.OriginalStubs.Where(s => !existingStubNames.Contains(s.Identifier.Text)).Select(s => ToPartialStub(s).WithAdditionalAnnotations(Formatter.Annotation))
                             .ToList();

        var updated = preferredDecl;

        if (!updated.Modifiers.Any(SyntaxKind.PartialKeyword))
            updated = updated.AddModifiers(SyntaxFactory.Token(SyntaxKind.PartialKeyword));

        if (attrsToAdd.Count > 0)
        {
            var insertAt = FindLastLifetimeListIndex(updated.AttributeLists) + 1;
            var lists = updated.AttributeLists.ToList();
            foreach (var attr in attrsToAdd)
            {
                var newList = SyntaxFactory.AttributeList(SyntaxFactory.SingletonSeparatedList(attr)).WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed);
                if (insertAt >= 0 && insertAt <= lists.Count)
                {
                    lists.Insert(insertAt, newList);
                    insertAt++;
                }
                else
                    lists.Add(newList);
            }
            updated = updated.WithAttributeLists(SyntaxFactory.List(lists));
        }

        if (stubsToAdd.Count > 0)
            updated = updated.AddMembers(stubsToAdd.ToArray());

        return updated;
    }

    private static MethodDeclarationSyntax ToPartialStub(MethodDeclarationSyntax method)
    {
        var modifiers = method.Modifiers;
        if (!modifiers.Any(SyntaxKind.PublicKeyword))
            modifiers = modifiers.Insert(0, SyntaxFactory.Token(SyntaxKind.PublicKeyword));
        if (!modifiers.Any(SyntaxKind.StaticKeyword))
            modifiers = modifiers.Add(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
        if (!modifiers.Any(SyntaxKind.PartialKeyword))
            modifiers = modifiers.Add(SyntaxFactory.Token(SyntaxKind.PartialKeyword));

        return method.WithModifiers(modifiers).WithBody(null).WithExpressionBody(null).WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken)).WithoutTrivia();
    }

    private static string NormalizeAttrText(AttributeSyntax a) => a.WithoutTrivia().ToString();

    private static int FindLastLifetimeListIndex(SyntaxList<AttributeListSyntax> lists)
    {
        var last = -1;
        for (var i = 0; i < lists.Count; i++)
        {
            if (lists[i].Attributes.Any(IsLifetimeAttr))
                last = i;
        }
        return last;
    }

    private static void CollectNamespacesFromAttr(AttributeSyntax attr, MovePlan plan)
    {
        var typeName = GetGenericTypeName(attr);
        if (String.IsNullOrEmpty(typeName))
            return;

        if (typeName!.StartsWith("global::System.Func", StringComparison.Ordinal) || typeName.StartsWith("System.Func", StringComparison.Ordinal)
                                                                                  || typeName.StartsWith("Func<", StringComparison.Ordinal))
        {
            AddNs(ExtractLastTypeArg(typeName), plan);
            return;
        }

        AddNs(typeName, plan);
    }

    private static void AddNs(string? typeName, MovePlan plan)
    {
        if (String.IsNullOrEmpty(typeName))
            return;
        typeName = typeName!.Replace("global::", "");
        var lastDot = typeName.LastIndexOf('.');
        if (lastDot > 0)
            plan.NamespacesToImport.Add(typeName.Substring(0, lastDot));
    }

    private static string? ExtractLastTypeArg(string funcTypeName)
    {
        const string globalSystemFuncPrefix = "global::System.Func<";
        const string systemFuncPrefix = "System.Func<";
        const string funcPrefix = "Func<";
        int startIdx;
        if (funcTypeName.StartsWith(globalSystemFuncPrefix))
            startIdx = globalSystemFuncPrefix.Length;
        else if (funcTypeName.StartsWith(systemFuncPrefix))
            startIdx = systemFuncPrefix.Length;
        else if (funcTypeName.StartsWith(funcPrefix))
            startIdx = funcPrefix.Length;
        else
            return null;

        if (!funcTypeName.EndsWith(">"))
            return null;

        var content = funcTypeName.Substring(startIdx, funcTypeName.Length - startIdx - 1);
        var depth = 0;
        var lastComma = -1;
        for (var i = 0; i < content.Length; i++)
        {
            var c = content[i];
            if (c == '<')
                depth++;
            else if (c == '>')
                depth--;
            else if (c == ',' && depth == 0)
                lastComma = i;
        }
        return lastComma >= 0 ? content.Substring(lastComma + 1).Trim() : content.Trim();
    }

    private static string? InferViewModelNameFromView(string viewShort)
    {
        const string suf = "View";
        if (viewShort.EndsWith(suf, StringComparison.Ordinal) && viewShort.Length > suf.Length)
            return viewShort.Substring(0, viewShort.Length - suf.Length) + "ViewModel";
        return null;
    }

    private static bool MatchesFactoryAttribute(AttributeSyntax attribute, HashSet<string> expectedFactoryNames, HashSet<string> viewShortNames)
    {
        var factoryName = GetFactoryName(attribute);
        if (factoryName is not null && expectedFactoryNames.Contains(factoryName))
            return true;

        var viewModel = ExtractLastTypeArg(GetGenericTypeName(attribute) ?? "")?.Split('.').Last();
        return viewShortNames.Any(v => InferViewModelNameFromView(v) == viewModel);
    }

    private static string? GetFactoryName(AttributeSyntax attr)
    {
        var arg = attr.ArgumentList?.Arguments.FirstOrDefault(a => a.NameEquals?.Name.Identifier.Text == "Factory");
        if (arg?.Expression is InvocationExpressionSyntax inv && inv.Expression.ToString() == "nameof" && inv.ArgumentList.Arguments.Count == 1)
            return inv.ArgumentList.Arguments[0].ToString();
        if (arg?.Expression is LiteralExpressionSyntax lit)
            return lit.Token.ValueText;
        return arg?.Expression?.ToString().Trim('"');
    }

    private static bool IsLifetimeAttr(AttributeSyntax a)
    {
        var n = a.Name.ToString();
        return n.Contains("Transient") || n.Contains("Scoped") || n.Contains("Singleton");
    }

    private static bool HasFactory(AttributeSyntax a) => a.ArgumentList?.Arguments.Any(arg => arg.NameEquals?.Name.Identifier.Text == "Factory") == true;

    private static string? GetGenericTypeName(AttributeSyntax a)
    {
        var g = a.Name.DescendantNodesAndSelf().OfType<GenericNameSyntax>().LastOrDefault();
        if (g is not null && g.TypeArgumentList.Arguments.Count >= 1)
            return g.TypeArgumentList.Arguments[g.TypeArgumentList.Arguments.Count - 1].ToString();

        var typeOf = a.ArgumentList?.Arguments.Select(arg => arg.Expression).OfType<TypeOfExpressionSyntax>().FirstOrDefault();
        if (typeOf is not null)
            return typeOf.Type.ToString();

        return null;
    }

    #region Nested Type: MovePlan

    private sealed class MovePlan
    {
        public HashSet<string> NamespacesToImport { get; } = new HashSet<string>(StringComparer.Ordinal);

        public List<AttributeSyntax> OriginalAttributes { get; } = [];

        public List<MethodDeclarationSyntax> OriginalStubs { get; } = [];
    }

    #endregion
}
