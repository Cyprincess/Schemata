using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Text.RegularExpressions;

namespace Schemata.Abstractions.Errors;

/// <summary>
///     Renders an error template either positionally (<c>{0}</c>, <c>{1}</c>) or by
///     name (<c>{resource}</c>, <c>{path}</c>) from a metadata bag.
/// </summary>
/// <remarks>
///     <para>
///         Named substitution leaves unmatched placeholders literal so a partially
///         populated metadata bag never crashes the call site. Positional fallback
///         delegates to <see cref="string.Format(IFormatProvider, string, object?[])" />
///         and returns the original template when formatting fails so localization
///         never interferes with the developer-facing message.
///     </para>
///     <para>
///         Templates containing both forms are treated as named: positional tokens
///         such as <c>{0}</c> match <c>[A-Za-z_]\w*</c> only when they happen to look
///         alphabetic. Pick one form per template.
///     </para>
/// </remarks>
public static partial class LocalizedMessageFormatter
{
    private static readonly object            Lock      = new();
    private static volatile ResourceManager[] _managers = [SchemataResources.ResourceManager];

    /// <summary>
    ///     Registers a domain <see cref="ResourceManager" /> for cross-assembly error localization.
    /// </summary>
    /// <param name="manager">The resource manager to register; duplicate base names are ignored.</param>
    public static void Register(ResourceManager manager) {
        ArgumentNullException.ThrowIfNull(manager);
        lock (Lock) {
            if (Array.Exists(_managers, existing => string.Equals(existing.BaseName, manager.BaseName, StringComparison.Ordinal))) {
                return;
            }

            _managers = [.. _managers, manager];
        }
    }

    /// <summary>
    ///     Resolves a template string across the core and registered domain resource managers.
    /// </summary>
    /// <param name="resourceKey">The resx data name.</param>
    /// <param name="culture">Target lookup culture.</param>
    /// <returns>The matching template string, or <see langword="null" /> when no manager defines the key.</returns>
    public static string? TryGetString(string? resourceKey, CultureInfo culture) {
        if (resourceKey is not { Length: > 0 }) {
            return null;
        }

        var managers = _managers;
        foreach (var manager in managers) {
            try {
                if (manager.GetString(resourceKey, culture) is { } found) {
                    return found;
                }
            } catch (Exception) {
                // A missing or unreadable resource set must not block probing subsequent managers.
            }
        }

        return null;
    }

    /// <summary>
    ///     Renders <paramref name="template" /> with <paramref name="args" /> using the
    ///     <see cref="CultureInfo.InvariantCulture" /> formatter.
    /// </summary>
    /// <param name="template">The resx template, or <see langword="null" />.</param>
    /// <param name="args">Optional named arguments keyed by placeholder name.</param>
    /// <returns>The rendered string, or <paramref name="template" /> when formatting fails.</returns>
    public static string? Format(string? template, IReadOnlyDictionary<string, string>? args) {
        return Format(template, args, CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Resolves <paramref name="resourceKey" /> across registered resource managers in
    ///     <see cref="CultureInfo.InvariantCulture" /> and renders it with
    ///     <paramref name="args" />.
    /// </summary>
    /// <param name="resourceKey">The resx data name.</param>
    /// <param name="args">Optional named substitution arguments.</param>
    /// <returns>The English-invariant rendered message.</returns>
    public static string? FormatInvariant(string resourceKey, IReadOnlyDictionary<string, string?>? args = null) {
        var template = TryGetString(resourceKey, CultureInfo.InvariantCulture);
        return Format(template, args is null ? null : NormalizeMetadata(args), CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Resolves <paramref name="resourceKey" /> across registered resource managers in
    ///     the current UI culture and renders it with <paramref name="args" />, for messages
    ///     delivered to the caller without a locale-aware response boundary.
    /// </summary>
    /// <param name="resourceKey">The resx data name.</param>
    /// <param name="args">Optional named substitution arguments.</param>
    public static string? FormatLocalized(string resourceKey, IReadOnlyDictionary<string, string?>? args = null) {
        var template = TryGetString(resourceKey, CultureInfo.CurrentUICulture);
        return Format(template, args is null ? null : NormalizeMetadata(args), CultureInfo.CurrentCulture);
    }

    /// <summary>
    ///     Whether the template carries named or positional placeholders that require
    ///     arguments to render.
    /// </summary>
    internal static bool HasPlaceholders(string? template) {
        return template is not null && (NamedPlaceholderPattern().IsMatch(template) || PositionalPlaceholderPattern().IsMatch(template));
    }

    internal static Dictionary<string, string> NormalizeMetadata(IReadOnlyDictionary<string, string?> args) {
        return args.ToDictionary(kv => kv.Key, kv => kv.Value ?? string.Empty);
    }

    /// <summary>
    ///     Renders <paramref name="template" /> with <paramref name="args" /> using the
    ///     supplied <paramref name="culture" />.
    /// </summary>
    /// <param name="template">The resx template, or <see langword="null" />.</param>
    /// <param name="args">Optional arguments. Named keys drive named substitution;
    ///     otherwise <see cref="System.Collections.Generic.Dictionary{TKey, TValue}.Values" /> is
    ///     enumerated in insertion order for positional <see cref="string.Format(IFormatProvider, string, object?[])" />.
    /// </param>
    /// <param name="culture">Formatter culture for positional substitution.</param>
    /// <returns>The rendered string, or <paramref name="template" /> when formatting fails.</returns>
    public static string? Format(
        string?                              template,
        IReadOnlyDictionary<string, string>? args,
        CultureInfo                          culture
    ) {
        if (string.IsNullOrEmpty(template)) {
            return template;
        }

        if (NamedPlaceholderPattern().IsMatch(template)) {
            return NamedPlaceholderPattern().Replace(template, match => {
                if (args is not null && args.TryGetValue(match.Groups["name"].Value, out var value)) {
                    return value;
                }

                return match.Value;
            });
        }

        if (args is null || args.Count == 0) {
            return template;
        }

        var values = new object?[args.Count];
        var i      = 0;
        foreach (var pair in args) {
            values[i++] = pair.Value;
        }

        try {
            return string.Format(culture, template, values);
        } catch (FormatException) {
            return template;
        }
    }

    [GeneratedRegex(@"\{\d+\}", RegexOptions.Compiled)]
    private static partial Regex PositionalPlaceholderPattern();

    [GeneratedRegex(@"\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.Compiled)]
    private static partial Regex NamedPlaceholderPattern();
}
