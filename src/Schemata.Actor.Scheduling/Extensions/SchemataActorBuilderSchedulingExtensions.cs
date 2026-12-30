using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Actor.Foundation;
using Schemata.Actor.Scheduling.Features;
using Schemata.Actor.Scheduling.Runtime;
using Schemata.Dispatch;
using Schemata.Scheduling.Skeleton.Entities;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder
{
    /// <summary><see cref="SchemataActorBuilder" /> extensions for the Actor.Scheduling bridge.</summary>
    public static class SchemataActorBuilderSchedulingExtensions
    {
        /// <summary>Enables the default <see cref="SchemataActorSchedulingFeature{TJob,TExecution}" />.</summary>
        /// <param name="builder">The actor builder.</param>
        /// <returns>The builder for chaining.</returns>
        public static SchemataActorBuilder UseScheduling(this SchemataActorBuilder builder) {
            return builder.UseScheduling<SchemataJob, SchemataJobExecution>();
        }

        /// <summary>Enables <see cref="SchemataActorSchedulingFeature{TJob,TExecution}" />.</summary>
        /// <param name="builder">The actor builder.</param>
        /// <returns>The builder for chaining.</returns>
        public static SchemataActorBuilder UseScheduling<TJob, TExecution>(this SchemataActorBuilder builder)
            where TJob : SchemataJob, new()
            where TExecution : SchemataJobExecution, new() {
            builder.AddFeature<SchemataActorSchedulingFeature<TJob, TExecution>>();

            return builder;
        }
    }
}

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary><see cref="IServiceCollection" /> extensions for registering named actor reminder payloads.</summary>
    public static class ActorReminderMessageServiceCollectionExtensions
    {
        /// <summary>
        ///     Binds a stable reminder payload <paramref name="key" /> bidirectionally to
        ///     <typeparamref name="TMessage" />. Rejects conflicting key or type bindings.
        /// </summary>
        /// <typeparam name="TMessage">The concrete closed reminder message type.</typeparam>
        /// <param name="services">The target service collection.</param>
        /// <param name="key">Stable payload key stored in scheduled reminder job variables.</param>
        /// <returns>The service collection for chaining.</returns>
        public static IServiceCollection AddActorReminderMessage<TMessage>(this IServiceCollection services, string key)
            where TMessage : IMessage {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentException.ThrowIfNullOrWhiteSpace(key);

            var registration = new ActorReminderMessageRegistration(key, typeof(TMessage));
            foreach (var existing in services) {
                if (existing.ServiceType == typeof(ActorReminderMessageRegistration)
                 && existing.ImplementationInstance is ActorReminderMessageRegistration current
                 && ActorReminderMessageRegistry.IsDuplicateOrThrow(current, registration)) {
                    return services;
                }
            }

            services.AddSingleton(registration);
            services.TryAddSingleton<ActorReminderMessageRegistry>();
            return services;
        }
    }
}
