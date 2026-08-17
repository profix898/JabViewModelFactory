using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Jab.ViewModelFactory.Tests;

public class GeneratorTests
{
    private static Compilation CreateCompilation(string source, LanguageVersion languageVersion = LanguageVersion.CSharp12, bool dimRuntime = true)
    {
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location), MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location), MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location)
        };

        // Minimal Jab attribute stubs so generator/analyzer see ServiceProvider etc.
        var stubs = """
                    namespace Jab
                    {
                        [System.AttributeUsage(System.AttributeTargets.Class)]
                        public sealed class ServiceProviderAttribute : System.Attribute { }
                        [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Interface)]
                        public sealed class ServiceProviderModuleAttribute : System.Attribute { }
                        [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Interface, AllowMultiple = true)]
                        public sealed class TransientAttribute<T> : System.Attribute
                        {
                            public string? Factory { get; set; }
                        }
                        [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Interface, AllowMultiple = true)]
                        public sealed class ImportAttribute : System.Attribute
                        {
                            public ImportAttribute(System.Type module) { }
                        }
                        [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Interface, AllowMultiple = true)]
                        public sealed class ImportAttribute<TModule> : System.Attribute { }
                    }
                    """;

        var parseOptions = new CSharpParseOptions(languageVersion);
        return CSharpCompilation.Create("TestAssembly", [CSharpSyntaxTree.ParseText(source, parseOptions), CSharpSyntaxTree.ParseText(stubs, parseOptions)], refs,
                                        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static GeneratorDriverRunResult RunGenerator(string source, LanguageVersion languageVersion = LanguageVersion.CSharp12, bool dimRuntime = true)
    {
        var compilation = CreateCompilation(source, languageVersion, dimRuntime);
        var generator = new JabViewModelFactoryGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: new CSharpParseOptions(languageVersion));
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
        var text = String.Join("\n", factoryFiles.Select(t => t.ToString()));
        Assert.Contains("CreateMainViewModel", text);
        Assert.DoesNotContain("CreateOtherViewModel", text);
    }

    [Fact]
    public void EmitsContextRelativeTypeNames()
    {
        const string source = """
                              using System;
                              using Jab;

                              namespace Demo.App
                              {
                                  public class MainViewModel
                                  {
                                      public MainViewModel(Guid id, Demo.App.Services.ApiClient api) { }
                                  }

                                  public class MainView
                                  {
                                      public MainView(Func<Guid, MainViewModel> f) { }
                                  }

                                  [ServiceProvider]
                                  [Transient<MainView>]
                                  public partial class AppContainer
                                  {
                                      public static partial Func<Guid, MainViewModel> CreateMainViewModel(Demo.App.Services.ApiClient d0);
                                  }
                              }

                              namespace Demo.App.Services
                              {
                                  public class ApiClient { }
                              }
                              """;

        var result = RunGenerator(source);
        var text = Assert.Single(result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories"))).ToString();
        Assert.Contains("public static partial Func<Guid, MainViewModel> CreateMainViewModel(Services.ApiClient d0)", text);
        Assert.Contains("return (Guid a0) => new MainViewModel(a0, d0);", text);
        Assert.DoesNotContain("global::", text);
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

    [Fact]
    public void EmitsStaticFactory_OnPartialInterfaceModule()
    {
        const string source = """
                              using System;
                              using Jab;

                              public class MainViewModel { public MainViewModel() { } }

                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> f) { }
                              }

                              [ServiceProviderModule]
                              [Transient<MainView>]
                              public partial interface IAppUiProvider
                              {
                                  public static partial System.Func<MainViewModel> CreateMainViewModel();
                              }

                              [ServiceProvider]
                              [Import(typeof(IAppUiProvider))]
                              public partial class AppServiceProvider { }
                              """;

        var result = RunGenerator(source);
        var factoryFiles = result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories")).ToList();
        Assert.NotEmpty(factoryFiles);
        var text = String.Join("\n", factoryFiles.Select(t => t.ToString()));
        Assert.Contains("partial interface IAppUiProvider", text);
        Assert.Contains("public static partial Func<MainViewModel> CreateMainViewModel", text);
        Assert.DoesNotContain("partial class IAppUiProvider", text);
        Assert.DoesNotContain("AppServiceProvider", text.Contains("ViewModelFactories") ? text : "");

        // Host must not get a duplicate factory for an imported-only view
        Assert.DoesNotContain(factoryFiles, t => t.ToString().Contains("partial class AppServiceProvider"));
    }

    [Fact]
    public void EmitsFactory_OnClassHost_WhenViewRegisteredLocally()
    {
        const string source = """
                              using System;
                              using Jab;

                              public class MainViewModel { public MainViewModel() { } }

                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> f) { }
                              }

                              [ServiceProviderModule]
                              [Transient<MainView>]
                              public partial interface IOtherModule
                              {
                                  public static partial System.Func<MainViewModel> CreateMainViewModel();
                              }

                              [ServiceProvider]
                              [Import(typeof(IOtherModule))]
                              [Transient<MainView>]
                              public partial class AppServiceProvider
                              {
                                  public static partial System.Func<MainViewModel> CreateMainViewModel();
                              }
                              """;

        // View on both interface and class — each local registration gets emission
        var result = RunGenerator(source);
        var texts = result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories")).Select(t => t.ToString()).ToList();
        Assert.Contains(texts, t => t.Contains("partial interface IOtherModule"));
        Assert.Contains(texts, t => t.Contains("partial class AppServiceProvider") && t.Contains("public static partial"));
    }

    [Fact]
    public void PreservesInternalClassAccessibility()
    {
        const string source = """
                              using System;
                              using Jab;
                              public class MainViewModel { public MainViewModel() { } }
                              public class MainView { public MainView(Func<MainViewModel> f) { } }
                              [ServiceProvider]
                              [Transient<MainView>]
                              internal partial class AppContainer
                              {
                                  public static partial Func<MainViewModel> CreateMainViewModel();
                              }
                              """;

        var result = RunGenerator(source);
        var text = Assert.Single(result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories"))).ToString();
        Assert.Contains("internal partial class AppContainer", text);
    }

    [Fact]
    public void SkipsClassEmissionWithoutMatchingPartialStub()
    {
        const string source = """
                              using System;
                              using Jab;
                              public class MainViewModel { public MainViewModel() { } }
                              public class MainView { public MainView(Func<MainViewModel> f) { } }
                              [ServiceProvider]
                              [Transient<MainView>]
                              public partial class AppContainer { }
                              """;

        var result = RunGenerator(source);
        Assert.DoesNotContain(result.GeneratedTrees, t => t.FilePath.Contains("ViewModelFactories"));
    }

    [Fact]
    public void EmitsAllFactoriesRequestedByOneViewConstructor()
    {
        const string source = """
                              using System;
                              using Jab;
                              public class FirstViewModel { public FirstViewModel() { } }
                              public class SecondViewModel { public SecondViewModel() { } }
                              public class MainView
                              {
                                  public MainView(Func<FirstViewModel> first, Func<SecondViewModel> second) { }
                              }
                              [ServiceProvider]
                              [Transient<MainView>]
                              public partial class AppContainer
                              {
                                  public static partial Func<FirstViewModel> CreateFirstViewModel();
                                  public static partial Func<SecondViewModel> CreateSecondViewModel();
                              }
                              """;

        var result = RunGenerator(source);
        var text = Assert.Single(result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories"))).ToString();
        Assert.Contains("CreateFirstViewModel", text);
        Assert.Contains("CreateSecondViewModel", text);
    }

    [Fact]
    public void EmitsOverloadedFactoriesForSameViewModel()
    {
        const string source = """
                              using System;
                              using Jab;
                              using Jab.ViewModelFactory;
                              public class FirstDependency { }
                              public class SecondDependency { }
                              public class MainViewModel
                              {
                                  [InjectionConstructor]
                                  public MainViewModel(FirstDependency dependency) { }
                                  public MainViewModel(Guid id, SecondDependency dependency) { }
                              }
                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> first, Func<Guid, MainViewModel> second) { }
                              }
                              [ServiceProvider]
                              [Transient<MainView>]
                              public partial class AppContainer
                              {
                                  public static partial Func<MainViewModel> CreateMainViewModel(FirstDependency d0);
                                  public static partial Func<Guid, MainViewModel> CreateMainViewModel(SecondDependency d0);
                              }
                              """;

        var result = RunGenerator(source);
        var text = Assert.Single(result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories"))).ToString();
        Assert.Equal(2, text.Split("CreateMainViewModel").Length - 1);
    }

    [Fact]
    public void SkipsInterfaceEmission_WhenLanguageBelowCSharp11()
    {
        const string source = """
                              using System;
                              using Jab;

                              public class MainViewModel { public MainViewModel() { } }

                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> f) { }
                              }

                              [ServiceProviderModule]
                              public partial interface IAppUiProvider { }

                              [ServiceProvider]
                              public partial class AppServiceProvider
                              {
                                  public static partial System.Func<MainViewModel> CreateMainViewModel();
                              }
                              """;

        var result = RunGenerator(source, LanguageVersion.CSharp10);
        var factoryFiles = result.GeneratedTrees.Where(t => t.FilePath.Contains("ViewModelFactories")).ToList();
        Assert.DoesNotContain(factoryFiles, t => t.ToString().Contains("partial interface"));
    }
}
