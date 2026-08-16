using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Jab.ViewModelFactory;

/// <summary>
/// Resolves factory method names from MSBuild / analyzer config.
/// </summary>
/// <remarks>
/// Property <c>Jab.ViewModelFactory_FactoryNameFormat</c> (default <c>Create{ViewModel}</c>).
/// Placeholders: <c>{ViewModel}</c> (short name), <c>{ViewModelFull}</c> (not used in method names — short only).
/// </remarks>
internal static class FactoryNaming
{
    internal const string DefaultFormat = "Create{ViewModel}";
    internal const string FormatProperty = "build_property.Jab.ViewModelFactory_FactoryNameFormat";
    internal const string FormatPropertyAlt = "build_property.JabViewModelFactory_FactoryNameFormat";

    /// <summary>
    /// Reads the factory name format (default <c>Create{ViewModel}</c>).
    /// </summary>
    public static string GetFormat(AnalyzerConfigOptionsProvider? optionsProvider)
    {
        if (optionsProvider is null)
            return DefaultFormat;

        if (optionsProvider.GlobalOptions.TryGetValue(FormatProperty, out var value)
            || optionsProvider.GlobalOptions.TryGetValue(FormatPropertyAlt, out value))
        {
            if (!String.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return DefaultFormat;
    }

    /// <summary>
    /// Reads the factory name format from <see cref="AnalyzerOptions" />.
    /// </summary>
    public static string GetFormat(AnalyzerOptions? options)
        => GetFormat(options?.AnalyzerConfigOptionsProvider);

    /// <summary>
    /// Builds a factory method name for the given ViewModel short name.
    /// </summary>
    public static string FormatFactoryName(string format, string viewModelShortName)
    {
        if (String.IsNullOrEmpty(format))
            format = DefaultFormat;

        var name = format.Replace("{ViewModel}", viewModelShortName);
        // Sanitize: method names cannot contain dots or spaces
        if (name.IndexOf('.') >= 0)
            name = name.Replace(".", "");
        if (name.IndexOf(' ') >= 0)
            name = name.Replace(" ", "");

        var fallback = $"Create{viewModelShortName}";
        if (String.IsNullOrEmpty(name) || !SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None)
            return fallback;

        return name;
    }

    /// <summary>
    /// Convenience: format with default or configured pattern.
    /// </summary>
    public static string CreateFactoryName(string viewModelShortName, string? format = null)
        => FormatFactoryName(format ?? DefaultFormat, viewModelShortName);
}
