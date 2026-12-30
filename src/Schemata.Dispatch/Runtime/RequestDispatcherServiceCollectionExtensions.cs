using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Dispatch;
using Schemata.Dispatch.Runtime;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

public static class RequestDispatcherServiceCollectionExtensions
{
    /// <summary>
    ///     Installs scoped request dispatch and message scopes. The in-process dispatcher is the
    ///     default when the application has not selected another dispatcher or dispatcher factory.
    /// </summary>
    public static IServiceCollection AddDispatch(this IServiceCollection services) {
        services.AddSchemataMessageScopeRoot();
        services.TryAddSingleton<IMessageExecutionScopeFactory, MessageExecutionScopeFactory>();
        services.TryAddSingleton<IMessageExecutionScopeRunner, MessageExecutionScopeRunner>();
        services.TryAddSingleton<IRequestExecutor, RequestExecutor>();
        services.TryAddSingleton<RequestContracts>();
        services.TryAddSingleton<IRequestDispatcherScopeFactory, InProcessRequestDispatcherScopeFactory>();
        services.TryAddScoped<IRequestDispatcher>(sp =>
            sp.GetRequiredService<IRequestDispatcherScopeFactory>().Create(sp));

        return services;
    }

    /// <summary>
    ///     Registers the root scope marker used by <see cref="MessageContexts.CaptureAsync" /> to
    ///     distinguish singleton-injected root scopes from active child scopes.
    /// </summary>
    public static IServiceCollection AddSchemataMessageScopeRoot(this IServiceCollection services) {
        services.TryAddSingleton<MessageScopeRoot>();
        services.TryAddTransient(sp => new MessageScopeIdentity(sp));
        return services;
    }
}

