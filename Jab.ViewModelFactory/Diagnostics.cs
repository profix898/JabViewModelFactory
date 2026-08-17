using Microsoft.CodeAnalysis;

namespace Jab.ViewModelFactory;

/// <summary>
/// Diagnostic IDs and descriptors emitted by the Jab.ViewModelFactory analyzers.
/// </summary>
/// <remarks>
/// Diagnostic IDs follow the pattern JVMF### where:
/// <list type="bullet">
///   <item><description>JVMF001 - View not registered in any provider</description></item>
///   <item><description>JVMF002 - Missing ViewModel registration for a view</description></item>
///   <item><description>JVMF003 - No matching ViewModel constructor</description></item>
///   <item><description>JVMF004 - Ambiguous ViewModel constructors</description></item>
///   <item><description>JVMF005 - View/ViewModel registrations on a non-preferred provider</description></item>
///   <item><description>JVMF006 - View and ViewModel factory lifetime mismatch</description></item>
///   <item><description>JVMF007 - Conflicting generated factory method signatures</description></item>
/// </list>
/// Severities can be overridden via <c>.editorconfig</c> (e.g. <c>dotnet_diagnostic.JVMF005.severity = none</c>).
/// </remarks>
public static class Diagnostics
{
    private const string Category = "JabViewModelFactory";

    /// <summary>View/ViewModel not registered in any container/module.</summary>
    public const string JVMF001 = nameof(JVMF001);

    /// <summary>ViewModel registration missing for a registered view.</summary>
    public const string JVMF002 = nameof(JVMF002);

    /// <summary>No ViewModel constructor matches the runtime parameter prefix.</summary>
    public const string JVMF003 = nameof(JVMF003);

    /// <summary>Multiple ViewModel constructors match the runtime parameter prefix.</summary>
    public const string JVMF004 = nameof(JVMF004);

    /// <summary>VMF registrations live on a non-preferred provider when a preferred host exists.</summary>
    public const string JVMF005 = nameof(JVMF005);

    /// <summary>View and corresponding Func factory use different Jab lifetimes.</summary>
    public const string JVMF006 = nameof(JVMF006);

    /// <summary>Two requested factories would have the same C# method signature.</summary>
    public const string JVMF007 = nameof(JVMF007);

    /// <summary>
    /// Reported when a view with a factory-delegate constructor parameter
    /// isn't registered in any <c>[ServiceProvider]</c> or <c>[ServiceProviderModule]</c>.
    /// </summary>
    public static readonly DiagnosticDescriptor NotRegisteredAnywhere = new DiagnosticDescriptor(JVMF001, "View/ViewModel not registered in any Jab provider/module",
                                                                                                 "Register '{0}' (and its ViewModel) in a [ServiceProvider] or [ServiceProviderModule]",
                                                                                                 Category, DiagnosticSeverity.Error, true);

    /// <summary>
    /// Reported when a provider/module has a view registered but is missing
    /// the corresponding factory-delegate registration with a Factory.
    /// </summary>
    public static readonly DiagnosticDescriptor MissingViewModelRegistration = new DiagnosticDescriptor(JVMF002, "Missing Jab ViewModel registration",
                                                                                                        "Register the factory delegate for '{0}' with its configured Factory method (and add the partial stub if missing)",
                                                                                                        Category, DiagnosticSeverity.Error, true);

    /// <summary>
    /// Reported when a ViewModel has no public constructor whose first N parameters
    /// match the runtime types from the factory delegate signature.
    /// </summary>
    public static readonly DiagnosticDescriptor NoMatchingCtor = new DiagnosticDescriptor(JVMF003, "No matching ViewModel constructor",
                                                                                          "No public constructor on '{0}' matches the runtime parameter prefix of length {1}",
                                                                                          Category, DiagnosticSeverity.Error, true,
                                                                                          customTags: WellKnownDiagnosticTags.CompilationEnd);

    /// <summary>
    /// Reported when multiple ViewModel constructors match the runtime prefix.
    /// Use <c>[InjectionConstructor]</c> to disambiguate.
    /// </summary>
    public static readonly DiagnosticDescriptor AmbiguousCtors = new DiagnosticDescriptor(JVMF004, "Multiple matching ViewModel constructors",
                                                                                          "Multiple constructors on '{0}' match the runtime parameter prefix. Mark one with [InjectionConstructor].",
                                                                                          Category, DiagnosticSeverity.Error, true,
                                                                                          customTags: WellKnownDiagnosticTags.CompilationEnd);

    /// <summary>
    /// Reported when view/ViewModel factory registrations are on a provider that is not the preferred
    /// VMF host while another preferred host exists.
    /// </summary>
    public static readonly DiagnosticDescriptor RegistrationsOnNonPreferredProvider =
        new DiagnosticDescriptor(JVMF005, "ViewModelFactory registrations on non-preferred provider",
                                 "Move view/ViewModel factory registrations from '{0}' to preferred provider '{1}'", Category, DiagnosticSeverity.Info, true,
                                 customTags: WellKnownDiagnosticTags.CompilationEnd);

    /// <summary>
    /// Reported when a view and its corresponding factory-delegate registration use different lifetimes
    /// (e.g. Transient view with Singleton Func factory).
    /// </summary>
    public static readonly DiagnosticDescriptor LifetimeMismatch = new DiagnosticDescriptor(JVMF006, "View and ViewModel factory lifetime mismatch",
                                                                                            "View '{0}' is registered as {1} but its factory is registered as {2}; prefer matching lifetimes",
                                                                                            Category, DiagnosticSeverity.Warning, true);

    /// <summary>
    /// Reported when factory naming and injected dependencies produce methods that differ only by return type.
    /// </summary>
    public static readonly DiagnosticDescriptor ConflictingFactorySignatures = new DiagnosticDescriptor(JVMF007, "Conflicting ViewModel factory signatures",
                                                                                                        "Factory requests for '{0}' produce the same method signature '{1}'. Use distinct factory names or dependency signatures.",
                                                                                                        Category, DiagnosticSeverity.Error, true,
                                                                                                        customTags: WellKnownDiagnosticTags.CompilationEnd);
}
