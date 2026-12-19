using System.Collections.Generic;
using Humanizer;
using Schemata.Abstractions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;

namespace Schemata.Common;

/// <summary>Applies canonical resource-name predicates to resource query containers.</summary>
public static class ResourceIdentifiers
{
    /// <summary>Applies leaf-name and parent-scope predicates for a canonical resource name.</summary>
    public static void Apply<TEntity>(ResourceRequestContainer<TEntity> container, string? name)
        where TEntity : class, ICanonicalName {
        if (string.IsNullOrWhiteSpace(name)) {
            throw new ValidationException([new() {
                Field       = nameof(name),
                Description = string.Format(SchemataResources.GetResourceString(SchemataResources.NOT_EMPTY), nameof(name).Humanize(LetterCasing.Title)),
                Reason      = SchemataResources.NOT_EMPTY,
            }]);
        }

        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        var parsed     = descriptor.ParseCanonicalName(name);
        if (parsed is null) {
            throw new ValidationException([new() {
                Field       = nameof(name),
                Description = LocalizedMessageFormatter.FormatInvariant(SchemataResources.INVALID_NAME, new Dictionary<string, string?> { ["name"] = name }),
                Reason      = SchemataResources.INVALID_NAME,
            }]);
        }

        var (parents, leaf) = parsed.Value;

        var parentPredicate = descriptor.BuildParentPredicate<TEntity>(parents, nameof(name), name);
        container.ApplyWhere(entity => entity.Name == leaf);
        container.ApplyWhere(parentPredicate);
    }

    /// <summary>Applies the required parent scope for nested collections. Root collections have no parent.</summary>
    public static void ApplyParent<TEntity>(ResourceRequestContainer<TEntity> container, string? parent, bool allowReadAcross = true)
        where TEntity : class, ICanonicalName {
        var descriptor = ResourceNameDescriptor.ForType<TEntity>();
        if (!descriptor.HasParent && string.IsNullOrWhiteSpace(parent)) {
            return;
        }

        var parsed = descriptor.ParseParent(parent);
        if (parsed is null) {
            throw InvalidParent(parent, SchemataResources.INVALID_PARENT);
        }
        if (!allowReadAcross && parsed.ContainsValue("-")) {
            throw InvalidParent(parent, SchemataResources.CROSS_PARENT_UNSUPPORTED);
        }

        container.ApplyWhere(descriptor.BuildParentPredicate<TEntity>(parsed, nameof(parent), parent));
    }

    private static ValidationException InvalidParent(string? parent, string reason) {
        return new([new() {
            Field       = nameof(parent),
            Description = LocalizedMessageFormatter.FormatInvariant(reason, new Dictionary<string, string?> { [nameof(parent)] = parent }),
            Reason      = reason,
        }]);
    }
}
