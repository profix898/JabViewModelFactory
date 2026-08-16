using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Jab.ViewModelFactory.Tests;

public class DelegateTypeHelperTests
{
    private static INamedTypeSymbol GetType(string code, string typeName)
    {
        var tree = CSharpSyntaxTree.ParseText(code);
        var compilation = CSharpCompilation.Create(
            "Test",
            [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var symbol = compilation.GetTypeByMetadataName(typeName)
                     ?? compilation.GetSymbolsWithName(typeName).OfType<INamedTypeSymbol>().FirstOrDefault();
        Assert.NotNull(symbol);
        return symbol!;
    }

    [Fact]
    public void IsFactoryDelegateType_SystemFunc()
    {
        var code = """
            using System;
            class C { public Func<int, string> F; }
            """;
        var tree = CSharpSyntaxTree.ParseText(code);
        var compilation = CSharpCompilation.Create(
            "Test",
            [tree],
            [
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Func<>).Assembly.Location)
            ],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var model = compilation.GetSemanticModel(tree);
        var field = tree.GetRoot().DescendantNodes()
                        .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.FieldDeclarationSyntax>().First();
        var type = model.GetTypeInfo(field.Declaration.Type).Type as INamedTypeSymbol;
        Assert.NotNull(type);
        Assert.True(DelegateTypeHelper.IsFactoryDelegateType(type));
        Assert.True(DelegateTypeHelper.IsSystemFunc(type!));
        Assert.True(DelegateTypeHelper.TryGetDelegateShape(type!, out var ps, out var ret));
        Assert.Single(ps);
        Assert.Equal("Int32", ps[0].Name);
        Assert.Equal("String", ret!.Name);
    }

    [Fact]
    public void IsFactoryDelegateType_CustomDelegate()
    {
        var code = """
            public delegate string MyFactory(int id);
            """;
        var tree = CSharpSyntaxTree.ParseText(code);
        var compilation = CSharpCompilation.Create(
            "Test",
            [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var del = compilation.GetTypeByMetadataName("MyFactory");
        Assert.NotNull(del);
        Assert.True(DelegateTypeHelper.IsFactoryDelegateType(del));
        Assert.False(DelegateTypeHelper.IsSystemFunc(del!));
        Assert.True(DelegateTypeHelper.TryGetDelegateShape(del!, out var ps, out var ret));
        Assert.Single(ps);
        Assert.Equal("String", ret!.Name);
    }

    [Fact]
    public void IsFactoryDelegateType_Class_False()
    {
        var code = "class Foo { }";
        var tree = CSharpSyntaxTree.ParseText(code);
        var compilation = CSharpCompilation.Create(
            "Test",
            [tree],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var foo = compilation.GetTypeByMetadataName("Foo");
        Assert.False(DelegateTypeHelper.IsFactoryDelegateType(foo));
    }
}
