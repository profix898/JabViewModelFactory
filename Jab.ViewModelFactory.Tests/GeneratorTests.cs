using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Jab.ViewModelFactory.Tests;

public class GeneratorTests
{
    private static Compilation CreateCompilation(string source)
    {
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
        };

        // Minimal Jab attribute stubs so generator/analyzer see ServiceProvider etc.
        const string jabStubs = """
            namespace Jab
            {
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class ServiceProviderAttribute : System.Attribute { }
                [System.AttributeUsage(System.AttributeTargets.Class)]
                public sealed class ServiceProviderModuleAttribute : System.Attribute { }
                [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = true)]
                public sealed class TransientAttribute<T> : System.Attribute
                {
                    public string? Factory { get; set; }
                }
            }
            """;

        return CSharpCompilation.Create(
            "TestAssembly",
            [
                CSharpSyntaxTree.ParseText(source),
                CSharpSyntaxTree.ParseText(jabStubs)
            ],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static GeneratorDriverRunResult RunGenerator(string source)
    {
        var compilation = CreateCompilation(source);
        var generator = new JabViewModelFactoryGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out _);
        return driver.GetRunResult();
    }

    [Fact]
    public void EmitsAttributes()
    {
        var result = RunGenerator("class C { }");
        Assert.Contains(result.GeneratedTrees, t => t.FilePath.Contains("Attributes"));
        var attrs = result.GeneratedTrees.First(t => t.FilePath.Contains("Attributes")).ToString();
        Assert.Contains("IgnoreViewModelFactoryAttribute", attrs);
        Assert.Contains("ViewModelFactoryTargetAttribute", attrs);
        Assert.Contains("InjectionConstructorAttribute", attrs);
    }

    [Fact]
    public void EmitsFactory_OnlyForRegisteredView()
    {
        const string source = """
            using System;
            using Jab;

            public class MainViewModel
            {
                public MainViewModel() { }
            }

            public class MainView
            {
                public MainView(Func<MainViewModel> f) { }
            }

            public class OtherViewModel
            {
                public OtherViewModel() { }
            }

            public class OtherView
            {
                public OtherView(Func<OtherViewModel> f) { }
            }

            [ServiceProvider]
            [Transient<MainView>]
            public partial class AppContainer
            {
                public static partial System.Func<MainViewModel> CreateMainViewModel();
            }
            """;

        var result = RunGenerator(source);
        var factoryFiles = result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories")).ToList();
        Assert.NotEmpty(factoryFiles);
        var text = string.Join("\n", factoryFiles.Select(t => t.ToString()));
        Assert.Contains("CreateMainViewModel", text);
        Assert.DoesNotContain("CreateOtherViewModel", text);
    }

    [Fact]
    public void SkipsIgnoredView()
    {
        const string source = """
            using System;
            using Jab;
            using Jab.ViewModelFactory;

            public class MainViewModel { public MainViewModel() { } }

            [IgnoreViewModelFactory]
            public class MainView
            {
                public MainView(Func<MainViewModel> f) { }
            }

            [ServiceProvider]
            [Transient<MainView>]
            public partial class AppContainer { }
            """;

        var result = RunGenerator(source);
        var factoryFiles = result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories")).ToList();
        Assert.Empty(factoryFiles);
    }

    [Fact]
    public void SupportsCustomDelegate()
    {
        const string source = """
            using Jab;

            public delegate DetailViewModel DetailFactory(System.Guid id);

            public class DetailViewModel
            {
                public DetailViewModel(System.Guid id) { }
            }

            public class DetailView
            {
                public DetailView(DetailFactory f) { }
            }

            [ServiceProvider]
            [Transient<DetailView>]
            public partial class AppContainer
            {
                public static partial DetailFactory CreateDetailViewModel();
            }
            """;

        var result = RunGenerator(source);
        var factoryFiles = result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories")).ToList();
        Assert.NotEmpty(factoryFiles);
        var text = factoryFiles[0].ToString();
        Assert.Contains("CreateDetailViewModel", text);
        Assert.Contains("DetailFactory", text);
    }
}
