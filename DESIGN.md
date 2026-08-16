# Jab.ViewModelFactory - Conceptual and Internal Design Documentation

This document outlines the **motivation**, **core concepts**, **design rationale**, and **technical implementation details** of the `Jab.ViewModelFactory` project. It is intended for contributors, advanced users, and library maintainers who want to understand not just how to use the library, but how it works internally and why certain decisions were made.

For a short installation and getting-started guide, see [README.md](./README.md).

---

## 📊 Background and Motivation

### Jab in a Nutshell

[Jab](https://github.com/pakrym/jab) is a **compile-time dependency injection (DI) generator** for C#. It enables high-performance, zero-reflection DI by emitting container logic during compilation. Unlike traditional runtime DI frameworks, Jab does **not rely on runtime reflection**, making it a natural fit for AOT scenarios and applications that want their object graph validated at build time.

### MVVM Patterns: ViewModel-First vs View-First

In most XAML-based UI frameworks, such as Avalonia, WPF, MAUI, and WinUI, MVVM can be composed in two primary directions:

- **ViewModel-first:** The application creates a ViewModel, and a runtime mechanism such as Avalonia's `ViewLocator` finds and instantiates the corresponding View.
- **View-first:** The application or navigation system creates the View directly, and the View obtains its ViewModel through constructor injection or a factory.

### The Problem

Framework templates often use a **ViewModel-first** approach backed by a `ViewLocator` pattern:

- The ViewLocator inspects the type of the `DataContext`.
- It applies a naming convention to find the corresponding View type.
- It uses **reflection** to instantiate that View.

While convenient, this approach defeats the **core purpose of Jab**: avoiding runtime reflection and shifting dependency wiring to compile time.

Directly injecting a ViewModel into a View solves only the simplest case. A detail screen may require an ID known only when the user navigates, while its API clients, loggers, and other services should still come from DI.

### The Solution

`Jab.ViewModelFactory` bridges this gap with a **View-first MVVM approach** that works **without View/ViewModel reflection** and preserves Jab's compile-time guarantees. It does so by:

- recognizing Views that request ViewModels through `Func<..., TViewModel>` or custom delegate constructor parameters,
- generating strongly typed factory methods that combine runtime values with Jab-injected services,
- analyzing View registrations, factory registrations, lifetimes, and constructor selection,
- offering conservative code fixes that complete or move registrations in the appropriate Jab host.

The relationship remains explicit: the View declares exactly which factory it needs, and Jab supplies that factory through the generated container.

### Design Goals

Jab.ViewModelFactory follows a few deliberate principles:

- **Preserve Jab's compile-time model.** View/ViewModel composition should not introduce reflection or a runtime service registry.
- **Keep the View-first relationship explicit.** A View declares the exact ViewModel factory it needs in its constructor.
- **Separate runtime values from services.** Navigation values are delegate arguments; infrastructure dependencies remain Jab-injected constructor parameters.
- **Follow Jab's ownership rules.** Registrations and factory methods live on the type Jab resolves them from.
- **Prefer diagnostics over hidden conventions.** Missing registrations, ambiguous constructors, lifetime differences, and signature conflicts are reported during compilation.
- **Keep automated edits conservative.** Unsafe Fix All operations are disabled rather than applying competing cross-document changes.

---

## 📐 Core Concepts

### View Declares Its ViewModel as a Factory

Any explicit View constructor parameter that is either:

- `Func<TViewModel>`,
- `Func<T1, ..., TViewModel>`, or
- a custom delegate returning a ViewModel

is a ViewModel factory request. For example:

```csharp
public class CustomerView : UserControl
{
    public CustomerView(Func<Guid, CustomerViewModel> factory)
    {
        DataContext = factory(Guid.NewGuid());
    }
}
```

The last `Func` type argument is the ViewModel. Earlier arguments are (optional) runtime arguments supplied when the delegate is invoked.

### Why use a factory delegate?

Direct ViewModel injection works only when every value is known to DI when the View is constructed. A delegate adds a clean boundary for values known later or owned by the UI flow:

- selected entity IDs,
- route or navigation parameters,
- user-entered values,
- per-operation options.

The delegate still remains strongly typed and registered through Jab. It does not become a service-locator escape hatch: the View supplies only the declared runtime arguments, while Jab supplies the remaining constructor dependencies.

### Generator Emits a ViewModel Factory

For a class host, the generator emits a partial implementation that **returns the requested delegate**:

```csharp
public static partial Func<Guid, CustomerViewModel> CreateCustomerViewModel(
    ICustomerApi api,
    ILogger<CustomerViewModel> logger)
{
    return (Guid id) => new CustomerViewModel(id, api, logger);
}
```

Key points:

- The **ViewModel constructor** takes runtime values first, followed by DI-injected services.
- The **factory method** receives only services that Jab can inject.
- The returned `Func` receives runtime values from the View and combines both groups when creating the ViewModel.
- The generated method is strongly typed and called through Jab's normal factory registration mechanism.

### Constructor prefix matching

Runtime arguments must be the first parameters of the selected ViewModel constructor. Remaining parameters are injected by Jab.

For `Func<Guid, CustomerViewModel>`:

```csharp
public CustomerViewModel(Guid id, ICustomerApi api) // valid
public CustomerViewModel(ICustomerApi api, Guid id) // invalid: runtime prefix does not match
```

If exactly one public constructor matches, it is selected. If several match, one must be marked `[InjectionConstructor]`. Marking multiple matching constructors remains ambiguous.

### Register the delegate, not only the ViewModel

The View asks Jab for `Func<..., TViewModel>`, so that exact delegate type is registered:

```csharp
[Transient<Func<Guid, CustomerViewModel>>(Factory = nameof(CreateCustomerViewModel))]
```

Registering only `CustomerViewModel` does not satisfy the View constructor.

### Analyzer and Code Fix Complete the Registration

Starting from a registered View:

```csharp
[ServiceProvider]
[Transient<CustomerView>]
public partial class AppContainer
{
}
```

JVMF002 reports the missing delegate registration and class stub. Its code fix produces:

```csharp
[ServiceProvider]
[Transient<CustomerView>]
[Transient<Func<Guid, CustomerViewModel>>(Factory = nameof(CreateCustomerViewModel))]
public partial class AppContainer
{
    public static partial Func<Guid, CustomerViewModel> CreateCustomerViewModel(
        ICustomerApi d0,
        ILogger<CustomerViewModel> d1);
}
```

The registration is for `Func<Guid, CustomerViewModel>`, not `CustomerViewModel`, because that is the service type requested by the View and returned by the Jab factory method.

### View, delegate registration, and factory belong together

Jab resolves `Factory = nameof(CreateX)` on the type that owns the registration attribute. If an interface module owns the attribute, Jab generates a call such as:

```csharp
ICustomerUIModule.CreateCustomerViewModel(this.GetService<ICustomerApi>());
```

Therefore these items must be co-located on the same Jab type:

1. the View lifetime registration,
2. the delegate lifetime registration with `Factory = nameof(...)`,
3. the factory method Jab invokes.

This placement rule is the foundation for both class hosts and interface modules.

---

## 🤖 Feature Set and Capabilities

### 1. Source Generator

- Detects explicit View constructors containing `Func<..., TViewModel>` or custom factory delegates.
- Processes every non-ignored factory parameter, including multiple factories on one View.
- Finds a public ViewModel constructor whose parameter prefix matches the runtime delegate arguments.
- Uses exactly one `[InjectionConstructor]` to disambiguate multiple matching constructors.
- Splits ViewModel constructor parameters into:
  - **runtime/custom arguments** supplied when the View invokes the delegate,
  - **injected arguments** supplied by Jab to the generated factory method.
- Emits partial implementations on class hosts and concrete static methods on eligible interface modules.
- Emits factories only on hosts that register the corresponding View locally.
- Suppresses invalid generation when class stubs are missing or callable signatures collide.

### 2. Analyzer

- **JVMF001:** View with a factory-delegate parameter is not registered.
- **JVMF002:** Registered View is missing the exact delegate registration, factory name, and/or class partial stub.
- **JVMF003:** No public ViewModel constructor matches the runtime prefix.
- **JVMF004:** Multiple ViewModel constructors match and are not uniquely disambiguated.
- **JVMF005:** VMF registrations are on a non-preferred provider.
- **JVMF006:** View and delegate registrations use different lifetimes.
- **JVMF007:** Factory requests collapse to the same callable C# method signature.

Diagnostics carry semantic information used by code fixes and are reported at source locations suitable for IDE integration.

### 3. Code Fix Providers

- **AddViewModelRegistrationFixProvider** for JVMF002:
  - inserts the exact `Func` or custom delegate registration,
  - offers `Transient`, `Scoped`, and `Singleton`, with the View lifetime first,
  - adds a matching partial definition for class hosts,
  - adds attributes only for interface hosts.
- **AddViewRegistrationFixProvider** for JVMF001:
  - registers the View and its delegate factory on the preferred host,
  - uses generic Jab attributes on C# 11+ and `typeof(...)` syntax below C# 11.
- **InjectionConstructorFixProvider** for JVMF004:
  - marks the constructor selected by the user with `[InjectionConstructor]`.
- **MoveRegistrationsToPreferredProviderFixProvider** for JVMF005:
  - moves one source host's VMF registrations and class stubs to its preferred destination.

### 4. Multi-Container and Multi-Project Support

- Works with class `[ServiceProvider]` roots and class/interface `[ServiceProviderModule]` modules.
- Keeps imported registrations on the module that declares them instead of duplicating factories on importers.
- Prefers explicit targets, same-project hosts, eligible interface modules, configured name hints, and nearby documents in deterministic order.
- Excludes `[IgnoreViewModelFactoryContainer]` hosts from emission and destination selection.

---

## 📆 Design Decisions and Rationale

### ✅ Use `Func<..., TViewModel>` or a Custom Delegate

Why use a factory instead of direct ViewModel injection?

- It supports **runtime arguments** such as IDs, route values, and user input.
- It keeps service dependencies under Jab's control.
- It gives the View a narrow, strongly typed creation contract.
- It avoids a runtime service locator and does not require View/ViewModel reflection.

### ✅ Register `Func<..., TViewModel>`, Not Only `TViewModel`

The View requests the delegate, and Jab's `Factory` method must return the registered service type. Registering the exact delegate therefore:

- matches the View constructor dependency,
- matches the generated factory return type,
- captures injected services while leaving runtime values to the caller.

### ✅ Generate Into the Registration Owner

Both class hosts and interface modules can own View/factory registrations. Emission follows that owner because Jab resolves `Factory = nameof(...)` on the declaring type.

- Root containers suit small applications and centralized composition.
- Feature modules suit large, multi-project solutions.
- Imported registrations remain owned by the imported module.

### ✅ Use Constructor Prefix Matching

The factory delegate defines the runtime prefix; the selected ViewModel constructor appends injected services:

```csharp
public CustomerViewModel(Guid id, ICustomerApi api, ILogger logger) // valid
public CustomerViewModel(ICustomerApi api, Guid id, ILogger logger) // invalid: Guid is not first
```

This convention is simple, deterministic, and visible in the type signatures. If multiple constructors match, exactly one `[InjectionConstructor]` is required.

### ✅ Keep Registration Pairs Adjacent Without Reordering User Code

Code fixes insert the delegate registration next to the matching View registration when possible:

```csharp
[Transient<CustomerView>]
[Transient<Func<Guid, CustomerViewModel>>(Factory = nameof(CreateCustomerViewModel))]
```

Earlier versions experimented with broad attribute sorting. That behavior was removed because reordering unrelated attributes and combining cross-document edits was too invasive. Current fixes make the smallest local edit and preserve the surrounding layout.

### ✅ Prefer Conservative Code Fixes

Fix All is unavailable for operations where several diagnostics can target the same document or where a human choice is required. It is safer to offer reliable single fixes than a bulk operation that can overwrite registrations or mark multiple constructors.

---

## Placement and Host Models

### Class host

A class `[ServiceProvider]` or class `[ServiceProviderModule]` uses the normal partial-method pattern:

```csharp
[ServiceProvider]
[Transient<MainView>]
[Transient<Func<MainViewModel>>(Factory = nameof(CreateMainViewModel))]
public partial class AppContainer
{
    public static partial Func<MainViewModel> CreateMainViewModel(
        ApiClient d0,
        ILogger<MainViewModel> d1);
}
```

The user declaration provides the partial method definition. Jab.ViewModelFactory emits the matching partial implementation.

Class hosts support C# 9+. When the project language version is below C# 11, registration code fixes use Jab's non-generic form:

```csharp
[Transient(typeof(Func<MainViewModel>), Factory = nameof(CreateMainViewModel))]
```

### Interface module

Feature-oriented solutions can offload registrations and factories to a partial interface module:

```csharp
[ServiceProviderModule]
[Transient<ChatView>]
[Transient<Func<ChatViewModel>>(Factory = nameof(CreateChatViewModel))]
public partial interface IChatUIModule
{
}
```

Jab.ViewModelFactory emits a concrete static method, not a partial method:

```csharp
public partial interface IChatUIModule
{
    public static Func<ChatViewModel> CreateChatViewModel(IChatApi d0)
    {
        return () => new ChatViewModel(d0);
    }
}
```

The application container only imports the module:

```csharp
[ServiceProvider]
[Import(typeof(IChatUIModule))]
public partial class AppContainer
{
}
```

Requirements:

- C# 11+ for Jab's generic registration attributes,
- a runtime supporting default interface members, such as .NET 7+,
- a `partial` interface declaration.

When those requirements are not met, interface modules are not factory destinations and host selection remains class-only.

### Local registrations only

Factory emission follows registrations declared directly on a host. Imported registrations do not cause duplicate methods on the importing class.

This is intentional:

- the module owns the `Factory` attribute,
- Jab calls the module's factory,
- the app host should not receive a second implementation for the imported View.

Registering the same View on both a module and its importing host creates two local registrations and therefore two legitimate emission sites. Avoid that unless both are intentional.

### Unsupported placement

The following arrangement does not satisfy Jab:

```csharp
// Factory attribute is on the interface...
[ServiceProviderModule]
[Transient<Func<ChatViewModel>>(Factory = nameof(CreateChatViewModel))]
public interface IChatUIModule { }

// ...but the method exists only on the importing class.
public partial class AppContainer
{
    public static Func<ChatViewModel> CreateChatViewModel(...) => ...;
}
```

Jab looks for `CreateChatViewModel` on `IChatUIModule` and reports `JAB0003`.

## Source Generator

### Discovery

The generator examines explicit View constructor declarations in the consuming compilation. Every non-ignored factory-delegate parameter becomes a factory request.

Supported delegate shapes:

- all `System.Func` arities,
- custom delegate types,
- multiple factory parameters on one View constructor,
- overloads when their generated C# method signatures are distinct.

### Constructor selection

For each request, the generator:

1. extracts the runtime argument types from the delegate,
2. finds public ViewModel constructors whose parameter prefix matches those types,
3. honors exactly one `[InjectionConstructor]`,
4. treats the remaining constructor parameters as Jab-injected dependencies.

JVMF003 and JVMF004 describe failed or ambiguous selection.

### Emission conditions

A factory is emitted only when:

- the host is a supported top-level, non-generic partial class or interface,
- the View is registered locally on that host,
- the host is not marked `[IgnoreViewModelFactoryContainer]`,
- the View/constructor/parameter is not ignored,
- constructor selection succeeds,
- a class host contains an exact public static partial definition,
- no generated callable signature collision exists.

For class hosts, matching the exact partial definition prevents the generator from emitting invalid orphan implementations.

### Factory naming

The default method name is `Create{ViewModel}`. It can be changed through `Jab.ViewModelFactory_FactoryNameFormat`.

```xml
<Jab.ViewModelFactory_FactoryNameFormat>Make{ViewModel}</Jab.ViewModelFactory_FactoryNameFormat>
```

Invalid configured identifiers fall back to the default `Create{ViewModel}` form.

### Signature collisions

C# cannot overload methods by return type alone. Different delegate requests can therefore collapse to the same callable factory signature. JVMF007 reports this and the generator suppresses the conflicting methods instead of emitting invalid C#.

Use a different ViewModel/factory name or make the injected parameter signatures distinct.

## Public Attributes

The package is analyzer-only, so its public attributes are generated into each consuming compilation under `Jab.ViewModelFactory`.

| Attribute                           | Targets                            | Purpose                                                       |
| ----------------------------------- | ---------------------------------- | ------------------------------------------------------------- |
| `[InjectionConstructor]`            | Constructor                        | Select exactly one matching ViewModel constructor             |
| `[IgnoreViewModelFactory]`          | View class, constructor, parameter | Exclude all or part of a View from discovery                  |
| `[IgnoreViewModelFactoryContainer]` | Class, interface                   | Exclude a Jab host from emission and preferred-host selection |
| `[ViewModelFactoryTarget]`          | Class, interface                   | Make a Jab host the explicit preferred registration target    |

### Ignore examples

```csharp
[IgnoreViewModelFactory]
public partial class ManualShell : UserControl
{
}

public partial class HostView : UserControl
{
    public HostView(
        [IgnoreViewModelFactory] Func<SpecialViewModel> manualFactory,
        Func<MainViewModel> generatedFactory)
    {
    }
}

[ServiceProviderModule]
[IgnoreViewModelFactoryContainer]
public partial interface INonUIModule
{
}
```

## Multi-Project Provider Selection

JVMF001 and JVMF005 need a deterministic destination when several Jab hosts exist. The shared order is:

1. `[ViewModelFactoryTarget]`
2. same project/assembly as the View, when known
3. eligible interface module
4. configured name hint, default `UI`, case-insensitive
5. folder proximity for editable solution documents
6. stable type name

Containers marked `[IgnoreViewModelFactoryContainer]` are excluded.

The explicit target is authoritative. In large solutions, same-project interface modules naturally win over distant app-root classes.

### JVMF005 move behavior

JVMF005 reports registrations on a non-preferred host. Its code fix moves the affected View and delegate registrations to the selected host:

- class destination: attributes plus matching partial definitions,
- interface destination: attributes only; the generator provides concrete static methods,
- source class definitions are removed after their registrations move,
- destination validity is checked before source edits are applied.

The move uses the View identities carried by the diagnostic and supports generic, qualified generic, and non-generic `typeof(...)` Jab registration syntax.

Fix All is intentionally unavailable because multiple cross-document moves can edit the same destination concurrently and overwrite each other.

## Diagnostics and Code Fixes

| ID          | Severity | Meaning                                                                                | Code-fix behavior                                                                            |
| ----------- | -------- | -------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------- |
| **JVMF001** | Error    | A View requests a factory delegate but is not registered                               | Adds the View and delegate registration to the preferred host; adds a class stub when needed |
| **JVMF002** | Error    | A registered View lacks the exact delegate registration/factory name and/or class stub | Adds the missing registration and class stub; interface hosts receive attributes only        |
| **JVMF003** | Error    | No public ViewModel constructor matches the runtime prefix                             | Align the delegate arguments and constructor prefix                                          |
| **JVMF004** | Error    | Constructor selection is ambiguous                                                     | Offers `[InjectionConstructor]` on the chosen constructor                                    |
| **JVMF005** | Info     | VMF registrations are on a non-preferred host                                          | Moves one source host to its preferred destination                                           |
| **JVMF006** | Warning  | View and delegate registrations use different lifetimes                                | Align `Transient`, `Scoped`, or `Singleton`                                                  |
| **JVMF007** | Error    | Factory requests produce the same callable C# signature                                | Change naming or signatures; conflicting generation is suppressed                            |

Code fixes preserve the View lifetime as the first JVMF002 option. Registration attributes are fully qualified, avoiding dependency on `using Jab;`.

Fix All is intentionally unavailable for:

- JVMF001 and JVMF005 cross-document edits,
- JVMF002 edits that can converge on shared hosts,
- JVMF004 because constructor selection is a user choice.

## Advanced Scenarios

### Custom delegate

```csharp
public delegate DetailViewModel DetailViewModelFactory(Guid id);

public sealed class DetailView : UserControl
{
    public DetailView(DetailViewModelFactory factory)
    {
        DataContext = factory(CurrentId);
    }
}
```

Custom delegates follow the same runtime-prefix and injected-suffix rules as `Func`.

### Multiple factories on one View

```csharp
public DashboardView(
    Func<SummaryViewModel> summary,
    Func<Guid, DetailViewModel> detail)
{
}
```

Each parameter is analyzed and generated independently. JVMF007 protects against invalid method collisions.

### Multiple matching constructors

```csharp
public sealed class SettingsViewModel
{
    [InjectionConstructor]
    public SettingsViewModel(ILogger<SettingsViewModel> logger)
    {
    }

    public SettingsViewModel(
        ILogger<SettingsViewModel> logger,
        IUserPreferences preferences)
    {
    }
}
```

Exactly one matching constructor may carry `[InjectionConstructor]`.

### Lifetime consistency

The View and the delegate should normally share a lifetime:

```csharp
[Scoped<EditorView>]
[Scoped<Func<Guid, EditorViewModel>>(Factory = nameof(CreateEditorViewModel))]
```

JVMF006 warns when they differ.

## Configuration

The package ships `buildTransitive/Jab.ViewModelFactory.props`, exposing supported MSBuild properties to the analyzer and generator.

### Preferred provider name hint

`Jab.ViewModelFactory_PreferredProviderNameHint` defaults to `UI`. Matching is case-insensitive; an empty value disables the heuristic.

```xml
<PropertyGroup>
  <Jab.ViewModelFactory_PreferredProviderNameHint>Presentation</Jab.ViewModelFactory_PreferredProviderNameHint>
</PropertyGroup>
```

### Factory name format

`Jab.ViewModelFactory_FactoryNameFormat` defaults to `Create{ViewModel}`.

```xml
<PropertyGroup>
  <Jab.ViewModelFactory_FactoryNameFormat>Build{ViewModel}</Jab.ViewModelFactory_FactoryNameFormat>
</PropertyGroup>
```

### Diagnostic severity

Use standard Roslyn `.editorconfig` keys:

```ini
dotnet_diagnostic.JVMF005.severity = none
dotnet_diagnostic.JVMF006.severity = error
```

## Packaging and Compatibility

- Jab.ViewModelFactory targets `netstandard2.0` as an analyzer/code-fix assembly.
- The package ships under `analyzers/dotnet/cs`; it has no runtime library dependency.
- Public attributes are source-generated into consumers.
- Jab is installed separately; the current verified version is **Jab 0.12.0**.
- Interface-module factories require C# 11+ and a DIM-capable runtime.
- Class-host factories require C# 9+ because public non-void partial methods are used.

## Current Limitations

- Factory-emission hosts must be top-level, non-generic partial classes or interfaces.
- View discovery requires explicit constructor declarations in the consuming compilation.
- Primary-constructor Views and Views available only through metadata references are skipped.
- By-reference delegate/constructor shapes are not a primary supported scenario.
- Code-fix tests are less comprehensive than generator/analyzer tests; risky Fix All implementations are disabled instead of approximated.
- Avalonia XAML tooling may warn that DI-only Views have no parameterless public constructor. Runtime creation through Jab remains valid.

## Implementation Map

| Component                                    | Responsibility                                            |
| -------------------------------------------- | --------------------------------------------------------- |
| `JabViewModelFactoryGenerator`               | Public attribute source and scoped factory emission       |
| `JabViewModelFactoryAnalyzer`                | JVMF001-JVMF007 analysis                                  |
| `Diagnostics`                                | Descriptor definitions                                    |
| `ViewModelFactoryInfo`                       | Shared constructor selection, naming, and method matching |
| `DelegateTypeHelper`                         | `System.Func` and custom delegate shape detection         |
| `JabRegistrationHelper`                      | Exact local/imported Jab registration parsing             |
| `ProviderSelection`                          | Multi-project preferred-host ranking                      |
| `InterfaceHostSupport`                       | C# and runtime capability gate for interface modules      |
| Code-fix providers                           | Registration, constructor, and preferred-host edits       |
| `buildTransitive/Jab.ViewModelFactory.props` | Analyzer-visible configuration properties                 |

## ViewLocator Compared with View-first Composition

An Avalonia-style ViewLocator starts from a ViewModel and discovers the View at runtime. Jab.ViewModelFactory starts from the View and makes the ViewModel factory an explicit constructor dependency.

The trade-off is deliberate:

- ViewLocator minimizes registration code but defers mistakes to runtime.
- Jab.ViewModelFactory requires explicit Jab registrations but validates the composition during compilation.
- View-first factories naturally carry runtime navigation values without giving up DI for services.

## Summary

Jab.ViewModelFactory extends Jab's compile-time composition model to View-first MVVM:

- Views explicitly request ViewModel factories.
- Runtime arguments and injected services are combined in generated code.
- Registrations and factories stay on the Jab type that owns them.
- Class hosts provide a simple single-container model.
- Interface modules provide a scalable feature-oriented model.
- Analyzers and conservative code fixes keep the model valid without relying on runtime reflection.
