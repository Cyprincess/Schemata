using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Schemata.Common.Json;

namespace Schemata.Common;

/// <summary>
///     Shared JSON defaults for internal value serialization and the base profile applied by
///     <c>SchemataJsonSerializerFeature</c>.
/// </summary>
/// <remarks>
///     <see cref="ConfigureDefaults" /> establishes the framework's shared baseline: max depth 32,
///     <see cref="PolymorphicTypeResolver.Instance" />, <c>snake_case</c> property names, string
///     number reading, null omission, and <c>kebab-case</c> enums. <see cref="Default" /> keeps
///     <see cref="JsonSerializerOptions.DictionaryKeyPolicy" /> unset and enables case-insensitive
///     property matching so persisted dictionaries and internal blobs preserve exact keys across
///     round trips without depending on DI or HTTP naming overrides.
/// </remarks>
public static class SchemataJson
{
    /// <summary>Shared kebab-case enum converter used by both internal defaults and the Core serializer feature.</summary>
    public static readonly JsonStringEnumConverter EnumConverter = new(JsonNamingPolicy.KebabCaseLower);

    /// <summary>The shared default options for internal value serialization.</summary>
    public static readonly JsonSerializerOptions Default = CreateDefault();

    /// <summary>Applies Schemata's shared JSON serializer baseline to <paramref name="options" />.</summary>
    public static void ConfigureDefaults(JsonSerializerOptions options) {
        options.MaxDepth = 32;

        options.TypeInfoResolver = PolymorphicTypeResolver.Instance;

        options.PropertyNamingPolicy   = JsonNamingPolicy.SnakeCaseLower;
        options.NumberHandling         = JsonNumberHandling.AllowReadingFromString;
        options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;

        options.Converters.Add(EnumConverter);
    }

    private static JsonSerializerOptions CreateDefault() {
        var options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
        };
        ConfigureDefaults(options);
        return options;
    }

    /// <summary>
    ///     Creates read-only internal options preserving case-insensitive properties, exact dictionary keys,
    ///     explicit nulls, and the specified <see cref="PolymorphicTypeResolver" /> modifiers.
    /// </summary>
    public static JsonSerializerOptions CreateWireOptions(params Action<JsonTypeInfo>[] modifiers) {
        var options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            DictionaryKeyPolicy         = null,
        };
        ConfigureDefaults(options);
        options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;

        IJsonTypeInfoResolver resolver = PolymorphicTypeResolver.Instance;
        foreach (var modifier in modifiers) {
            resolver = resolver.WithAddedModifier(modifier);
        }

        options.TypeInfoResolver = resolver;
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
