# Jab.ViewModelFactory

[![Nuget](https://img.shields.io/nuget/v/Jab.ViewModelFactory?style=flat-square&logo=nuget&color=blue)](https://www.nuget.org/packages/Jab.ViewModelFactory)

⚡️ Source generator + analyzers + code fixes that make **View-first MVVM** easy and reflection-free with the [**Jab**](https://github.com/pakrym/jab) compile-time DI generator.

---

## Motivation

I love the **Jab compile-time DI generator**. I also like a **View-first** approach (instead of ViewModel-first) in MVVM. For me, it feels natural to navigate between Views or pages; the ViewModel is the supporting UI logic.

In many UI frameworks, the common pattern is to **map a ViewModel to its View at runtime** using reflection. That is simple and convenient, but it goes directly against the purpose of **Jab**: *eliminating runtime reflection and moving wiring to compile time*.

This project supplements **Jab** by enabling **View-first MVVM with automatically registered ViewModel factories**:

- Views declare the ViewModel they need via a `Func<..., TViewModel>` constructor parameter or a custom delegate.
- The **source generator** emits strongly typed factory methods into the Jab container or module that owns the registration.
- The **analyzers and code fixes** add and validate the matching View and factory-delegate registrations.
- The result is **reflection-free View-first MVVM**, checked at build time and usable with Avalonia, WPF, WinUI, MAUI, or any constructor-driven UI stack.

**Jab.ViewModelFactory** closes the wiring gap between View and ViewModel, but it is just as much about developer experience: making sure you do not forget to register the View, its factory delegate, or the required factory method.

*See [DESIGN.md](./DESIGN.md) for the full concept, design rationale, placement rules, and advanced features.*

---

## Features

- 🔍 **Source Generator**
  Emits factory methods for every supported `Func<..., TViewModel>` or custom delegate parameter in explicit View constructors. The generator matches the correct ViewModel constructor, combines runtime arguments with injected services, and respects `[InjectionConstructor]` when multiple constructors match.

- 🛠️ **Analyzers + Code Fixes**
  Detect missing registrations, incomplete class stubs, constructor ambiguity, lifetime mismatches, misplaced registrations, and conflicting factory signatures. Code fixes can add View and factory-delegate registrations, add class partial stubs, mark an injection constructor, and move registrations to a preferred host.

- ⚖️ **Container and Module Support**
  Factories and registrations can live on partial class providers/modules or partial interface modules. Interface modules provide the scalable feature-oriented model on C# 11+ and a runtime with default interface members.

- 🎯 **Multi-project Placement and Opt-out Controls**
  `[ViewModelFactoryTarget]`, same-project preference, interface-module preference, configurable name hints, `[IgnoreViewModelFactory]`, and `[IgnoreViewModelFactoryContainer]` keep registrations predictable in larger solutions.

- 💯 **Framework-agnostic**
  Works with Avalonia, WPF, WinUI, MAUI, or any UI framework. The only requirement is a View constructor with a supported factory-delegate parameter.

---

## Why This Matters

Traditionally, **View-first MVVM** is hard to wire up without reflection:

- Avalonia's default **ViewLocator**, for example, reflects on a ViewModel type name, finds the corresponding View class, and instantiates it at runtime.
- That is simple, but it defeats the purpose of Jab's compile-time DI. Reflection-based activation is opaque and harder to validate at build time.

With **Jab.ViewModelFactory**:

- ViewModels are constructed through code generated for Jab: **no View/ViewModel reflection**.
- Views declare their dependency directly in the constructor as `Func<..., TViewModel>` or a custom delegate.
- Runtime navigation values remain normal delegate arguments, while services are injected by Jab.
- Registrations, constructor selection, lifetimes, and factory signatures are validated at **build time**, so mistakes are caught before shipping.

This combines the natural **View-first pattern** with Jab's **reflection-free compile-time DI**.

---

## Quickstart

1. **Install Jab and Jab.ViewModelFactory**:

```sh
dotnet add package Jab --version 0.12.0
dotnet add package Jab.ViewModelFactory
```

2. **Create your container** and register the View:

```csharp
using Jab;

[ServiceProvider]
[Transient<MainView>]
public partial class AppContainer
{
}
```

3. **Write your View** with a factory parameter:

```csharp
public partial class MainView : UserControl
{
    public MainView(Func<MainViewModel> viewModelFactory)
    {
        InitializeComponent();
        DataContext = viewModelFactory();
    }
}
```

4. **Write your ViewModel** with its normal service dependencies:

```csharp
public sealed class MainViewModel
{
    public MainViewModel(ApiClient api, ILogger<MainViewModel> logger)
    {
    }
}
```

5. **Let Jab.ViewModelFactory do its work**:
- The analyzer reports that the registered View is missing its exact factory-delegate registration and class partial stub.
- The code fix completes the container:

```csharp
[ServiceProvider]
[Transient<MainView>]
[Transient<Func<MainViewModel>>(Factory = nameof(CreateMainViewModel))]
public partial class AppContainer
{
    public static partial Func<MainViewModel> CreateMainViewModel(ApiClient d0, ILogger<MainViewModel> d1);
}
```

- The generator emits the matching partial implementation:

```csharp
public partial class AppContainer
{
    public static partial Func<MainViewModel> CreateMainViewModel(ApiClient d0, ILogger<MainViewModel> d1)
    {
        return () => new MainViewModel(d0, d1);
    }
}
```

Jab injects `ApiClient` and `ILogger<MainViewModel>` into the generated factory method. The View receives a simple `Func<MainViewModel>` and creates its ViewModel without reflection.

## Advanced Examples

### Parameterized ViewModel

Factory parameters before the ViewModel result are supplied by the View. Remaining constructor parameters are injected by Jab:

```csharp
public sealed class DetailView : UserControl
{
    public DetailView(Func<Guid, DetailViewModel> viewModelFactory)
    {
        DataContext = viewModelFactory(Guid.NewGuid());
    }
}

public sealed class DetailViewModel
{
    // The View provides Guid; Jab injects the remaining services.
    public DetailViewModel(Guid id, ApiClient api, ILogger<DetailViewModel> logger)
    {
    }
}
```

The analyzer/code fix completes the registration and class stub:

```csharp
[Transient<DetailView>]
[Transient<Func<Guid, DetailViewModel>>(Factory = nameof(CreateDetailViewModel))]
public partial class AppContainer
{
    public static partial Func<Guid, DetailViewModel> CreateDetailViewModel(ApiClient d0, ILogger<DetailViewModel> d1);
}
```

The generator emits the implementation:

```csharp
public partial class AppContainer
{
    public static partial Func<Guid, DetailViewModel> CreateDetailViewModel(ApiClient d0, ILogger<DetailViewModel> d1)
    {
        return (Guid a0) => new DetailViewModel(a0, d0, d1);
    }
}
```

The generated method receives only DI services. It returns the delegate used by the View, and that delegate receives the runtime `Guid`.

## Scaling to Feature Modules

Large solutions can place each feature's View registrations and factories on a partial interface module:

```csharp
[ServiceProviderModule]
[Transient<ChatView>]
[Transient<Func<ChatViewModel>>(Factory = nameof(CreateChatViewModel))]
public partial interface IChatUIModule
{
    public static partial Func<ChatViewModel> CreateChatViewModel(IChatApi d0);
}

[ServiceProvider]
[Import(typeof(IChatUIModule))]
public partial class AppContainer
{
}
```

The generator emits the matching `public static partial` implementation on `IChatUIModule`; the app host only imports the module. User-visible stubs are required so Jab can resolve `Factory = nameof(...)` (generators cannot see each other). This workflow requires **C# 11+** and a runtime with default interface members. Class hosts support **C# 9+**, using Jab's non-generic `typeof(...)` registrations below C# 11.

See [DESIGN.md - Placement and host models](./DESIGN.md#placement-and-host-models) for the Jab rule behind this layout and the complete multi-project behavior.

## Diagnostics at a Glance

| ID          | Meaning                                                                |
| ----------- | ---------------------------------------------------------------------- |
| **JVMF001** | View with a factory delegate is not registered                         |
| **JVMF002** | Registered View is missing its delegate registration and/or class stub |
| **JVMF003** | No ViewModel constructor matches the runtime argument prefix           |
| **JVMF004** | Multiple ViewModel constructors match                                  |
| **JVMF005** | Registrations are on a non-preferred host                              |
| **JVMF006** | View and delegate registrations use different lifetimes                |
| **JVMF007** | Factory requests collide on the same C# method signature               |

Full behavior and fixes: [DESIGN.md - Diagnostics and code fixes](./DESIGN.md#diagnostics-and-code-fixes).

## Configuration

| Property                                         | Default             | Purpose                                                |
| ------------------------------------------------ | ------------------- | ------------------------------------------------------ |
| `Jab.ViewModelFactory_PreferredProviderNameHint` | `UI`                | Preferred host name substring; empty disables the hint |
| `Jab.ViewModelFactory_FactoryNameFormat`         | `Create{ViewModel}` | Factory method name pattern                            |

Diagnostic severity uses standard `.editorconfig` keys:

```ini
dotnet_diagnostic.JVMF005.severity = none
```

Configuration details: [DESIGN.md - Configuration](./DESIGN.md#configuration).

## Current Scope

- Factory-emission hosts are top-level, non-generic partial classes or interfaces.
- Views need explicit constructor declarations in the consuming compilation.
- Cross-document and choice-based fixes intentionally do not offer Fix All where concurrent edits would be unsafe.

See [DESIGN.md - Current limitations](./DESIGN.md#current-limitations) for details.

## Status

Early preview. API and code-fix UX may evolve; feedback and contributions are welcome.

## License

MIT (see `LICENSE.txt`).
