using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Schemata.Scim.Models;

namespace Schemata.Scim.Services;

/// <summary>Applies RFC 7644 response projection after domain mapping.</summary>
public static class ScimProjection
{
    public static JsonObject Apply(
        ScimResource resource,
        IReadOnlyList<ScimSchema> schemas,
        IEnumerable<string>? attributes,
        IEnumerable<string>? excludedAttributes
    ) {
        return Apply(ScimJson.ToJsonObject(resource), schemas, Resolve(schemas, attributes, excludedAttributes));
    }

    public static JsonObject Apply(
        JsonObject resource,
        IReadOnlyList<ScimSchema> schemas,
        IEnumerable<string>? attributes,
        IEnumerable<string>? excludedAttributes
    ) {
        return Apply(resource.DeepClone().AsObject(), schemas, Resolve(schemas, attributes, excludedAttributes));
    }

    internal static Selection Resolve(
        IReadOnlyList<ScimSchema> schemas, IEnumerable<string>? attributes, IEnumerable<string>? excludedAttributes
    ) {
        var included = attributes?.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() ?? [];
        var excluded = excludedAttributes?.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() ?? [];
        if (included.Length > 0 && excluded.Length > 0) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, "attributes and excludedAttributes are mutually exclusive.");
        }

        return new(
            included.Select(value => ParseProjectionPath(value, schemas)).ToArray(),
            excluded.Select(value => ParseProjectionPath(value, schemas)).ToArray());
    }

    internal readonly record struct Selection(ScimAttributePath[] Included, ScimAttributePath[] Excluded);

    internal static JsonObject Apply(JsonObject source, IReadOnlyList<ScimSchema> schemas, Selection selection) {
        var (included, excluded) = selection;
        Strip(source, ScimSchemaRegistry.CommonAttributes(), included.Length > 0);
        foreach (var schema in schemas) {
            StripDefaults(source, schema, included.Length > 0);
        }

        if (included.Length == 0) {
            foreach (var path in excluded) {
                Exclude(source, path);
            }

            return source;
        }

        var result = new JsonObject();
        foreach (var attribute in ScimSchemaRegistry.CommonAttributes().Where(attribute => attribute.Returned == ScimConstants.Always)) {
            Copy(source, result, new ScimAttributePath(schemas[0].Id, attribute.Name, null, attribute, null), [], schemas[0].Id);
        }

        foreach (var schema in schemas) {
            foreach (var attribute in schema.Attributes.Where(attribute => attribute.Returned == ScimConstants.Always)) {
                Copy(source, result, new ScimAttributePath(schema.Id, attribute.Name, null, attribute, null), [], schemas[0].Id);
            }
        }

        foreach (var paths in included.GroupBy(path => (path.SchemaUri, path.Name))) {
            var whole = paths.FirstOrDefault(path => path.SubAttribute is null);
            if (whole is not null) {
                Copy(source, result, whole, [], schemas[0].Id);
                continue;
            }

            var first = paths.First();
            var selected = paths.Where(path => path.Attribute.Returned != ScimConstants.Never)
                                .Select(path => path.SubAttribute).OfType<string>().ToArray();
            if (selected.Length > 0) {
                Copy(source, result, first, selected, schemas[0].Id);
            }
        }

        return result;
    }

    internal static JsonObject SanitizeInput(JsonObject body, IReadOnlyList<ScimSchema> schemas) {
        var baseAttributes = schemas[0].Attributes;
        var common = ScimSchemaRegistry.CommonAttributes();
        var result = new JsonObject();
        foreach (var (key, value) in body) {
            var extension = schemas.Skip(1).FirstOrDefault(schema => string.Equals(schema.Id, key, StringComparison.Ordinal));
            if (extension is not null) {
                result.Add(key, value switch {
                    null => null,
                    JsonObject obj => SanitizeObject(obj, extension.Attributes),
                    _ => throw new ScimProtocolException(400, ScimConstants.InvalidValue, "A SCIM extension must be an object."),
                });
            } else if ((FindAttribute(baseAttributes, key) ?? FindAttribute(common, key)) is { } attribute
                       && (attribute.Mutability != ScimConstants.ReadOnly || attribute.Name == "schemas")) {
                AddInput(result, attribute, value);
            }
        }

        foreach (var attribute in baseAttributes) {
            if (attribute.Required && attribute.Mutability != ScimConstants.ReadOnly && !result.ContainsKey(attribute.Name)) {
                throw new ScimProtocolException(400, ScimConstants.InvalidValue, "A required SCIM attribute is missing.");
            }
        }

        return result;
    }

    private static JsonObject SanitizeObject(JsonObject value, IReadOnlyList<ScimAttribute> definitions) {
        var result = new JsonObject();
        foreach (var (key, node) in value) {
            if (FindAttribute(definitions, key) is { Mutability: not ScimConstants.ReadOnly } attribute) {
                AddInput(result, attribute, node);
            }
        }
        return result;
    }

    private static void AddInput(JsonObject target, ScimAttribute attribute, JsonNode? value) {
        if (target.ContainsKey(attribute.Name)) {
            throw new ScimProtocolException(400, ScimConstants.InvalidSyntax, "A SCIM attribute cannot be specified twice.");
        }

        ScimJson.ValidateValue(attribute, value);
        target.Add(attribute.Name, CopyInputValue(attribute, value));
    }

    internal static JsonNode? CopyInputValue(ScimAttribute attribute, JsonNode? value) {
        return value switch {
            JsonObject obj => SanitizeObject(obj, attribute.SubAttributes ?? []),
            JsonArray array when attribute.Type == ScimConstants.ComplexType =>
                new JsonArray(array.Cast<JsonObject>().Select(item => (JsonNode?)SanitizeObject(item, attribute.SubAttributes ?? [])).ToArray()),
            _ => value?.DeepClone(),
        };
    }

    private static ScimAttributePath ParseProjectionPath(string value, IReadOnlyList<ScimSchema> schemas) {
        try {
            return ScimFilterParser.ParseAttributePath(value, schemas);
        } catch (ScimProtocolException error) when (error.ScimType == ScimConstants.InvalidPath) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The projection contains an invalid attribute path.");
        }
    }

    private static void StripDefaults(JsonObject resource, ScimSchema schema, bool explicitAttributes) {
        if (ScimJson.Container(resource, schema.Id) is not { } container) {
            return;
        }

        Strip(container, schema.Attributes, explicitAttributes);
    }

    private static void Strip(JsonObject value, IEnumerable<ScimAttribute> definitions, bool explicitAttributes) {
        foreach (var attribute in definitions) {
            if (!ScimJson.TryGet(value, attribute.Name, out var node)) {
                continue;
            }

            if (attribute.Mutability == ScimConstants.WriteOnly || attribute.Returned == ScimConstants.Never
                || !explicitAttributes && attribute.Returned == ScimConstants.Request) {
                ScimJson.Remove(value, attribute.Name);
                continue;
            }

            if (attribute.SubAttributes is null) {
                continue;
            }

            if (node is JsonObject complex) {
                Strip(complex, attribute.SubAttributes, explicitAttributes);
            } else if (node is JsonArray array) {
                foreach (var item in array.OfType<JsonObject>()) {
                    Strip(item, attribute.SubAttributes, explicitAttributes);
                }
            }
        }
    }

    private static void Copy(
        JsonObject source, JsonObject target, ScimAttributePath path, IReadOnlyList<string> subAttributes, string? baseSchemaUri
    ) {
        if ((path.Parent ?? path.Attribute).Returned == ScimConstants.Never
            || ScimJson.Container(source, path.SchemaUri) is not { } sourceContainer
            || !ScimJson.TryGet(sourceContainer, path.Name, out var value) || value is null) {
            return;
        }

        var targetContainer = string.Equals(path.SchemaUri, baseSchemaUri, StringComparison.Ordinal)
            ? target
            : ScimJson.ContainerForWrite(target, path.SchemaUri);
        if (subAttributes.Count == 0) {
            ScimJson.Set(targetContainer, path.Name, value.DeepClone());
        } else if (!ScimJson.TryGet(targetContainer, path.Name, out _)) {
            if (value is JsonObject single) {
                ScimJson.Set(targetContainer, path.Name, CopySubAttributes(single, subAttributes));
            } else if (value is JsonArray array) {
                var projected = new JsonArray();
                foreach (var item in array.OfType<JsonObject>()) {
                    var copy = CopySubAttributes(item, subAttributes);
                    if (copy.Count > 0) {
                        projected.Add(copy);
                    }
                }
                if (projected.Count > 0) {
                    ScimJson.Set(targetContainer, path.Name, projected);
                }
            }
        }
    }

    private static JsonObject CopySubAttributes(JsonObject source, IReadOnlyList<string> names) {
        var result = new JsonObject();
        foreach (var name in names) {
            if (ScimJson.TryGet(source, name, out var value)) {
                ScimJson.Set(result, name, value?.DeepClone());
            }
        }
        return result;
    }

    private static void Exclude(JsonObject resource, ScimAttributePath path) {
        if (path.Attribute.Returned == ScimConstants.Always || path.Parent?.Returned == ScimConstants.Always
            || ScimJson.Container(resource, path.SchemaUri) is not { } container) {
            return;
        }

        if (path.Parent is null || path.SubAttribute is null) {
            ScimJson.Remove(container, path.Name);
            return;
        }

        if (!ScimJson.TryGet(container, path.Name, out var value)) {
            return;
        }

        if (value is JsonObject single) {
            ScimJson.Remove(single, path.SubAttribute);
        } else if (value is JsonArray array) {
            foreach (var item in array.OfType<JsonObject>()) {
                ScimJson.Remove(item, path.SubAttribute);
            }
        }
    }

    private static ScimAttribute? FindAttribute(IEnumerable<ScimAttribute> attributes, string name) {
        return attributes.FirstOrDefault(attribute => string.Equals(attribute.Name, name, StringComparison.OrdinalIgnoreCase));
    }
}
