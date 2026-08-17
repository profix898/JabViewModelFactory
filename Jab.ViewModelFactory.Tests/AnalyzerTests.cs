using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace Jab.ViewModelFactory.Tests;

public class AnalyzerTests
{
    private static async Task<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(string source)
    {
        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location), MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location)
        };

        const string jabStubs = """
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
                                    public sealed class SingletonAttribute<T> : System.Attribute
                                    {
                                        public string? Factory { get; set; }
                                    }
                                }
                                """;

        // Include generated attributes so Ignore/Injection resolve
        var generator = new JabViewModelFactoryGenerator();
        var compilation = CSharpCompilation.Create("TestAssembly", [CSharpSyntaxTree.ParseText(source, path: "Test.cs"), CSharpSyntaxTree.ParseText(jabStubs, path: "JabStubs.cs")],
                                                   refs, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var updated, out _);

        var analyzer = new JabViewModelFactoryAnalyzer();
        var compilationWithAnalyzers = updated.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(analyzer));
        var diags = await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync();
        return diags;
    }

    [Fact]
    public async Task JVMF001_UnregisteredView()
    {
        const string source = """
                              using System;
                              public class MainViewModel { public MainViewModel() { } }
                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> f) { }
                              }
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == Diagnostics.JVMF001);
    }

    [Fact]
    public async Task JVMF001_IgnoredView_NoDiagnostic()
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
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.DoesNotContain(diags, d => d.Id == Diagnostics.JVMF001);
    }

    [Fact]
    public async Task JVMF002_MissingFactoryRegistration()
    {
        const string source = """
                              using System;
                              using Jab;
                              public class MainViewModel { public MainViewModel() { } }
                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> f) { }
                              }
                              [ServiceProvider]
                              [Transient<MainView>]
                              public partial class AppContainer { }
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == Diagnostics.JVMF002);
    }

    [Fact]
    public async Task JVMF006_LifetimeMismatch()
    {
        const string source = """
                              using System;
                              using Jab;
                              public class MainViewModel { public MainViewModel() { } }
                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> f) { }
                              }
                              [ServiceProvider]
                              [Transient<MainView>]
                              [Singleton<System.Func<MainViewModel>>(Factory = nameof(CreateMainViewModel))]
                              public partial class AppContainer
                              {
                                  public static partial System.Func<MainViewModel> CreateMainViewModel();
                              }
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == Diagnostics.JVMF006);
    }

    [Fact]
    public async Task JVMF002_WrongDelegateRegistrationDoesNotSatisfyFactory()
    {
        const string source = """
                              using System;
                              using Jab;
                              public class MainViewModel { public MainViewModel(Guid id) { } }
                              public class MainView
                              {
                                  public MainView(Func<Guid, MainViewModel> f) { }
                              }
                              [ServiceProvider]
                              [Transient<MainView>]
                              [Transient<Func<int, MainViewModel>>(Factory = nameof(CreateMainViewModel))]
                              public partial class AppContainer
                              {
                                  public static partial Func<Guid, MainViewModel> CreateMainViewModel();
                              }
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == Diagnostics.JVMF002);
    }

    [Fact]
    public async Task JVMF001_ReportsOncePerView()
    {
        const string source = """
                              using System;
                              public class MainViewModel { public MainViewModel() { } }
                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> first) { }
                                  public MainView(Func<Guid, MainViewModel> second) { }
                              }
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.Single(diags.Where(d => d.Id == Diagnostics.JVMF001));
    }

    [Fact]
    public async Task JVMF007_ConflictingFactorySignatures()
    {
        const string source = """
                              using System;
                              using Jab;
                              using Jab.ViewModelFactory;
                              public class MainViewModel
                              {
                                  [InjectionConstructor]
                                  public MainViewModel() { }
                                  public MainViewModel(Guid id) { }
                              }
                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> first, Func<Guid, MainViewModel> second) { }
                              }
                              [ServiceProvider]
                              [Transient<MainView>]
                              public partial class AppContainer { }
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == Diagnostics.JVMF007);
    }

    [Fact]
    public async Task JVMF004_AmbiguousConstructors()
    {
        const string source = """
                              using System;
                              using Jab;
                              public class MainViewModel
                              {
                                  public MainViewModel() { }
                                  public MainViewModel(int x) { }
                              }
                              public class MainView
                              {
                                  public MainView(Func<MainViewModel> f) { }
                              }
                              [ServiceProvider]
                              [Transient<MainView>]
                              public partial class AppContainer { }
                              """;

        var diags = await GetDiagnosticsAsync(source);
        Assert.Contains(diags, d => d.Id == Diagnostics.JVMF004);
    }
}
