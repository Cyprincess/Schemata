using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Common.Errors;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.Skeleton;

namespace Schemata.Flow.Foundation;

/// <summary>
///     Loads source entities for resource start requests before invoking Flow.
/// </summary>
public sealed class FlowSourceLoader(
    IResourceTypeResolver resolver,
    IProcessRegistry      registry,
    IServiceProvider      services
)
{
    static FlowSourceLoader() {
        FlowLocalization.EnsureRegistered();
    }

    private readonly ConcurrentDictionary<Type, ISourceLoadStrategy> _strategies = new();

    public ValueTask<StartProcessRequest> CreateRequestAsync(
        string              definitionName,
        string              source,
        StartProcessOptions options,
        ClaimsPrincipal?    principal,
        CancellationToken   ct
    ) {
        if (string.IsNullOrWhiteSpace(options.DefinitionVersion)) throw new InvalidArgumentException(FlowResources.FLOW_DEFINITION_VERSION_REQUIRED);
        var reg = registry.GetRegistration(definitionName, options.DefinitionVersion);
        if (reg is null) {
            throw new NotFoundException(
                FlowResources.PROCESS_NOT_REGISTERED,
                new Dictionary<string, string?> { ["name"] = definitionName }
            );
        }

        var type = resolver.Resolve(source);
        if (type is null) {
            throw new NotFoundException(
                FlowResources.INVALID_REFERENCE,
                new Dictionary<string, string?> { ["value"] = source }
            );
        }

        if (!reg.SourceTypes.Values.Any(descriptor => descriptor.SourceType == type)) {
            throw SchemataResourceErrors.NotFound(type, source);
        }

        var strategy = _strategies.GetOrAdd(type, CreateStrategy);
        return strategy.CreateRequestAsync(services, reg.Name, source, new StartProcessOptions {
            DefinitionVersion = reg.Version, DisplayName = options.DisplayName,
            Description = options.Description, IdempotencyKey = options.IdempotencyKey,
        }, principal, ct);
    }

    private static ISourceLoadStrategy CreateStrategy(Type type) {
        var strategy = Activator.CreateInstance(typeof(SourceLoadStrategy<>).MakeGenericType(type));
        if (strategy is ISourceLoadStrategy typed) {
            return typed;
        }

        throw new InvalidOperationException($"Source load strategy for '{type.FullName}' could not be created.");
    }

    private interface ISourceLoadStrategy
    {
        ValueTask<StartProcessRequest> CreateRequestAsync(
            IServiceProvider    services,
            string              definitionName,
            string              source,
            StartProcessOptions options,
            ClaimsPrincipal?    principal,
            CancellationToken   ct
        );
    }

    private sealed class SourceLoadStrategy<TSource> : ISourceLoadStrategy
        where TSource : class, ICanonicalName
    {
        public async ValueTask<StartProcessRequest> CreateRequestAsync(
            IServiceProvider    services,
            string              definitionName,
            string              source,
            StartProcessOptions options,
            ClaimsPrincipal?    principal,
            CancellationToken   ct
        ) {
            var entity = await LoadAsync(services, source, ct);
            return new(
                definitionName,
                entity,
                typeof(TSource),
                entity.CanonicalName,
                options,
                principal);
        }

        private static async ValueTask<TSource> LoadAsync(IServiceProvider services, string source, CancellationToken ct) {
            var repository = services.GetRequiredService<IRepository<TSource>>();
            var container  = new ResourceRequestContainer<TSource>();
            Apply(container, source);
            var entity = await repository.SingleOrDefaultAsync(
                q => container.Query(q), ct, new QueryOptions(IgnoreSoftDelete: true));

            if (entity is not null) {
                return entity;
            }

            throw SchemataResourceErrors.NotFound<TSource>(source);
        }

        private static void Apply(ResourceRequestContainer<TSource> container, string source) {
            var descriptor = ResourceNameDescriptor.ForType<TSource>();
            var parsed     = descriptor.ParseCanonicalName(source);
            if (parsed is null) {
                throw SchemataResourceErrors.NotFound<TSource>(source);
            }

            var (parents, leaf) = parsed.Value;
            container.ApplyWhere(r => r.Name == leaf);
            container.ApplyWhere(descriptor.BuildParentPredicate<TSource>(parents));
        }
    }
}