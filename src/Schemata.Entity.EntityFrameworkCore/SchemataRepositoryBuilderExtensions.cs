using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Estimation;

// ReSharper disable once CheckNamespace
namespace Microsoft.AspNetCore.Builder;

/// <summary>
///     Extension methods for <see cref="SchemataRepositoryBuilder" /> to configure Entity Framework Core as the
///     repository provider.
/// </summary>
public static class SchemataRepositoryBuilderExtensions
{
    /// <summary>
    ///     Registers an Entity Framework Core <see cref="DbContext" /> as the repository data provider.
    /// </summary>
    /// <typeparam name="TContext">
    ///     The <see cref="DbContext" /> type to register (used as both the service and implementation type).
    /// </typeparam>
    /// <param name="builder">The repository builder.</param>
    /// <param name="configure">Optional callback to configure <see cref="DbContextOptionsBuilder" /> per service provider.</param>
    /// <param name="lifetime">
    ///     The lifetime of the native context factory and its options; the default keeps the
    ///     global singleton semantics.
    /// </param>
    /// <returns>The same builder for chaining.</returns>
    public static SchemataRepositoryBuilder UseEntityFrameworkCore<TContext>(
        this SchemataRepositoryBuilder                     builder,
        Action<IServiceProvider, DbContextOptionsBuilder>? configure,
        ServiceLifetime                                    lifetime = ServiceLifetime.Singleton
    )
        where TContext : DbContext {
        var user = configure ?? ((_, _) => { });

        builder.Services.AddDbContextFactory<TContext, SchemataDbContextFactory<TContext>>((sp, options) => {
            options.ReplaceService<IModelCustomizer, SchemataModelCustomizer>();

            user(sp, options);
        }, lifetime);

        return builder;
    }

    /// <summary>
    ///     Standard source registration entry for a repository-side native context factory:
    ///     registers <c>AddDbContextFactory</c> and the matching unit of work in the target
    ///     builder and records that a source was configured.
    /// </summary>
    /// <typeparam name="TContext">The <see cref="DbContext" /> type.</typeparam>
    /// <param name="builder">The target repository source builder.</param>
    /// <param name="configure">Callback to configure <see cref="DbContextOptionsBuilder" /> per service provider.</param>
    /// <param name="lifetime">
    ///     The lifetime of the factory and options; Scoped binds both to the composing tenant or
    ///     partition scope so its configuration is authoritative there.
    /// </param>
    /// <returns>The same builder for chaining.</returns>
    public static IRepositorySourceBuilder AddRepositorySource<TContext>(
        this IRepositorySourceBuilder                     builder,
        Action<IServiceProvider, DbContextOptionsBuilder> configure,
        ServiceLifetime                                   lifetime = ServiceLifetime.Scoped
    )
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        builder.Services.AddRepositorySource<TContext>(configure, lifetime);
        builder.MarkConfigured(typeof(TContext));

        return builder;
    }

    /// <summary>
    ///     Standard source registration entry for a repository-side native context factory:
    ///     registers <c>AddDbContextFactory</c> and the matching unit of work in the target
    ///     collection.
    /// </summary>
    /// <typeparam name="TContext">The <see cref="DbContext" /> type.</typeparam>
    /// <param name="services">The target service collection.</param>
    /// <param name="configure">Callback to configure <see cref="DbContextOptionsBuilder" /> per service provider.</param>
    /// <param name="lifetime">
    ///     The lifetime of the factory and options; Scoped binds both to the composing tenant or
    ///     partition scope so its configuration is authoritative there.
    /// </param>
    /// <returns>The same collection for chaining.</returns>
    public static IServiceCollection AddRepositorySource<TContext>(
        this IServiceCollection                           services,
        Action<IServiceProvider, DbContextOptionsBuilder> configure,
        ServiceLifetime                                   lifetime = ServiceLifetime.Scoped
    )
        where TContext : DbContext {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);

        services.AddDbContextFactory<TContext, SchemataDbContextFactory<TContext>>((sp, options) => {
            options.ReplaceService<IModelCustomizer, SchemataModelCustomizer>();

            configure(sp, options);
        }, lifetime);

        services.TryAddScoped<IUnitOfWork<TContext>, EfCoreUnitOfWork<TContext>>();

        return services;
    }

    private sealed class SchemataDbContextFactory<TContext>(
        IServiceProvider         sp,
        DbContextOptions<TContext> options
    ) : IDbContextFactory<TContext>, IRepositorySourceIdentity
        where TContext : DbContext
    {
        private static readonly ObjectFactory? TypedFactory       = TryCreateFactory(typeof(DbContextOptions<TContext>));
        private static readonly ObjectFactory? BaseFactory        = TryCreateFactory(typeof(DbContextOptions));
        private static readonly ObjectFactory? ParameterlessFactory = TryCreateFactory();

        public TContext CreateDbContext() {
            if (TypedFactory is not null) {
                return (TContext)TypedFactory(sp, [options]);
            }

            if (BaseFactory is not null) {
                return (TContext)BaseFactory(sp, [options]);
            }

            if (ParameterlessFactory is not null) {
                return (TContext)ParameterlessFactory(sp, []);
            }

            throw new InvalidOperationException(
                $"DbContext '{typeof(TContext)}' requires a constructor accepting DbContextOptions<{typeof(TContext).Name}>, DbContextOptions, or no options parameter.");
        }

        public string? TryGetIdentity(RepositoryBinding binding) {
            return EfCoreSourceKeys.TryCreateOptionsIdentity(options, binding);
        }

        private static ObjectFactory? TryCreateFactory(params Type[] argumentTypes) {
            foreach (var constructor in typeof(TContext).GetConstructors()) {
                var parameters = constructor.GetParameters();
                if (argumentTypes.Length == 0) {
                    if (!parameters.Any(p => typeof(DbContextOptions).IsAssignableFrom(p.ParameterType))) {
                        return ActivatorUtilities.CreateFactory(typeof(TContext), argumentTypes);
                    }
                } else if (parameters.Any(p => p.ParameterType == argumentTypes[0])) {
                    return ActivatorUtilities.CreateFactory(typeof(TContext), argumentTypes);
                }
            }

            return null;
        }
    }

    /// <summary>
    ///     Registers a unit of work for the specified Entity Framework Core <see cref="DbContext" />,
    ///     enabling cross-repository transactions.
    /// </summary>
    /// <typeparam name="TContext">The <see cref="DbContext" /> type.</typeparam>
    /// <param name="builder">The repository builder.</param>
    /// <returns>The same builder for chaining.</returns>
    public static SchemataRepositoryBuilder WithUnitOfWork<TContext>(this SchemataRepositoryBuilder builder)
        where TContext : DbContext {
        builder.Services.TryAddScoped<IUnitOfWork<TContext>, EfCoreUnitOfWork<TContext>>();

        return builder;
    }

    /// <summary>
    ///     Opts this context into database-plan estimates for supported root entity queries.
    /// </summary>
    /// <remarks>
    ///     Plan reads run through EF reader interception; SHOWPLAN mode commands use nonquery interception.
    ///     Interceptors receive the actual plan SQL and may reject it. Security-sensitive rewrites must
    ///     support that statement shape. Connection ownership and the current EF transaction are retained.
    /// </remarks>
    public static SchemataRepositoryBuilder WithCountEstimates<TContext>(
        this SchemataRepositoryBuilder builder,
        QueryEstimateProvider provider
    ) where TContext : DbContext {
        if (!Enum.IsDefined(provider)) {
            throw new ArgumentOutOfRangeException(nameof(provider));
        }

        builder.Services.TryAddScoped<IEfCoreCountEstimator<TContext>>(_ => new EfCoreCountEstimator<TContext>(provider));
        return builder;
    }
}
