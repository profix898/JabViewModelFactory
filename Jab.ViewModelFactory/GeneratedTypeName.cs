using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Jab.ViewModelFactory;

/// <summary>
/// Formats type names for generated factories and code-fix edits, relative to the current host.
/// </summary>
internal static class GeneratedTypeName
{
    public static string Format(ITypeSymbol type, string? contextNamespace, bool hasUsingSystem = true)
    {
        if (type is IArrayTypeSymbol array)
        {
            var ranks = array.Rank == 1 ? "[]" : $"[{new string(',', array.Rank - 1)}]";
            return Format(array.ElementType, contextNamespace, hasUsingSystem) + ranks;
        }

        if (type is IPointerTypeSymbol pointer)
            return Format(pointer.PointedAtType, contextNamespace, hasUsingSystem) + "*";

        if (type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T && named.TypeArguments.Length == 1)
            return Format(named.TypeArguments[0], contextNamespace, hasUsingSystem) + "?";

        if (TryGetKeyword(type, out var keyword))
            return keyword;

        if (type is not INamedTypeSymbol namedType)
            return type.ToDisplayString();

        if (IsSystemNamespace(namedType))
            return FormatSystemType(namedType, contextNamespace, hasUsingSystem);

        return FormatNamed(namedType, contextNamespace, hasUsingSystem);
    }

    public static string FormatFunc(INamedTypeSymbol delegateType, string? contextNamespace, bool hasUsingSystem = true)
    {
        if (!DelegateTypeHelper.IsSystemFunc(delegateType))
            return Format(delegateType, contextNamespace, hasUsingSystem);

        var args = delegateType.TypeArguments.Select(t => Format(t, contextNamespace, hasUsingSystem));
        var name = hasUsingSystem ? "Func" : "System.Func";
        return $"{name}<{String.Join(", ", args)}>";
    }

    public static string FormatInjectedSignature(IEnumerable<IParameterSymbol> injectedParams, string? contextNamespace, bool hasUsingSystem = true)
    {
        var i = 0;
        return String.Join(", ", injectedParams.Select(p => $"{Format(p.Type, contextNamespace, hasUsingSystem)} d{i++}"));
    }

    public static string FormatJabAttribute(string lifetime, bool hasUsingJab)
        => hasUsingJab ? lifetime : $"Jab.{lifetime}";

    public static string? GetContainingNamespace(SyntaxNode node)
    {
        var ns = node.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
        return ns?.Name?.ToString();
    }

    public static bool HasUsing(CompilationUnitSyntax? compilationUnit, string namespaceName)
    {
        if (compilationUnit is null)
            return false;

        return compilationUnit.Usings.Any(u => u.Name?.ToString() == namespaceName);
    }

    private static string FormatNamed(INamedTypeSymbol type, string? contextNamespace, bool hasUsingSystem)
    {
        var typePath = GetTypePath(type);
        var ns = type.ContainingNamespace?.IsGlobalNamespace == false ? type.ContainingNamespace.ToDisplayString() : null;
        var simple = AppendTypeArguments(typePath, type, contextNamespace, hasUsingSystem);
        if (ns is null)
            return simple;

        if (!String.IsNullOrEmpty(contextNamespace))
        {
            if (ns == contextNamespace)
                return simple;

            var prefix = contextNamespace + ".";
            if (ns.StartsWith(prefix, StringComparison.Ordinal))
                return ns.Substring(prefix.Length) + "." + simple;
        }

        return ns + "." + simple;
    }

    private static string FormatSystemType(INamedTypeSymbol type, string? contextNamespace, bool hasUsingSystem)
    {
        var name = AppendTypeArguments(type.Name, type, contextNamespace, hasUsingSystem);
        return hasUsingSystem ? name : "System." + name;
    }

    private static string AppendTypeArguments(string name, INamedTypeSymbol type, string? contextNamespace, bool hasUsingSystem)
    {
        if (!type.IsGenericType || type.TypeArguments.Length == 0)
            return name;

        var arityTick = name.IndexOf('`');
        if (arityTick >= 0)
            name = name.Substring(0, arityTick);

        var args = type.TypeArguments.Select(t => Format(t, contextNamespace, hasUsingSystem));
        return $"{name}<{String.Join(", ", args)}>";
    }

    private static string GetTypePath(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (var current = type; current is not null; current = current.ContainingType)
            parts.Push(current.Name);

        return String.Join(".", parts);
    }

    private static bool IsSystemNamespace(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace;
        if (ns is null || ns.IsGlobalNamespace)
            return false;

        while (ns.ContainingNamespace is { IsGlobalNamespace: false })
            ns = ns.ContainingNamespace;

        return ns.Name == "System";
    }

    private static bool TryGetKeyword(ITypeSymbol type, out string keyword)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                keyword = "bool";
                return true;
            case SpecialType.System_Byte:
                keyword = "byte";
                return true;
            case SpecialType.System_SByte:
                keyword = "sbyte";
                return true;
            case SpecialType.System_Int16:
                keyword = "short";
                return true;
            case SpecialType.System_UInt16:
                keyword = "ushort";
                return true;
            case SpecialType.System_Int32:
                keyword = "int";
                return true;
            case SpecialType.System_UInt32:
                keyword = "uint";
                return true;
            case SpecialType.System_Int64:
                keyword = "long";
                return true;
            case SpecialType.System_UInt64:
                keyword = "ulong";
                return true;
            case SpecialType.System_IntPtr:
                keyword = "nint";
                return true;
            case SpecialType.System_UIntPtr:
                keyword = "nuint";
                return true;
            case SpecialType.System_Char:
                keyword = "char";
                return true;
            case SpecialType.System_Decimal:
                keyword = "decimal";
                return true;
            case SpecialType.System_Single:
                keyword = "float";
                return true;
            case SpecialType.System_Double:
                keyword = "double";
                return true;
            case SpecialType.System_String:
                keyword = "string";
                return true;
            case SpecialType.System_Object:
                keyword = "object";
                return true;
            case SpecialType.System_Void:
                keyword = "void";
                return true;
            default:
                keyword = "";
                return false;
        }
    }
}
