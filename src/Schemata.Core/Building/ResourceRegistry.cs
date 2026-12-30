using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;

namespace Schemata.Core.Building;

public sealed class ResourceRegistry
{
    private const string RegistryKey = "Schemata.Resource.Registry";
    private static readonly IReadOnlyList<ResourceMethodRegistration> EmptyMethods = Array.AsReadOnly(Array.Empty<ResourceMethodRegistration>());
    private readonly Dictionary<RuntimeTypeHandle, Entry> _resources = [];
    private readonly List<Entry> _ordered = [];
    // Canonical-name matching compares literal segments with OrdinalIgnoreCase.
    private readonly Dictionary<string, Type> _patterns = new(StringComparer.OrdinalIgnoreCase);
    // ResolveCollection looks up bare collection names ordinally.
    private readonly Dictionary<string, Type> _collections = new(StringComparer.Ordinal);
    private readonly HashSet<Type> _authorizedEntities = [];
    private IReadOnlyList<ResourceRegistration>? _snapshot;
    private bool _emitted;
    private bool _authentication;
    private bool _authorization;

    public static ResourceRegistry GetOrAdd(SchemataOptions schemata, IServiceCollection services) {
        var registry = schemata.Get<ResourceRegistry>(RegistryKey);
        if (registry is null) {
            registry = new();
            schemata.Set(RegistryKey, registry);
        }
        services.TryAddSingleton(registry);
        services.TryAddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>();
        return registry;
    }

    public ResourcePipelineStageOptions Stages { get; } = new();

    public IReadOnlyList<ResourceRegistration> Resources {
        get {
            Seal();
            return _snapshot ?? [];
        }
    }

    public ResourceRegistration? GetResource(Type entity) {
        Seal();
        return _resources.GetValueOrDefault(entity.TypeHandle)?.Registration;
    }

    public IReadOnlyList<ResourceMethodRegistration> GetMethods(Type entity) => GetResource(entity)?.Methods
        ?? EmptyMethods;

    /// <summary>Tests whether any mounted verb uses the selected closed handler interface.</summary>
    public bool HasMethod(Type entity, Type handlerInterface) {
        foreach (var method in GetMethods(entity)) {
            if (ResourceMethodHandlerHelper.FindHandlerInterface(method.Handler) == handlerInterface) {
                return true;
            }
        }
        return false;
    }

    /// <summary>Finds the registration for an actual verb and its selected closed handler interface.</summary>
    public bool TryResolveMethod(Type entity, Type handlerInterface, string verb,
        [NotNullWhen(true)] out ResourceMethodRegistration? method) {
        foreach (var candidate in GetMethods(entity)) {
            if (string.Equals(candidate.Verb, verb, StringComparison.Ordinal)
             && ResourceMethodHandlerHelper.FindHandlerInterface(candidate.Handler) == handlerInterface) {
                method = candidate;
                return true;
            }
        }

        method = null;
        return false;
    }

    public void Add(ResourceAttribute resource, IReadOnlyList<ResourceMethodAttribute> methods) => Merge(resource, methods);

    public void Register(ResourceAttribute resource, IReadOnlyList<ResourceMethodAttribute> methods) => Merge(resource, methods);

    public void Emit(IServiceCollection services, ResourcePipelineWiring wiring) {
        if (_emitted) {
            return;
        }

        EnsureMutable();
        foreach (var entry in _ordered) {
            entry.Registration = Prepare(entry.Input, wiring);
        }

        _emitted = true;
        Seal();
        foreach (var entry in _ordered) {
            entry.Emitted = true;
            EmitEntry(services, entry.Registration, wiring);
        }
    }

    public void EmitResource(
        IServiceCollection                     services,
        ResourceAttribute                      resource,
        IReadOnlyList<ResourceMethodAttribute> methods,
        ResourcePipelineWiring                 wiring
    ) {
        EnsureMutable(resource.Entity);
        var incoming = new ResourceRegistration(resource, methods);
        var handle   = incoming.Entity.TypeHandle;
        var existing = _resources.GetValueOrDefault(handle);
        var input = existing is not null
            ? Merge(existing.Input, incoming)
            : incoming.WithMethods(MergeMethods([], incoming.Methods, incoming.Entity));
        var prepared = Prepare(input, wiring);
        if (existing is { Emitted: true }) {
            EnsureEmittedCompatible(existing.Registration, prepared, requireAllCurrentMethods: true);
        }

        if (existing is null) {
            ClaimResourceNames(input.Entity);
            var entry = new Entry(input, prepared) { Emitted = true };
            _resources.Add(handle, entry);
            _ordered.Add(entry);
        } else {
            existing.Input        = input;
            existing.Registration = prepared;
            existing.Emitted      = true;
        }

        EmitEntry(services, prepared, wiring);
    }

    private static void EnsureEmittedCompatible(
        ResourceRegistration current,
        ResourceRegistration next,
        bool                 requireAllCurrentMethods
    ) {
        if (!string.Equals(current.AuthenticationScheme, next.AuthenticationScheme, StringComparison.Ordinal)) {
            throw Conflict(current.Entity, "authentication scheme");
        }

        if (!OperationsEqual(current.Operations, next.Operations)) {
            throw Conflict(current.Entity, "operations");
        }

        var currentMethods = current.Methods.ToDictionary(m => m.Verb, StringComparer.Ordinal);
        foreach (var candidate in next.Methods) {
            if (!currentMethods.TryGetValue(candidate.Verb, out var method)) {
                throw Conflict(current.Entity, $"method '{candidate.Verb}'");
            }

            if (candidate.Handler != method.Handler
             || candidate.Scope != method.Scope
             || candidate.Method != method.Method) {
                throw Conflict(current.Entity, $"method '{candidate.Verb}'");
            }
        }

        if (requireAllCurrentMethods) {
            var nextMethods = next.Methods.ToDictionary(m => m.Verb, StringComparer.Ordinal);
            foreach (var method in current.Methods) {
                if (!nextMethods.ContainsKey(method.Verb)) {
                    throw Conflict(current.Entity, $"method '{method.Verb}'");
                }
            }
        }
    }

    private static bool OperationsEqual(IReadOnlyList<Operations>? current, IReadOnlyList<Operations>? next) {
        if (current is null && next is null) {
            return true;
        }

        if (current is null || next is null) {
            return false;
        }

        return current.ToHashSet().SetEquals(next);
    }

    public void ActivateAuthentication() {
        EnsureMutable();
        _authentication = true;
    }

    public void ActivateAuthorization() {
        EnsureMutable();
        _authorization = true;
    }

    public void ActivateAuthorization(Type entity) {
        EnsureMutable(entity);
        _authorizedEntities.Add(entity);
    }

    public void Exclude(ResourcePipelineStage stage) {
        EnsureMutable();
        Stages.Exclude(stage);
    }

    private Entry Merge(ResourceAttribute resource, IReadOnlyList<ResourceMethodAttribute> methods) {
        EnsureMutable(resource.Entity);
        var incoming = new ResourceRegistration(resource, methods);
        var handle = incoming.Entity.TypeHandle;
        var existing = _resources.GetValueOrDefault(handle);
        var input = existing is not null
            ? Merge(existing.Input, incoming)
            : incoming.WithMethods(MergeMethods([], incoming.Methods, incoming.Entity));

        if (existing is { Emitted: true }) {
            EnsureEmittedCompatible(existing.Registration, input, requireAllCurrentMethods: false);
            var mergedRegistration = new ResourceRegistration(
                existing.Registration,
                input.AuthenticationScheme,
                input.DefaultPageSize,
                input.MaxPageSize,
                input.ConfiguredTotalSize,
                input.Endpoints,
                input.Operations,
                MergeMethods(existing.Registration.Methods, input.Methods, input.Entity));
            existing.Input        = input;
            existing.Registration = mergedRegistration;
            return existing;
        }

        var entry = existing ?? new Entry(input, input);
        entry.Input = input;
        entry.Registration = input;
        if (existing is null) {
            ClaimResourceNames(input.Entity);
            _resources.Add(handle, entry);
            _ordered.Add(entry);
        }

        return entry;
    }

    private void EmitEntry(IServiceCollection services, ResourceRegistration resource, ResourcePipelineWiring wiring) {
        wiring.RegisterResource(services, resource, Stages);
        foreach (var method in resource.Methods) {
            wiring.RegisterMethod(services, resource, method, Stages);
        }

        var authentication = _authentication || resource.AuthenticationScheme is not null;
        var authorization = _authorization || _authorizedEntities.Contains(resource.Entity);
        if (authentication) wiring.RegisterAuthentication(services, resource, resource.Methods);
        if (authorization) wiring.RegisterAuthorization(services, resource, resource.Methods);
    }

    private static ResourceRegistration Prepare(ResourceRegistration input, ResourcePipelineWiring wiring) =>
        input.WithMethods(MergeMethods([], wiring.PrepareMethods(input), input.Entity));

    private static ResourceRegistration Merge(ResourceRegistration current, ResourceRegistration incoming) {
        if (current.Request != incoming.Request || current.Detail != incoming.Detail || current.Summary != incoming.Summary) {
            throw Conflict(current.Entity, "type roles");
        }
        var scheme = MergeValue(current.AuthenticationScheme, incoming.AuthenticationScheme, current.Entity, "authentication scheme");
        var defaultPage = MergeValue(current.DefaultPageSize == 0 ? null : (int?)current.DefaultPageSize,
            incoming.DefaultPageSize == 0 ? null : (int?)incoming.DefaultPageSize, current.Entity, "default page size") ?? 0;
        var maxPage = MergeValue(current.MaxPageSize == 0 ? null : (int?)current.MaxPageSize,
            incoming.MaxPageSize == 0 ? null : (int?)incoming.MaxPageSize, current.Entity, "maximum page size") ?? 0;
        var total = MergeValue(current.ConfiguredTotalSize, incoming.ConfiguredTotalSize, current.Entity, "total size policy");
        var operations = current.Operations ?? incoming.Operations;
        if (current.Operations is not null && incoming.Operations is not null
            && !current.Operations.ToHashSet().SetEquals(incoming.Operations)) {
            throw Conflict(current.Entity, "operations");
        }
        IReadOnlyList<string>? endpoints = current.Endpoints is null || incoming.Endpoints is null ? null
            : Array.AsReadOnly(current.Endpoints.Concat(incoming.Endpoints).Distinct(StringComparer.Ordinal).ToArray());
        return new(current, scheme, defaultPage, maxPage, total, endpoints, operations,
            MergeMethods(current.Methods, incoming.Methods, current.Entity));
    }

    private static T? MergeValue<T>(T? current, T? incoming, Type entity, string field) where T : struct {
        if (current is not null && incoming is not null && !EqualityComparer<T>.Default.Equals(current.Value, incoming.Value)) {
            throw Conflict(entity, field);
        }
        return current ?? incoming;
    }

    private static string? MergeValue(string? current, string? incoming, Type entity, string field) {
        if (current is not null && incoming is not null && !string.Equals(current, incoming, StringComparison.Ordinal)) {
            throw Conflict(entity, field);
        }
        return current ?? incoming;
    }

    private static IReadOnlyList<ResourceMethodRegistration> MergeMethods(IReadOnlyList<ResourceMethodRegistration> current,
        IReadOnlyList<ResourceMethodRegistration> incoming, Type entity) {
        var methods = new Dictionary<string, ResourceMethodRegistration>(StringComparer.Ordinal);
        foreach (var method in current.Concat(incoming)) {
            if (methods.TryGetValue(method.Verb, out var existing)) {
                if (existing.Handler != method.Handler || existing.Scope != method.Scope || existing.Method != method.Method) {
                    throw Conflict(entity, $"method '{method.Verb}'");
                }
            } else methods.Add(method.Verb, method);
        }
        return Array.AsReadOnly(methods.Values.ToArray());
    }

    private void ClaimResourceNames(Type entity) {
        var descriptor      = ResourceNameDescriptor.ForType(entity);
        var pattern         = descriptor.Pattern is { } declared ? ResourceNameDescriptor.NormalizePattern(declared) : null;
        var collection      = descriptor.Collection;
        var patternOwner    = pattern is null ? null : _patterns.GetValueOrDefault(pattern);
        var collectionOwner = collection.Length == 0 ? null : _collections.GetValueOrDefault(collection);
        if (patternOwner is not null) {
            throw Conflict(entity, "canonical pattern", descriptor.Pattern ?? pattern ?? string.Empty, patternOwner);
        }
        if (collectionOwner is not null) {
            throw Conflict(entity, "collection name", collection, collectionOwner);
        }
        if (pattern is not null) _patterns.Add(pattern, entity);
        if (collection.Length > 0) _collections.Add(collection, entity);
    }

    private static InvalidOperationException Conflict(Type entity, string field) =>
        new($"Resource '{entity.FullName}' has conflicting {field} registrations.");

    private static InvalidOperationException Conflict(Type entity, string field, string value, Type existing) {
        var pattern = ResourceNameDescriptor.ForType(existing).Pattern;
        return new($"Resource '{entity.FullName}' has conflicting {field} '{value}' registrations; "
                 + $"'{existing.FullName}' already registers '{pattern}'.");
    }

    private void EnsureMutable(Type? entity = null) {
        if (_snapshot is not null) throw new InvalidOperationException(
            $"Resource '{entity?.FullName ?? "registry"}' cannot be configured after the registry has been read. Register every resource while configuring services.");
    }

    private void Seal() {
        _snapshot ??= Array.AsReadOnly(_ordered.Select(entry => entry.Registration).ToArray());
    }

    private sealed class Entry(ResourceRegistration input, ResourceRegistration registration)
    {
        public ResourceRegistration Input = input;
        public ResourceRegistration Registration = registration;
        public bool Emitted;
    }
}
