using System.Linq;
using Microsoft.CodeAnalysis;

namespace Jab.ViewModelFactory;

/// <summary>
/// Identifies <c>System.Func&lt;...&gt;</c> and custom delegate types used as ViewModel factories.
/// </summary>
internal static class DelegateTypeHelper
{
    /// <summary>
    /// Returns true when <paramref name="type" /> is <c>System.Func&lt;...&gt;</c> or a custom delegate type.
    /// </summary>
    public static bool IsFactoryDelegateType(INamedTypeSymbol? type)
    {
        if (type is null)
            return false;

        if (IsSystemFunc(type))
            return true;

        return type.TypeKind == TypeKind.Delegate;
    }

    /// <summary>
    /// True when the type is a constructed <c>System.Func&lt;...&gt;</c>.
    /// </summary>
    public static bool IsSystemFunc(INamedTypeSymbol type)
    {
        var original = type.OriginalDefinition;
        return type.TypeKind == TypeKind.Delegate
               && original.Name == "Func"
               && original.Arity >= 1
               && original.ContainingNamespace?.ToDisplayString() == "System";
    }

    /// <summary>
    /// Gets the parameter types of a factory delegate (runtime args), excluding the return type.
    /// For <c>Func&lt;T1,...,TN,TResult&gt;</c> returns T1..TN.
    /// For a custom <c>delegate TResult D(T1 a, ...)</c> returns the Invoke parameters.
    /// </summary>
    public static bool TryGetDelegateShape(INamedTypeSymbol delegateType, out ITypeSymbol[] parameterTypes, out ITypeSymbol? returnType)
    {
        parameterTypes = System.Array.Empty<ITypeSymbol>();
        returnType = null;

        if (IsSystemFunc(delegateType))
        {
            if (delegateType.TypeArguments.Length < 1)
                return false;

            var args = delegateType.TypeArguments;
            returnType = args[args.Length - 1];
            parameterTypes = args.Length == 1
                                 ? System.Array.Empty<ITypeSymbol>()
                                 : args.Take(args.Length - 1).ToArray();
            return true;
        }

        if (delegateType.TypeKind != TypeKind.Delegate)
            return false;

        var invoke = delegateType.DelegateInvokeMethod;
        if (invoke is null)
            return false;

        returnType = invoke.ReturnType;
        parameterTypes = invoke.Parameters.Select(p => p.Type).ToArray();
        return true;
    }
}
