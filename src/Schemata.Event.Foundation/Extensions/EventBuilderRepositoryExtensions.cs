using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Event.Foundation.Builders;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>Repository-backed dynamic matching extensions for <see cref="EventBuilder" />.</summary>
public static class EventBuilderRepositoryExtensions
{
    /// <summary>Registers <see cref="RepositoryEventSubscriptionSource" /> as the host's dynamic subscription source.</summary>
    public static EventBuilder UseRepositorySubscriptions(this EventBuilder builder) {
        builder.Services.TryAddScoped<IEventSubscriptionSource, RepositoryEventSubscriptionSource>();
        return builder;
    }
}
