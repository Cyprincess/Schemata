using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Tenancy.Foundation.Services;

internal sealed record OpenGenericEntry(
    int               Order,
    ServiceDescriptor Descriptor,
    Type              ImplementationType
);

/// <summary>
///     Resolves open-generic tenant service descriptors with constraint validation and
///     lifetime-scoped activation.
/// </summary>
internal sealed class TenantOpenGenericRegistry
{
    private readonly Dictionary<Type, List<OpenGenericEntry>>                           _byDefinition;
    private readonly Dictionary<Type, List<int>>                                        _closedOrders;
    private readonly Dictionary<(Type ServiceType, object ServiceKey), List<int>>       _keyedClosedOrders;
    private readonly ConcurrentDictionary<(Type OpenImpl, Type ClosedService), Type?>   _closedTypes = new();
    private readonly ConcurrentDictionary<Type, bool>                                   _hasServiceKeyCache = new();

    public TenantOpenGenericRegistry(
        IReadOnlyList<OpenGenericEntry>                              entries,
        Dictionary<Type, List<int>>                                  closedOrders,
        Dictionary<(Type ServiceType, object ServiceKey), List<int>> keyedClosedOrders
    ) {
        _closedOrders      = closedOrders;
        _keyedClosedOrders = keyedClosedOrders;
        _byDefinition      = new Dictionary<Type, List<OpenGenericEntry>>();

        foreach (var entry in entries) {
            if (!_byDefinition.TryGetValue(entry.Descriptor.ServiceType, out var list)) {
                list = [];
                _byDefinition[entry.Descriptor.ServiceType] = list;
            }

            list.Add(entry);
        }
    }

    public bool HasMatch(Type serviceType, object? serviceKey) {
        if (_byDefinition.Count == 0) {
            return false;
        }

        if (serviceType.IsGenericTypeDefinition) {
            if (!_byDefinition.TryGetValue(serviceType, out var definitions)) {
                return false;
            }

            foreach (var entry in definitions) {
                if (MatchesKey(entry.Descriptor, serviceKey)) {
                    return true;
                }
            }

            return false;
        }

        if (!serviceType.IsGenericType || serviceType.ContainsGenericParameters) {
            return false;
        }

        if (!_byDefinition.TryGetValue(serviceType.GetGenericTypeDefinition(), out var candidates)) {
            return false;
        }

        foreach (var entry in candidates) {
            if (!MatchesKey(entry.Descriptor, serviceKey)) {
                continue;
            }

            if (TryCloseImplementation(entry.ImplementationType, serviceType, out _)) {
                return true;
            }
        }

        return false;
    }

    public object? ResolveSingle(
        Type                           closedServiceType,
        object?                        serviceKey,
        TenantCompositeServiceProvider root,
        CompositeScope?                scope
    ) {
        if (_byDefinition.Count == 0 || !closedServiceType.IsGenericType || closedServiceType.ContainsGenericParameters) {
            return null;
        }

        if (!_byDefinition.TryGetValue(closedServiceType.GetGenericTypeDefinition(), out var candidates)) {
            return null;
        }

        if (serviceKey is null) {
            for (var i = candidates.Count - 1; i >= 0; i--) {
                var entry = candidates[i];
                if (entry.Descriptor.IsKeyedService) {
                    continue;
                }

                if (!TryCloseImplementation(entry.ImplementationType, closedServiceType, out var closedImpl)) {
                    continue;
                }

                return Activate(entry.Descriptor, closedServiceType, closedImpl, null, root, scope);
            }

            return null;
        }

        // Exact key registrations take precedence over KeyedService.AnyKey regardless of order.
        for (var i = candidates.Count - 1; i >= 0; i--) {
            var entry = candidates[i];
            if (!entry.Descriptor.IsKeyedService || !Equals(entry.Descriptor.ServiceKey, serviceKey)) {
                continue;
            }

            if (!TryCloseImplementation(entry.ImplementationType, closedServiceType, out var closedImpl)) {
                continue;
            }

            return Activate(entry.Descriptor, closedServiceType, closedImpl, serviceKey, root, scope);
        }

        if (!Equals(serviceKey, KeyedService.AnyKey)) {
            for (var i = candidates.Count - 1; i >= 0; i--) {
                var entry = candidates[i];
                if (!entry.Descriptor.IsKeyedService || !Equals(entry.Descriptor.ServiceKey, KeyedService.AnyKey)) {
                    continue;
                }

                if (!TryCloseImplementation(entry.ImplementationType, closedServiceType, out var closedImpl)) {
                    continue;
                }

                return Activate(entry.Descriptor, closedServiceType, closedImpl, serviceKey, root, scope);
            }
        }

        return null;
    }

    public IReadOnlyList<(int Order, object Instance)> ResolveAll(
        Type                           closedElementType,
        object?                        serviceKey,
        TenantCompositeServiceProvider root,
        CompositeScope?                scope
    ) {
        if (_byDefinition.Count == 0 || !closedElementType.IsGenericType || closedElementType.ContainsGenericParameters) {
            return [];
        }

        if (!_byDefinition.TryGetValue(closedElementType.GetGenericTypeDefinition(), out var candidates)) {
            return [];
        }

        List<(int Order, object Instance)>? results = null;
        foreach (var entry in candidates) {
            if (!MatchesKey(entry.Descriptor, serviceKey)) {
                continue;
            }

            if (!TryCloseImplementation(entry.ImplementationType, closedElementType, out var closedImpl)) {
                continue;
            }

            var instance = Activate(entry.Descriptor, closedElementType, closedImpl, serviceKey, root, scope);
            (results ??= []).Add((entry.Order, instance));
        }

        return results ?? (IReadOnlyList<(int Order, object Instance)>)[];
    }

    public bool TryGetClosedOrders(Type serviceType, object? serviceKey, [NotNullWhen(true)] out IReadOnlyList<int>? orders) {
        if (serviceKey is null) {
            if (_closedOrders.TryGetValue(serviceType, out var list)) {
                orders = list;
                return true;
            }

            orders = null;
            return false;
        }

        _keyedClosedOrders.TryGetValue((serviceType, serviceKey), out var exactList);
        List<int>? anyList = null;
        if (!Equals(serviceKey, KeyedService.AnyKey)) {
            _keyedClosedOrders.TryGetValue((serviceType, KeyedService.AnyKey), out anyList);
        }

        if (exactList is null && anyList is null) {
            orders = null;
            return false;
        }

        if (anyList is null) {
            orders = exactList;
            return orders is not null;
        }

        if (exactList is null) {
            orders = anyList;
            return true;
        }

        var merged = new List<int>(exactList.Count + anyList.Count);
        var ei     = 0;
        var ai     = 0;
        while (ei < exactList.Count && ai < anyList.Count) {
            if (exactList[ei] <= anyList[ai]) {
                merged.Add(exactList[ei++]);
            } else {
                merged.Add(anyList[ai++]);
            }
        }
        while (ei < exactList.Count) merged.Add(exactList[ei++]);
        while (ai < anyList.Count) merged.Add(anyList[ai++]);
        orders = merged;
        return true;
    }

    internal object CreateInstance(IServiceProvider provider, Type closedImpl, object? serviceKey) {
        if (!HasServiceKeyParameter(closedImpl)) {
            return ActivatorUtilities.CreateInstance(provider, closedImpl);
        }

        return CreateInstanceWithServiceKey(provider, closedImpl, serviceKey);
    }

    private bool HasServiceKeyParameter(Type closedImpl) {
        return _hasServiceKeyCache.GetOrAdd(closedImpl, static type => {
            foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)) {
                foreach (var param in ctor.GetParameters()) {
                    if (param.IsDefined(typeof(ServiceKeyAttribute), false)) {
                        return true;
                    }
                }
            }

            return false;
        });
    }

    private static object CreateInstanceWithServiceKey(IServiceProvider provider, Type closedImpl, object? serviceKey) {
        var constructors = closedImpl.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (constructors.Length == 0) {
            throw new InvalidOperationException($"A suitable constructor for type '{closedImpl}' could not be located.");
        }

        ConstructorInfo? preferred = null;
        foreach (var ctor in constructors) {
            if (ctor.IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), false)) {
                if (preferred is not null) {
                    throw new InvalidOperationException(
                        $"Multiple constructors were marked with {nameof(ActivatorUtilitiesConstructorAttribute)} on type '{closedImpl}'.");
                }
                preferred = ctor;
            }
        }

        if (preferred is not null) {
            return InvokeConstructor(preferred, provider, closedImpl, serviceKey);
        }

        var serviceProbe      = TenantCompositeServiceProvider.GetServiceProbe(provider);
        var keyedServiceProbe = TenantCompositeServiceProvider.GetKeyedServiceProbe(provider);

        ConstructorInfo? best      = null;
        var              bestArity = -1;
        var              ambiguous = false;

        foreach (var ctor in constructors) {
            var parameters = ctor.GetParameters();
            if (!CanSatisfy(parameters, serviceKey, serviceProbe, keyedServiceProbe)) {
                continue;
            }

            if (parameters.Length > bestArity) {
                best      = ctor;
                bestArity = parameters.Length;
                ambiguous = false;
            } else if (parameters.Length == bestArity) {
                ambiguous = true;
            }
        }

        if (best is null) {
            throw new InvalidOperationException(
                $"A suitable constructor for type '{closedImpl}' could not be located. Ensure the type is concrete and all parameters are registered.");
        }

        if (ambiguous) {
            throw new InvalidOperationException(
                $"Multiple constructors accepting all given argument types have been found in type '{closedImpl}'.");
        }

        return InvokeConstructor(best, provider, closedImpl, serviceKey);
    }

    private static bool CanSatisfy(
        ParameterInfo[]               parameters,
        object?                       serviceKey,
        IServiceProviderIsService?      serviceProbe,
        IServiceProviderIsKeyedService? keyedServiceProbe
    ) {
        foreach (var param in parameters) {
            if (param.IsDefined(typeof(ServiceKeyAttribute), false)) {
                if (!IsServiceKeyCompatible(param.ParameterType, serviceKey)) {
                    return false;
                }
                continue;
            }

            if (param.GetCustomAttribute<FromKeyedServicesAttribute>(false) is { } keyedAttr) {
                if (keyedServiceProbe?.IsKeyedService(param.ParameterType, keyedAttr.Key) == true || param.HasDefaultValue) {
                    continue;
                }
                return false;
            }

            if (serviceProbe?.IsService(param.ParameterType) == true || param.HasDefaultValue) {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsServiceKeyCompatible(Type parameterType, object? serviceKey) {
        if (serviceKey is null) {
            return !parameterType.IsValueType || Nullable.GetUnderlyingType(parameterType) is not null;
        }

        return parameterType.IsInstanceOfType(serviceKey);
    }

    private static object InvokeConstructor(
        ConstructorInfo  ctor,
        IServiceProvider provider,
        Type             closedImpl,
        object?          serviceKey
    ) {
        var parameters = ctor.GetParameters();
        var arguments  = new object?[parameters.Length];

        for (var i = 0; i < parameters.Length; i++) {
            var param = parameters[i];
            if (param.IsDefined(typeof(ServiceKeyAttribute), false)) {
                if (!IsServiceKeyCompatible(param.ParameterType, serviceKey)) {
                    throw new InvalidOperationException(
                        $"The type of the key used to lookup '{closedImpl}' ({serviceKey?.GetType().ToString() ?? "null"}) "
                      + $"does not match the type of the parameter '{param.Name}' ({param.ParameterType}).");
                }
                arguments[i] = serviceKey;
                continue;
            }

            if (param.GetCustomAttribute<FromKeyedServicesAttribute>(false) is { } keyedAttr) {
                if (provider is not IKeyedServiceProvider keyedProvider) {
                    throw new InvalidOperationException(
                        $"Unable to resolve keyed service for type '{param.ParameterType}' while activating '{closedImpl}'.");
                }

                var keyedValue = keyedProvider.GetKeyedService(param.ParameterType, keyedAttr.Key);
                if (keyedValue is null) {
                    if (param.HasDefaultValue) {
                        arguments[i] = param.DefaultValue;
                        continue;
                    }

                    throw new InvalidOperationException(
                        $"Unable to resolve keyed service for type '{param.ParameterType}' with key '{keyedAttr.Key}' while activating '{closedImpl}'.");
                }

                arguments[i] = keyedValue;
                continue;
            }

            var value = provider.GetService(param.ParameterType);
            if (value is null) {
                if (param.HasDefaultValue) {
                    arguments[i] = param.DefaultValue;
                    continue;
                }

                throw new InvalidOperationException(
                    $"Unable to resolve service for type '{param.ParameterType}' while attempting to activate '{closedImpl}'.");
            }

            arguments[i] = value;
        }

        try {
            return ctor.Invoke(arguments);
        } catch (TargetInvocationException error) when (error.InnerException is not null) {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }

    private bool TryCloseImplementation(
        Type                         openImpl,
        Type                         closedServiceType,
        [NotNullWhen(true)] out Type? closedImpl
    ) {
        closedImpl = _closedTypes.GetOrAdd((openImpl, closedServiceType), static key => {
            var (impl, service) = key;
            var args = service.GetGenericArguments();
            if (!AreConstraintsSatisfied(impl, args)) {
                return null;
            }

            Type closed;
            try {
                closed = impl.MakeGenericType(args);
            } catch (ArgumentException) {
                return null;
            }

            return service.IsAssignableFrom(closed) ? closed : null;
        });

        return closedImpl is not null;
    }

    private static bool AreConstraintsSatisfied(Type openImpl, Type[] typeArgs) {
        var genericParams = openImpl.GetGenericArguments();
        if (genericParams.Length != typeArgs.Length) {
            return false;
        }

        for (var i = 0; i < genericParams.Length; i++) {
            var param = genericParams[i];
            var arg   = typeArgs[i];
            var attrs = param.GenericParameterAttributes & GenericParameterAttributes.SpecialConstraintMask;

            if ((attrs & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0) {
                if (!arg.IsValueType || Nullable.GetUnderlyingType(arg) is not null) {
                    return false;
                }
            }

            if ((attrs & GenericParameterAttributes.ReferenceTypeConstraint) != 0) {
                if (arg.IsValueType) {
                    return false;
                }
            }

            if ((attrs & GenericParameterAttributes.DefaultConstructorConstraint) != 0) {
                if (!arg.IsValueType && (arg.IsAbstract || arg.GetConstructor(Type.EmptyTypes) is null)) {
                    return false;
                }
            }

            foreach (var constraint in param.GetGenericParameterConstraints()) {
                if (!constraint.ContainsGenericParameters && !constraint.IsAssignableFrom(arg)) {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool MatchesKey(ServiceDescriptor descriptor, object? serviceKey) {
        if (serviceKey is null) {
            return !descriptor.IsKeyedService;
        }

        return descriptor.IsKeyedService
            && (Equals(descriptor.ServiceKey, serviceKey) || Equals(descriptor.ServiceKey, KeyedService.AnyKey));
    }

    private static object Activate(
        ServiceDescriptor              descriptor,
        Type                           closedServiceType,
        Type                           closedImpl,
        object?                        serviceKey,
        TenantCompositeServiceProvider root,
        CompositeScope?                scope
    ) {
        return descriptor.Lifetime switch {
            ServiceLifetime.Singleton => root.GetOrCreateSingleton(descriptor, closedServiceType, closedImpl, serviceKey),
            ServiceLifetime.Scoped    => scope is not null
                ? scope.GetOrCreateScoped(descriptor, closedServiceType, closedImpl, serviceKey)
                : root.GetOrCreateRootScoped(descriptor, closedServiceType, closedImpl, serviceKey),
            ServiceLifetime.Transient => scope is not null
                ? scope.CreateTransient(closedImpl, serviceKey)
                : root.CreateTransient(closedImpl, serviceKey),
            _ => throw new ArgumentOutOfRangeException(nameof(descriptor), descriptor.Lifetime, "Unsupported service lifetime."),
        };
    }
}
