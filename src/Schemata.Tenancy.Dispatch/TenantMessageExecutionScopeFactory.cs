using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Dispatch;
using Schemata.Tenancy.Skeleton;
using Schemata.Tenancy.Skeleton.Entities;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Tenancy.Dispatch;

public sealed class TenantMessageExecutionScopeFactory<TTenant>(IServiceScopeFactory scopes) : IMessageExecutionScopeFactory
    where TTenant : SchemataTenant
{
    public bool RequiresTransition(IServiceProvider scope, MessageContext context) {
        var target = TenantMessageContextPropagator.Identity(context.Items);
        return scope.GetService<TenantIdentity>() != target;
    }

    public MessageContext BindToCurrentScope(IServiceProvider scope, MessageContext saved) {
        var items = new Dictionary<string, string?>(saved.Items, StringComparer.Ordinal);
        TenantMessageContextPropagator.Bind(items, scope);
        return new(items);
    }

    public async ValueTask<MessageExecutionScope> CreateAsync(MessageContext? context, CancellationToken ct = default) {

        ct.ThrowIfCancellationRequested();
        var identity = TenantMessageContextPropagator.Identity(context?.Items);
        var bootstrap = scopes.CreateAsyncScope();
        AsyncServiceScope? final = null;
        Exception? failure = null;
        try {
            var factory = bootstrap.ServiceProvider.GetRequiredService<ITenantServiceScopeFactory<TTenant>>();
            final = await factory.CreateAsync(identity, ct);
        } catch (Exception error) {
            failure = error;
        }
        try { await bootstrap.DisposeAsync(); }
        catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) {
            if (final is { } abandoned) {
                try {
                    await abandoned.DisposeAsync();
                }
                catch (Exception error) { failure = new AggregateException(failure, error); }
            }
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        if (final is not { } scope) {
            throw new InvalidOperationException("The tenant message execution scope was not created.");
        }

        return new(scope);
    }
}
