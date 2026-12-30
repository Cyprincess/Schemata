using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Schemata.Tenancy.Foundation.State;

/// <summary>
///     Selects the native middleware branch executed for a state pipeline on the current request.
///     Implementations are bound to one fixed service provider and must not capture request state.
/// </summary>
public interface ITenantStatePipelineProvider
{
    /// <summary>
    ///     Returns the native middleware branch identified by <paramref name="key" />, configured via
    ///     <paramref name="configure" /> and terminating at <paramref name="next" />, cached per
    ///     (key, next) pair.
    /// </summary>
    RequestDelegate Get(object key, Action<IApplicationBuilder> configure, RequestDelegate next);
}

/// <summary>
///     Composes native state middleware over a fixed service provider with a fresh
///     <see cref="ApplicationBuilder" /> seeded from the startup application properties.
/// </summary>
public sealed class DefaultTenantStatePipelineProvider : ITenantStatePipelineProvider
{
    private readonly ConcurrentDictionary<(object Key, RequestDelegate Next), Lazy<RequestDelegate>> _branches = new();
    private readonly IServiceProvider                                                        _services;
    private          IReadOnlyDictionary<string, object?>?                                   _properties;

    /// <param name="services">Services visible to the composed native middleware.</param>
    public DefaultTenantStatePipelineProvider(IServiceProvider services) {
        _services = services;
    }

    /// <inheritdoc />
    public RequestDelegate Get(object key, Action<IApplicationBuilder> configure, RequestDelegate next) {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentNullException.ThrowIfNull(next);

        var id = (key, next);
        var branch = _branches.GetOrAdd(id, static (candidate, state) => new Lazy<RequestDelegate>(
            () => state.Provider.Build(candidate.Next, state.Configure), LazyThreadSafetyMode.ExecutionAndPublication),
            (Provider: this, Configure: configure));
        try {
            return branch.Value;
        } catch {
            _branches.TryRemove(new KeyValuePair<(object, RequestDelegate), Lazy<RequestDelegate>>(id, branch));
            throw;
        }
    }

    /// <summary>Captures one startup application-property snapshot for every branch of this provider.</summary>
    public void Initialize(IReadOnlyDictionary<string, object?> properties) {
        Interlocked.CompareExchange(ref _properties, new Dictionary<string, object?>(properties), null);
    }

    private RequestDelegate Build(RequestDelegate next, Action<IApplicationBuilder> configure) {
        var builder = new ApplicationBuilder(_services);

        if (_properties is not null) {
            foreach (var (name, value) in _properties) {
                builder.Properties[name] = value;
            }
        }

        configure(builder);
        builder.Run(next);

        return builder.Build();
    }
}
