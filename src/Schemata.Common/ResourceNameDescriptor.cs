using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Humanizer;
using Schemata.Abstractions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;

namespace Schemata.Common;

/// <summary>
///     Parses and caches AIP-122 resource name patterns, providing methods for resolving, parsing, and building
///     canonical names.
///     See <seealso href="https://google.aip.dev/122">AIP-122: Resource names</seealso>
///     and <seealso href="https://google.aip.dev/159">AIP-159: Reading across collections</seealso>.
/// </summary>
public sealed class ResourceNameDescriptor
{
    private static readonly ConcurrentDictionary<RuntimeTypeHandle, ResourceNameDescriptor> Cache = new();

    private static readonly MethodInfo ConcatMethod =
        typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])
        ?? throw new InvalidOperationException("Missing string.Concat(string, string).");

    private readonly int       _lastReferenceIndex = -1;
    private readonly Segment?  _leafSegment;
    private readonly Segment[] _parentSegments;
    private readonly Segment[] _segments;
    private readonly Type      _type;
    private readonly string?   _plural;
    private readonly string?   _singular;

    private ResourceNameDescriptor(Type type) {
        var canonical = type.GetCustomAttribute<CanonicalNameAttribute>(false);

        Package = type.GetCustomAttribute<ResourcePackageAttribute>(false)?.Package;

        SupportsReadAcross = type.GetCustomAttribute<ReadAcrossAttribute>(false) is not null;

        _type = type;

        if (canonical is null) {
            Collection       = "";
            CollectionPath   = "";
            _segments        = [];
            _parentSegments  = [];
            ParentProperties = [];
            _singular        = type.Name;
            _plural          = type.Name.Pluralize();
            return;
        }

        Pattern = canonical.ResourceName;

        // The leaf placeholder of an ICanonicalName resource binds to Name however it is spelled:
        // `books/{bookId}` and `parents/{parent}` both address the resource's own Name.
        var identifies = typeof(ICanonicalName).IsAssignableFrom(type);
        var parts      = Pattern.Split('/');
        _segments = new Segment[parts.Length];
        for (var i = 0; i < parts.Length; i++) {
            var p = parts[i];
            if (IsPlaceholder(p)) {
                var placeholder = p.Substring(1, p.Length - 2);
                var property = identifies && i == parts.Length - 1
                    ? nameof(ICanonicalName.Name)
                    : PascalizeSegment(placeholder);
                _segments[i] = new(p, placeholder, property);
            } else {
                _segments[i] = new(p, null, null);
            }
        }

        var leaf = _segments[^1];
        if (leaf.IsPlaceholder) {
            _leafSegment   = leaf;
            Collection     = _segments.Length >= 2 ? _segments[^2].Raw : "";
            CollectionPath = string.Join("/", SliceSegments(_segments, 0, _segments.Length - 1).Select(s => s.Raw));
            _singular      = PascalizeSegment(leaf.Placeholder!);
            _plural        = Collection.Length > 0 ? PascalizeSegment(Collection) : _singular.Pluralize();
        } else {
            _leafSegment   = null;
            Collection     = leaf.Raw;
            CollectionPath = Pattern;
        }

        var placeholderCount = _segments.Count(s => s.IsPlaceholder);
        if (placeholderCount <= 1) {
            _parentSegments = [];
        } else if (leaf.IsPlaceholder) {
            _parentSegments = SliceSegments(_segments, 0, _segments.Length - 2);
        } else {
            _parentSegments = SliceSegments(_segments, 0, _segments.Length - 1);
        }

        if (_parentSegments.Length == 0) {
            ParentProperties = [];
        } else {
            var properties = AppDomainTypeCache.GetProperties(type);
            var parentProperties = new List<string>();
            for (var i = 0; i < _parentSegments.Length; i++) {
                if (_parentSegments[i] is not { Property: { } property } segment) continue;

                parentProperties.Add(property);
                if (properties.TryGetValue(property, out var member)
                 && member.GetCustomAttribute<ResourceReferenceAttribute>(inherit: true) is { } reference) {
                    _parentSegments[i] = _segments[i] = segment with { Reference = reference };
                    _lastReferenceIndex = i;
                }
            }

            parentProperties.Add(nameof(IChild.Parent));
            ParentProperties = parentProperties;
        }
    }

    /// <summary>
    ///     Pascalizes a pattern segment. Humanizer splits on <c>_</c> and spaces only, so
    ///     <c>event-subscriptions</c> would otherwise become <c>Event-subscriptions</c>.
    /// </summary>
    private static string PascalizeSegment(string segment) { return segment.Replace('-', '_').Pascalize(); }

    private InvalidOperationException NotAddressable() {
        return new($"Type '{_type.FullName}' declares no [CanonicalName] pattern ending in a placeholder, "
                 + "so it carries no resource identity.");
    }

    /// <summary>
    ///     The full <seealso href="https://google.aip.dev/122">AIP-122: Resource names</seealso> pattern, e.g.,
    ///     <c>"publishers/{publisher}/books/{book}"</c>.
    ///     <see langword="null" /> when no <see cref="CanonicalNameAttribute" /> is present.
    /// </summary>
    public string? Pattern { get; }

    /// <summary>
    ///     PascalCase singular form, taken from the pattern's leaf placeholder, e.g. <c>"Book"</c>.
    ///     Without a <see cref="CanonicalNameAttribute" /> the CLR type name serves as the
    ///     singular/plural label pair; it grants no addressability —
    ///     <see cref="IsAddressable" /> still requires a pattern.
    /// </summary>
    /// <exception cref="InvalidOperationException">The type declares a non-addressable pattern.</exception>
    public string Singular => _singular ?? throw NotAddressable();

    /// <summary>
    ///     PascalCase plural form, taken from the pattern's collection segment as authored, so
    ///     <c>people/{person}</c> yields <c>"People"</c>; when the pattern is a bare placeholder
    ///     the singular pluralizes, and without a <see cref="CanonicalNameAttribute" /> the
    ///     pluralized CLR type name is the label.
    /// </summary>
    /// <exception cref="InvalidOperationException">The type declares a non-addressable pattern.</exception>
    public string Plural => _plural ?? throw NotAddressable();

    /// <summary>
    ///     Last collection segment from the pattern, e.g., <c>"books"</c>.
    /// </summary>
    public string Collection { get; }

    /// <summary>
    ///     Everything up to and including the last collection segment, e.g.,
    ///     <c>"publishers/{publisher}/books"</c> — used for HTTP routing.
    /// </summary>
    public string CollectionPath { get; }

    /// <summary>
    ///     API package/prefix from <see cref="ResourcePackageAttribute" />, used as route prefix and gRPC service name
    ///     prefix. <see langword="null" /> when no attribute is present.
    /// </summary>
    public string? Package { get; }

    /// <summary>
    ///     <see langword="true" /> when the resource has parent segments in its pattern.
    /// </summary>
    public bool HasParent => _parentSegments.Length > 0;

    /// <summary>
    ///     CLR property names of every parent channel on the resource, including structural parent
    ///     properties and <see cref="IChild.Parent" />.
    /// </summary>
    public IReadOnlyList<string> ParentProperties { get; }

    /// <summary>
    ///     <see langword="true" /> when the pattern addresses individual resources: it ends in a
    ///     placeholder preceded by a collection literal. Standard Get / Update / Delete routes,
    ///     <see cref="ParseCanonicalName" /> and parent scoping all require this shape.
    /// </summary>
    public bool IsAddressable => _leafSegment is not null && Collection.Length > 0 && Collection[0] != '{';

    /// <summary>
    ///     <see langword="true" /> when the entity type has <see cref="ReadAcrossAttribute" /> (
    ///     <seealso href="https://google.aip.dev/159">AIP-159: Reading across collections</seealso> opt-in).
    /// </summary>
    public bool SupportsReadAcross { get; }

    /// <summary>
    ///     Gets or creates a cached descriptor for the specified entity type.
    /// </summary>
    /// <param name="type">The entity type.</param>
    /// <returns>The resource name descriptor.</returns>
    public static ResourceNameDescriptor ForType(Type type) { return Cache.GetOrAdd(type.TypeHandle, _ => new(type)); }

    /// <summary>
    ///     Gets or creates a cached descriptor for the specified entity type.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <returns>The resource name descriptor.</returns>
    public static ResourceNameDescriptor ForType<T>() { return ForType(typeof(T)); }

    /// <summary>
    ///     Reports whether a pattern segment is a <c>{placeholder}</c>.
    /// </summary>
    /// <param name="segment">A single segment of a canonical pattern.</param>
    /// <returns><see langword="true" /> for a placeholder segment.</returns>
    public static bool IsPlaceholder(string segment) {
        return segment.Length > 2 && segment[0] == '{' && segment[^1] == '}';
    }

    /// <summary>
    ///     Normalizes a canonical pattern for identity comparison. Every placeholder segment becomes
    ///     <c>{}</c>, so patterns that spell the same wildcard differently compare equal; literal
    ///     segments keep their spelling.
    /// </summary>
    /// <param name="pattern">The canonical pattern to normalize.</param>
    /// <returns>The pattern with placeholder names removed.</returns>
    public static string NormalizePattern(string pattern) {
        var segments = pattern.Split('/');
        for (var i = 0; i < segments.Length; i++) {
            if (IsPlaceholder(segments[i])) segments[i] = "{}";
        }

        return string.Join('/', segments);
    }

    /// <summary>
    ///     Resolves placeholder values from an entity instance against the pattern.
    ///     e.g., <c>"publishers/{publisher}/books/{book}"</c> + entity => <c>"publishers/acme/books/les-miserables"</c>.
    /// </summary>
    /// <param name="entity">The entity instance.</param>
    /// <returns>The resolved resource name.</returns>
    /// <exception cref="InvalidOperationException">Thrown when no pattern is defined.</exception>
    /// <exception cref="MissingFieldException">Thrown when a required property is not found on the entity.</exception>
    /// <exception cref="ValidationException">Thrown when a placeholder value cannot form a concrete resource name.</exception>
    public string Resolve(object entity) {
        if (_segments.Length == 0) {
            throw new InvalidOperationException(SchemataResources.GetResourceString(SchemataResources.PATTERN_REQUIRED));
        }

        var type       = entity.GetType();
        var properties = AppDomainTypeCache.GetProperties(type);
        if (entity is IChild child && entity is ICanonicalName named
         && _parentSegments is [{ IsPlaceholder: false }, { Property: { } parentProperty }]
         && !properties.ContainsKey(parentProperty)) {
            var parent = ParseParent(child.Parent);
            if (parent is null || parent.Values.Any(value => value == "-")) {
                throw InvalidSegment(nameof(IChild.Parent), child.Parent, SchemataResources.INVALID_PARENT);
            }
            if (named.Name is not { } name || !IsIdentitySegment(name.AsSpan())) {
                throw InvalidSegment(nameof(ICanonicalName.Name), named.Name, SchemataResources.INVALID_NAME);
            }
            return $"{child.Parent}/{Collection}/{name}";
        }

        var parts = new string[_segments.Length];
        var start = 0;
        for (var i = 0; i < _segments.Length; i++) {
            var seg = _segments[i];
            if (!seg.IsPlaceholder) {
                parts[i] = seg.Raw;
                continue;
            }

            if (seg.Property is not { } propertyName) {
                throw new MissingFieldException(type.Name, seg.Raw);
            }

            if (!properties.TryGetValue(propertyName, out var property)) {
                throw new MissingFieldException(type.Name, propertyName);
            }

            var value = property.GetValue(entity)?.ToString();
            if (string.IsNullOrWhiteSpace(value)) {
                throw new ValidationException([new() {
                    Field       = propertyName.Underscore(),
                    Description = string.Format(SchemataResources.GetResourceString(SchemataResources.NOT_EMPTY), propertyName.Humanize(LetterCasing.Title)),
                    Reason      = SchemataResources.NOT_EMPTY,
                }]);
            }

            if (seg.Reference is not null) {
                ValidateReference(parts.AsSpan(start, i - start), propertyName, value);
                start = i;
            } else if (!IsIdentitySegment(value.AsSpan()) || (i < _parentSegments.Length && value == "-")) {
                throw InvalidSegment(propertyName, value, i < _parentSegments.Length
                    ? SchemataResources.INVALID_PARENT
                    : SchemataResources.INVALID_NAME);
            }

            parts[i] = value;
        }

        return string.Join("/", parts, start, parts.Length - start);
    }

    private static void ValidateReference(ReadOnlySpan<string> prefix, string property, string reference) {
        var remaining = reference.AsSpan();
        foreach (var part in prefix) {
            var segment = part.AsSpan();
            if (remaining.Length <= segment.Length || remaining[segment.Length] != '/'
             || !remaining.StartsWith(segment, StringComparison.Ordinal)) {
                throw InvalidSegment(property, reference, SchemataResources.INVALID_PARENT);
            }
            remaining = remaining[(segment.Length + 1)..];
        }

        if (!IsIdentitySegment(remaining) || remaining.SequenceEqual("-")) {
            throw InvalidSegment(property, reference, SchemataResources.INVALID_PARENT);
        }
    }

    private static bool IsIdentitySegment(ReadOnlySpan<char> value) { return !value.IsWhiteSpace() && !value.Contains('/'); }

    private static ValidationException InvalidSegment(string property, string? value, string reason) {
        var field = reason == SchemataResources.INVALID_NAME ? "name" : "parent";
        return new([new() {
            Field       = property.Underscore(),
            Description = LocalizedMessageFormatter.FormatInvariant(reason, new Dictionary<string, string?> { [field] = value }),
            Reason      = reason,
        }]);
    }

    private static Dictionary<string, string>? MatchSegments(Segment[] pattern, string[] input) {
        if (pattern.Length != input.Length) return null;
        var values = new Dictionary<string, string>();
        for (var i = 0; i < pattern.Length; i++) {
            if (pattern[i].IsPlaceholder) {
                // An identity segment must address something; empty input falls back to the
                // callers' invalid-name / invalid-parent rejection instead of matching a row.
                if (string.IsNullOrWhiteSpace(input[i])) return null;
                values[pattern[i].Placeholder!] = input[i];
            } else if (!string.Equals(pattern[i].Raw, input[i], StringComparison.OrdinalIgnoreCase)) {
                return null;
            }
        }

        return values;
    }

    /// <summary>
    ///     Parses a parent string using the parent portion of <see cref="CollectionPath" />.
    ///     e.g., <c>"publishers/acme"</c> with CollectionPath <c>"publishers/{publisher}/books"</c>
    ///     produces the raw path segment <c>{ "publisher": "acme" }</c>, independently of property storage.
    /// </summary>
    /// <param name="parent">The parent path to parse.</param>
    /// <returns>A dictionary of placeholder names to values, or <see langword="null" /> if parsing fails.</returns>
    public Dictionary<string, string>? ParseParent(string? parent) {
        if (_parentSegments.Length == 0 || string.IsNullOrWhiteSpace(parent)) {
            return null;
        }

        return MatchSegments(_parentSegments, parent.Split('/'));
    }

    /// <summary>
    ///     Parses a full canonical name against <see cref="Pattern" /> and returns parent values plus the leaf name.
    ///     e.g., <c>"publishers/acme/books/les-miserables"</c> =>
    ///     <c>({"publisher": "acme"}, "les-miserables")</c>.
    /// </summary>
    /// <param name="canonicalName">The full canonical resource name.</param>
    /// <returns>A tuple of parent values and leaf name, or <see langword="null" /> if parsing fails.</returns>
    public (Dictionary<string, string> ParentValues, string LeafName)? ParseCanonicalName(string canonicalName) {
        if (_segments.Length == 0 || _leafSegment is not { IsPlaceholder: true } leaf) {
            return null;
        }

        var all = MatchSegments(_segments, canonicalName.Split('/'));
        if (all is null || !all.TryGetValue(leaf.Placeholder!, out var leafName)) {
            return null;
        }

        all.Remove(leaf.Placeholder!);

        return (all, leafName);
    }

    /// <summary>
    ///     Returns the parent canonical name of a child resource, or <see langword="null" /> for a
    ///     root resource or an absent name.
    /// </summary>
    /// <param name="canonicalName">The full canonical resource name.</param>
    /// <returns>The resolved parent path without the collection and leaf segments.</returns>
    /// <exception cref="InvalidArgumentException">Thrown when a non-empty name does not match the declared pattern.</exception>
    public string? ParentOf(string? canonicalName) {
        if (string.IsNullOrWhiteSpace(canonicalName)) {
            return null;
        }

        if (ParseCanonicalName(canonicalName) is not { } parsed) {
            throw new InvalidArgumentException(
                SchemataResources.INVALID_NAME,
                new Dictionary<string, string?> { ["name"] = canonicalName });
        }

        return ResolveParentValues(parsed.ParentValues, _parentSegments.Length);
    }

    /// <summary>
    ///     Builds a parent path string from ASP.NET route values.
    ///     e.g., routeValues <c>{ publisher: "acme" }</c> => <c>"publishers/acme"</c>.
    ///     Every parent placeholder must be present, so the result always addresses one parent.
    /// </summary>
    /// <param name="routeValues">The route value dictionary.</param>
    /// <returns>
    ///     The parent path; <see langword="null" /> when the pattern declares no parent segments or
    ///     <paramref name="routeValues" /> leaves a parent placeholder unbound.
    /// </returns>
    public string? ResolveParent(IDictionary<string, object?> routeValues) {
        return ResolveParentValues(routeValues, _parentSegments.Length);
    }

    private string? ResolveParentValues<T>(IDictionary<string, T> routeValues, int count) {
        if (count == 0) return null;
        var parts = new string[count];
        for (var i = 0; i < count; i++) {
            var seg = _parentSegments[i];
            if (seg.Placeholder is not { } placeholder) {
                parts[i] = seg.Raw;
                continue;
            }

            if (!routeValues.TryGetValue(placeholder, out var value) || value is not string text) {
                return null;
            }

            parts[i] = text;
        }

        return string.Join("/", parts);
    }

    /// <summary>
    ///     Extracts parent placeholder values from route values.
    /// </summary>
    /// <param name="routeValues">The route value dictionary.</param>
    /// <returns>A dictionary of placeholder names to values, or <see langword="null" /> if none found.</returns>
    public Dictionary<string, string>? ExtractParentValues(IDictionary<string, object?> routeValues) {
        if (_parentSegments.Length == 0) return null;
        var values = new Dictionary<string, string>();
        foreach (var seg in _parentSegments) {
            if (seg.IsPlaceholder && routeValues.TryGetValue(seg.Placeholder!, out var value) && value is string text) {
                values[seg.Placeholder!] = text;
            }
        }

        return values.Count > 0 ? values : null;
    }

    /// <summary>
    ///     Sets structural parent properties from route values. References receive the canonical path
    ///     through their segment; <see cref="IChild.Parent" /> receives the complete parent path.
    /// </summary>
    /// <param name="target">The target object.</param>
    /// <param name="routeValues">The route value dictionary.</param>
    public void SetParentFromRouteValues(object target, IDictionary<string, object?> routeValues) {
        if (_parentSegments.Length == 0) return;
        var properties = AppDomainTypeCache.GetProperties(target.GetType());
        for (var i = 0; i < _parentSegments.Length; i++) {
            if (_parentSegments[i] is not { Placeholder: { } placeholder, Property: { } propertyName } segment
             || (target is IChild && propertyName == nameof(IChild.Parent))
             || !routeValues.TryGetValue(placeholder, out var value) || value is not string text
             || !properties.TryGetValue(propertyName, out var property)) {
                continue;
            }

            var parentValue = segment.Reference is null ? text : ResolveParentValues(routeValues, i + 1);
            if (parentValue is not null) {
                property.SetValue(target, parentValue);
            }
        }

        if (target is IChild child && ResolveParent(routeValues) is { } parent) {
            child.Parent = parent;
        }
    }

    /// <summary>
    ///     Builds a WHERE predicate expression from parent values. For read-across resources, a
    ///     <c>"-"</c> selects any concrete segment of a stored reference.
    /// </summary>
    /// <typeparam name="T">The entity type.</typeparam>
    /// <param name="parentValues">The parent values dictionary.</param>
    /// <returns>A predicate expression, or <see langword="null" /> if no conditions can be built.</returns>
    /// <exception cref="MissingFieldException">
    ///     Thrown when the requested scope requires a parent property that is absent on <typeparamref name="T" />.
    /// </exception>
    /// <exception cref="ValidationException">Thrown when wildcard parents are not enabled.</exception>
    public Expression<Func<T, bool>>? BuildParentPredicate<T>(Dictionary<string, string> parentValues) {
        return BuildParentPredicate<T>(parentValues, "parent", null);
    }

    internal Expression<Func<T, bool>>? BuildParentPredicate<T>(
        Dictionary<string, string> parentValues,
        string field,
        string? target
    ) {
        if (!SupportsReadAcross) {
            foreach (var segment in _parentSegments) {
                if (segment.Placeholder is { } slot && parentValues.GetValueOrDefault(slot) == "-") {
                    throw InvalidSegment(field, target ?? ResolveParentValues(parentValues, _parentSegments.Length),
                        SchemataResources.CROSS_PARENT_UNSUPPORTED);
                }
            }
        }

        var parameter  = Expression.Parameter(typeof(T), "e");
        var properties = AppDomainTypeCache.GetProperties(typeof(T));
        if (typeof(IChild).IsAssignableFrom(typeof(T))
         && _parentSegments is [{ IsPlaceholder: false }, { Placeholder: { } placeholder, Property: { } propertyName }]
         && !properties.ContainsKey(propertyName)) {
            if (!parentValues.TryGetValue(placeholder, out var value) || value == "-") return null;
            var parent = $"{_parentSegments[0].Raw}/{value}";
            var member = Expression.Property(parameter, nameof(IChild.Parent));
            return Expression.Lambda<Func<T, bool>>(Expression.Equal(member, Expression.Constant(parent)), parameter);
        }

        Expression? body = null;
        Expression? rowPrefix = null;
        var literal = _lastReferenceIndex >= 0 ? new StringBuilder() : null;

        for (var i = 0; i < _parentSegments.Length; i++) {
            if (_parentSegments[i] is not { Placeholder: { } slot, Property: { } propertyKey } segment) {
                literal?.Append(_parentSegments[i].Raw).Append('/');
                continue;
            }

            var value = parentValues.GetValueOrDefault(slot);
            var unbound = value is null or "-";
            if (unbound && literal is null) continue;

            if (!properties.TryGetValue(propertyKey, out var property)) {
                throw new MissingFieldException(typeof(T).Name, propertyKey);
            }

            var member = Expression.Property(parameter, property);
            Expression condition;
            if (segment.Reference is not null && literal is { } path) {
                if (unbound) {
                    condition = MatchReferenceLeaf(member, Append(rowPrefix, Expression.Constant(path.ToString())));
                } else {
                    path.Append(value);
                    condition = Expression.Equal(member, Append(rowPrefix, Expression.Constant(path.ToString())));
                }

                if (i == _lastReferenceIndex) {
                    literal = null;
                } else if (unbound || rowPrefix is not null) {
                    // A checked reference carries its whole prefix, so deeper references can reuse
                    // this member without expanding the earlier string expression.
                    rowPrefix = member;
                    path.Clear().Append('/');
                } else {
                    path.Append('/');
                }
            } else if (unbound && literal is { } pathPrefix) {
                condition = Expression.AndAlso(
                    Expression.NotEqual(member, Expression.Constant(null, typeof(string))),
                    IsConcreteId(member));
                rowPrefix = Append(Append(rowPrefix, Expression.Constant(pathPrefix.ToString())), member);
                pathPrefix.Clear().Append('/');
            } else {
                condition = Expression.Equal(member, Expression.Constant(value, typeof(string)));
                literal?.Append(value).Append('/');
            }

            body = body is null ? condition : Expression.AndAlso(body, condition);
        }

        return body is null ? null : Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    private static Expression Append(Expression? prefix, Expression suffix) {
        return prefix is null ? suffix : Expression.Add(prefix, suffix, ConcatMethod);
    }

    private static Expression MatchReferenceLeaf(MemberExpression reference, Expression prefix) {
        var prefixLength = Expression.Property(prefix, nameof(string.Length));
        var length = Expression.Property(reference, nameof(string.Length));
        var storedPrefix = Expression.Call(reference, nameof(string.Substring), null, Expression.Constant(0), prefixLength);
        var leaf = Expression.Call(reference, nameof(string.Substring), null, prefixLength);

        return Expression.AndAlso(
            Expression.NotEqual(reference, Expression.Constant(null, typeof(string))),
            Expression.AndAlso(Expression.GreaterThan(length, prefixLength),
                Expression.AndAlso(Expression.Equal(storedPrefix, prefix), IsConcreteId(leaf))));
    }

    private static Expression IsConcreteId(Expression value) {
        var trimmed = Expression.Call(value, nameof(string.Trim), null);
        var separator = Expression.Call(value, nameof(string.IndexOf), null, Expression.Constant("/"));
        return Expression.AndAlso(
            Expression.NotEqual(value, Expression.Constant("-")),
            Expression.AndAlso(Expression.NotEqual(trimmed, Expression.Constant("")),
                Expression.LessThan(separator, Expression.Constant(0))));
    }

    /// <summary>
    ///     Clears every parent channel on the target object, both the structural parent properties
    ///     and <see cref="IChild.Parent" />. Update reads the parent from the URI, so a request body
    ///     that still carried either channel would reparent the resource.
    /// </summary>
    /// <param name="target">The target object.</param>
    public void ClearParentProperties(object target) {
        var properties = AppDomainTypeCache.GetProperties(target.GetType());

        foreach (var seg in _parentSegments) {
            if (!seg.IsPlaceholder) continue;
            if (!properties.TryGetValue(seg.Property!, out var property)) continue;
            property.SetValue(target, null);
        }

        if (target is IChild child) {
            child.Parent = null;
        }
    }

    private static Segment[] SliceSegments(Segment[] source, int start, int count) {
        if (count <= 0) return [];
        var result = new Segment[count];
        Array.Copy(source, start, result, 0, count);
        return result;
    }

    #region Nested type: Segment

    private readonly record struct Segment(
        string Raw,
        string? Placeholder,
        string? Property,
        ResourceReferenceAttribute? Reference = null
    ) {
        public bool IsPlaceholder => Placeholder is not null;
    }

    #endregion
}
