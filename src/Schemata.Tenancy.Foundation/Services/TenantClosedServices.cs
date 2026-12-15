using System;
using System.Collections;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Tenancy.Foundation.Services;

internal sealed class TenantClosedServices
{
    private readonly Dictionary<Type, Slot> _slots = new();

    public ServiceDescriptor Wrap(ServiceDescriptor descriptor) {
        if (!_slots.TryGetValue(descriptor.ServiceType, out var slot)) {
            slot = new(descriptor.ServiceType);
            _slots.Add(descriptor.ServiceType, slot);
        }

        if (descriptor.IsKeyedService) {
            if (descriptor.KeyedImplementationInstance is { } atKey) {
                return ServiceDescriptor.KeyedSingleton(slot.Type, descriptor.ServiceKey, slot.Box(atKey));
            }

            return new ServiceDescriptor(slot.Type, descriptor.ServiceKey, (provider, key) => {
                var context = provider.GetRequiredService<TenantResolutionContext>();
                var instance = descriptor.KeyedImplementationFactory is { } factory
                    ? factory(context.Services, key)
                    : ActivatorUtilities.CreateInstance(context.Services, descriptor.KeyedImplementationType
                        ?? throw new InvalidOperationException());
                return slot.Box(context.Disposal.Capture(instance));
            }, descriptor.Lifetime);
        }

        if (descriptor.ImplementationInstance is { } instance) {
            return ServiceDescriptor.Singleton(slot.Type, slot.Box(instance));
        }

        return new ServiceDescriptor(slot.Type, provider => {
            var context = provider.GetRequiredService<TenantResolutionContext>();
            var value = descriptor.ImplementationFactory is { } factory
                ? factory(context.Services)
                : ActivatorUtilities.CreateInstance(context.Services, descriptor.ImplementationType
                    ?? throw new InvalidOperationException());
            return slot.Box(context.Disposal.Capture(value));
        }, descriptor.Lifetime);
    }

    public object? Resolve(IServiceProvider provider, Type type, object? key) {
        return _slots.TryGetValue(type, out var slot) && GetService(provider, slot.Type, key) is Box value
            ? value.Value
            : null;
    }

    public void AppendEnumerable(IServiceProvider provider, Type enumerable, Type element, object? key, List<object?> items) {
        if (Resolve(provider, enumerable, key) is IEnumerable explicitRegistration) {
            foreach (var item in explicitRegistration) {
                items.Add(item);
            }
        } else if (_slots.TryGetValue(element, out var slot)
                && GetService(provider, slot.EnumerableType, key) is IEnumerable<Box> registered) {
            foreach (var item in registered) {
                items.Add(item.Value);
            }
        }
    }

    public bool IsService(IServiceProvider provider, Type type, object? key) {
        if (!_slots.TryGetValue(type, out var slot)) {
            return false;
        }

        return key is null
            ? provider.GetRequiredService<IServiceProviderIsService>().IsService(slot.Type)
            : provider.GetRequiredService<IServiceProviderIsKeyedService>().IsKeyedService(slot.Type, key);
    }

    private static object? GetService(IServiceProvider provider, Type type, object? key) {
        return key is null ? provider.GetService(type)
            : provider is IKeyedServiceProvider keyed ? keyed.GetKeyedService(type, key) : null;
    }

    private class Box(object? value)
    {
        public object? Value { get; } = value;
    }

    // DI caches the non-disposable slot; the composite owns the contained service.
    private sealed class Box<T>(object? value) : Box(value)
    {
        public static Box Create(object? value) => new Box<T>(value);
    }

    private sealed class Slot
    {
        public Slot(Type serviceType) {
            Type = typeof(Box<>).MakeGenericType(serviceType);
            EnumerableType = typeof(IEnumerable<>).MakeGenericType(Type);
            var method = Type.GetMethod(nameof(Box<object>.Create)) ?? throw new InvalidOperationException();
            Box = method.CreateDelegate<Func<object?, Box>>();
        }

        public Type Type { get; }
        public Type EnumerableType { get; }
        public Func<object?, Box> Box { get; }
    }
}
