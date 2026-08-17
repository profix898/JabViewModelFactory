using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Jab.ViewModelFactory.Tests;

public class ProviderSelectionTests
{
    [Fact]
    public void MatchesNameHint_IsCaseInsensitive()
    {
        Assert.True(ProviderSelection.MatchesNameHint("AppUiModule", "UI"));
        Assert.True(ProviderSelection.MatchesNameHint("AppUIModule", "ui"));
        Assert.False(ProviderSelection.MatchesNameHint("AppServices", "UI"));
        Assert.False(ProviderSelection.MatchesNameHint("AppUiModule", ""));
    }

    [Fact]
    public void ComputeFolderDistance_SameDirIsZero()
    {
        Assert.Equal(0, ProviderSelection.ComputeFolderDistance(@"C:\src\Views", @"C:\src\Views"));
        Assert.True(ProviderSelection.ComputeFolderDistance(@"C:\src\Views", @"C:\src\App") > 0);
    }

    [Fact]
    public void SelectPreferredSymbolForView_PrefersSameAssemblyInterface()
    {
        // Two assemblies: view+module in FeatureAsm, class host in AppAsm
        const string featureSrc = """
                                  using System;
                                  using Jab;
                                  namespace Feature;
                                  public class MainViewModel { public MainViewModel() { } }
                                  public class MainView { public MainView(System.Func<MainViewModel> f) { } }
                                  [ServiceProviderModule]
                                  public partial interface IFeatureUi { }
                                  """;
        const string appSrc = """
                              using Jab;
                              namespace App;
                              [ServiceProvider]
                              public partial class AppContainer { }
                              """;

        var feature = CreateCompilation(featureSrc, "FeatureAsm");
        var app = CreateCompilation(appSrc, "AppAsm");
        Assert.Empty(feature.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(app.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var featureUi = feature.GetTypeByMetadataName("Feature.IFeatureUi");
        var appContainer = app.GetTypeByMetadataName("App.AppContainer");
        var view = feature.GetTypeByMetadataName("Feature.MainView");
        Assert.NotNull(featureUi);
        Assert.NotNull(appContainer);
        Assert.NotNull(view);

        var preferred = ProviderSelection.SelectPreferredSymbolForView([featureUi!, appContainer!], "UI", view);
        Assert.NotNull(preferred);
        Assert.Equal("IFeatureUi", preferred!.Name);
    }

    [Fact]
    public void SelectPreferredSymbolForView_TargetBeatsSameAssembly()
    {
        const string source = """
                              using System;
                              using Jab;
                              using Jab.ViewModelFactory;
                              namespace Feature;
                              public class MainView { public MainView(System.Func<object> f) { } }
                              [ServiceProviderModule]
                              public partial interface ILocal { }
                              [ServiceProvider]
                              [ViewModelFactoryTarget]
                              public partial class RootHost { }
                              """;

        var compilation = CreateCompilation(source, "OneAsm");
        var generator = new JabViewModelFactoryGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], parseOptions: new CSharpParseOptions(LanguageVersion.CSharp12));
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);
        Assert.Empty(updated.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

        var local = updated.GetTypeByMetadataName("Feature.ILocal");
        var root = updated.GetTypeByMetadataName("Feature.RootHost");
        var view = updated.GetTypeByMetadataName("Feature.MainView");
        Assert.NotNull(local);
        Assert.NotNull(root);
        Assert.NotNull(view);

        var preferred = ProviderSelection.SelectPreferredSymbolForView([local!, root!], "UI", view);
        Assert.NotNull(preferred);
        Assert.Equal("RootHost", preferred!.Name);
    }

    [Fact]
    public void SelectPreferredSymbol_PrefersInterfaceWhenNoTarget()
    {
        const string source = """
                              using Jab;
                              [ServiceProviderModule]
                              public partial interface IUiModule { }
                              [ServiceProvider]
                              public partial class AppContainer { }
                              """;

        var compilation = CreateCompilation(source, "T");
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var iface = compilation.GetTypeByMetadataName("IUiModule");
        var cls = compilation.GetTypeByMetadataName("AppContainer");
        Assert.NotNull(iface);
        Assert.NotNull(cls);

        var preferred = ProviderSelection.SelectPreferredSymbol([iface!, cls!], "UI");
        Assert.NotNull(preferred);
        Assert.Equal("IUiModule", preferred!.Name);
    }

    [Fact]
    public void SelectPreferredSymbol_ClassOnly_WhenInterfacesDisallowed()
    {
        const string source = """
                              using Jab;
                              [ServiceProviderModule]
                              public partial interface IUiModule { }
                              [ServiceProvider]
                              public partial class AppContainer { }
                              """;

        var compilation = CreateCompilation(source, "T");
        var iface = compilation.GetTypeByMetadataName("IUiModule")!;
        var cls = compilation.GetTypeByMetadataName("AppContainer")!;

        var preferred = ProviderSelection.SelectPreferredSymbol([iface, cls], "UI", false);
        Assert.NotNull(preferred);
        Assert.Equal("AppContainer", preferred!.Name);
    }

    [Fact]
    public void InterfaceHostSupport_RequiresCSharp11AndDim()
    {
        var modern = CreateCompilation("class C {}", "M");
        Assert.True(InterfaceHostSupport.IsSupported(modern));

        var oldLang = CreateCompilation("class C {}", "O", LanguageVersion.CSharp10);
        Assert.False(InterfaceHostSupport.IsSupported(oldLang));
    }

    private static Compilation CreateCompilation(string source, string assemblyName, LanguageVersion languageVersion = LanguageVersion.CSharp12, bool dimRuntime = true)
    {
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location), MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location)
        };

        var jabStubs = """
                       namespace Jab
                       {
                           [System.AttributeUsage(System.AttributeTargets.Class)]
                           public sealed class ServiceProviderAttribute : System.Attribute { }
                           [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Interface)]
                           public sealed class ServiceProviderModuleAttribute : System.Attribute { }
                       }
                       """;

        var parse = new CSharpParseOptions(languageVersion);
        return CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source, parse), CSharpSyntaxTree.ParseText(jabStubs, parse)], refs,
                                        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
