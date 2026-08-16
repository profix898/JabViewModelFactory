Jab.ViewModelFactory
==========
[![Nuget](https://img.shields.io/nuget/v/Jab.ViewModelFactory?style=flat-square&logo=nuget&color=blue)](https://www.nuget.org/packages/Jab.ViewModelFactory)

⚡️ Source generator + analyzers + code fixes that make **View-first MVVM** easy and reflection-free with [**Jab**](https://github.com/pakrym/jab) compile-time DI generator.

---

## Motivation

I love the **Jab compile-time DI generator**. I also like a **View-first** approach (instead of ViewModel-first) in MVVM. For me, it feels natural to navigate between views/pages (the view model is just the code-behind logic supporting the UI).

In many UI frameworks, the common pattern is to **map a ViewModel to its View at runtime** using reflection. That is simple and convenient, but it goes directly against the purpose of **Jab**: *eliminating runtime reflection and moving wiring to compile-time*.

This project supplements **Jab** by enabling **View-first MVVM with auto-registered viewmodels**:

- Views declare the ViewModel they need via a `Func<..., TVm>` constructor parameter.
- The **source generator** emits strongly-typed factory methods into your Jab container (or modules).
- The **analyzer/code fix** automatically adds the matching Jab registration for the ViewModel.
- The end result: **reflection-free View-first MVVM**, checked at build time, supported in Avalonia, WPF, WinUI, MAUI, or any XAML UI stack.

**Jab.ViewModelFactory** is about close-gap wiring between view and view model - but it's just as much about developer experience: making sure you don’t forget to register the view and its view model in the first place.

*See [DESIGN.md](./DESIGN.md) for design details, multi-provider rules, ignore/target attributes, and configuration.*

---

## Features

- 🔍 **Source Generator**  
  Emits factory methods for every `Func<..., TVm>` parameter in view constructors. The generator picks the correct ViewModel constructor, supports injected services, and respects `[InjectionConstructor]` when multiple matches exist.

- 🛠️ **Analyzer + Code Fixes**  
  Detects when a ViewModel is missing from the container, when constructors are ambiguous, or when attributes are out of sync. Offers code fixes to:
  - Add missing `[Transient<Func<..., TVm>>(Factory = ...)]` registrations and partial stubs.
  - Register unregistered views (JVMF001).
  - Mark the correct ViewModel constructor with `[InjectionConstructor]`.
  - Move registrations to a preferred provider when multiple containers exist (JVMF005).

- ⚖️ **Container/Module Support**  
  Factories and registrations can live in either `[ServiceProvider]` containers or `[ServiceProviderModule]` modules. Both are supported equally.

- 🎯 **Opt-in / opt-out**  
  `[ViewModelFactoryTarget]`, `[IgnoreViewModelFactory]`, `[IgnoreViewModelFactoryContainer]` — see [DESIGN.md](./DESIGN.md).

- 💯 **Framework-agnostic**  
  Works with Avalonia, WPF, WinUI, MAUI, or any UI framework. The only requirement: your view constructor has a `Func<..., TVm>` parameter.

---

## Why this matters

Traditionally, **View-first MVVM** is hard to wire up without reflection:

- Avalonia’s default **ViewLocator** for example reflects on a ViewModel type name, finds the corresponding View class, and instantiates it at runtime.
- That is simple, but it defeats the purpose of Jab’s compile-time DI. Reflection-based activation is slower, opaque, and harder to validate at build time.

With **Jab.ViewModelFactory**:

- ViewModels are constructed by Jab at compile time - **no reflection**.
- Views declare dependencies directly in their constructor (`Func<..., TVm>`).
- Everything is validated and wired up at **build time**, so you catch mistakes before shipping.

This combines the best of both worlds: the natural **View-first pattern** and Jab’s **reflection-free DI**.

---

## Quickstart

1. **Install the package**:

```sh
   dotnet add package Jab.ViewModelFactory
```

2. **Create your container**:

```csharp
   using Jab;

   [ServiceProvider]
   [Transient<MainView>]
   public partial class AppContainer { }
```

3. **Write your View** with a factory parameter:

```csharp
   public partial class MainView : UserControl
   {
       public MainView(Func<MainViewModel> vmFactory)
       {
           InitializeComponent();
           DataContext = vmFactory();
       }
   }
```

4. **Write your ViewModel**:

```csharp
   public class MainViewModel
   {
       public MainViewModel(ApiClient api, ILogger<MainViewModel> log) { }
   }
```

5. **Let Jab.ViewModelFactory do its work**:

   * Generator emits a factory in your container (partial method implementation).

   * Analyzer warns if the view or `Func<..., ViewModel>` isn’t registered.

   * Code fix adds:

  ```csharp
     [Transient<MainView>]
     [Transient<System.Func<MainViewModel>>(Factory = nameof(CreateMainViewModel))]
     public partial class AppContainer
     {
         public static partial System.Func<MainViewModel> CreateMainViewModel(ApiClient d0, ILogger<MainViewModel> d1);
     }
  ```

---

## Configuration

Optional MSBuild / `.editorconfig` properties (defaults are fine for most apps):

| Property | Default | Purpose |
|----------|---------|---------|
| `Jab.ViewModelFactoryFix_SortAttributes` | `true` | Pair/sort view + ViewModel registration attributes |
| `Jab.ViewModelFactory_PreferredProviderNameHint` | `UI` | Name substring for preferred provider (case-insensitive); empty disables |
| `Jab.ViewModelFactory_FactoryNameFormat` | `Create{ViewModel}` | Factory method name pattern |

Diagnostic severities: standard `.editorconfig` (`dotnet_diagnostic.JVMF005.severity = none`, etc.).

Details and examples: [DESIGN.md → Configuration](./DESIGN.md#configuration).

---

## Diagnostics

| ID | Summary | Typical fix |
|----|---------|-------------|
| **JVMF001** | View with factory delegate not registered | Register the view (code fix) |
| **JVMF002** | View registered, missing factory / stub | Add registration + stub (code fix) |
| **JVMF003** | No matching ViewModel constructor | Align ctor prefix with delegate args |
| **JVMF004** | Ambiguous ViewModel constructors | `[InjectionConstructor]` (code fix) |
| **JVMF005** | Registrations on non-preferred provider (Info) | Move to preferred host (code fix) |
| **JVMF006** | View vs factory lifetime mismatch (Warning) | Align Transient/Scoped/Singleton |

Full descriptions: [DESIGN.md → Diagnostics](./DESIGN.md#diagnostics-explained).

---

## Advanced Examples

### Parameterized ViewModel

```csharp
public class DetailView : UserControl
{
    public DetailView(Func<Guid, DetailViewModel> vmFactory)
    {
        DataContext = vmFactory(Guid.NewGuid());
    }
}

public class DetailViewModel
{
    // View provides Guid; other parameters are injected via DI
    public DetailViewModel(Guid id, ApiClient api, ILogger<DetailViewModel> log) { }
}
```

### Ambiguous Constructors

```csharp
public class SettingsViewModel
{
    [InjectionConstructor]
    public SettingsViewModel(ILogger<SettingsViewModel> log) { }
    public SettingsViewModel(ILogger<SettingsViewModel> log, IUserPreferences prefs) { }
}
```

### Multiple Containers

```csharp
[ServiceProviderModule]
[ViewModelFactoryTarget]
[Transient<LoginView>]
public partial class UiModule { }

[ServiceProvider]
[Import(typeof(UiModule))]
public partial class AppContainer { }
```

More patterns (ignore attributes, preferred-provider rules, mass-move): [DESIGN.md](./DESIGN.md).

---

## Avalonia: ViewLocator vs Jab.ViewModelFactory

**Avalonia’s default ViewLocator** maps ViewModel → View at runtime with reflection.

**With Jab.ViewModelFactory**, views request `Func<..., TVm>`, factories are generated at compile time, and registrations are validated at build time — no reflection.

---

## Status

🚧 Early preview. API and code-fix UX may evolve. Feedback and contributions are welcome.

---

## License
MIT (see LICENSE.txt).
