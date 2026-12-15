using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using Mapster;
using Schemata.Mapping.Skeleton;
using Schemata.Mapping.Skeleton.Configurations;

namespace Schemata.Mapping.Mapster;

/// <summary>
///     Translates Schemata mapping configurations into Mapster type adapter rules.
/// </summary>
public static class MapsterConfigurator
{
    private static readonly MethodInfo MapMethod =
        typeof(MapsterConfigurator).GetMethod(nameof(Map), 2, BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(TypeAdapterConfig), typeof(IEnumerable<IMapping>)], null)
        ?? throw new InvalidOperationException("Missing Mapster mapping registration method.");

    /// <summary>
    ///     Applies all <see cref="SchemataMappingOptions" /> mappings to the given Mapster configuration.
    /// </summary>
    /// <param name="config">The Mapster type adapter configuration.</param>
    /// <param name="options">The Schemata mapping options containing compiled mapping definitions.</param>
    /// <returns>The configuration for chaining.</returns>
    public static TypeAdapterConfig Configure(TypeAdapterConfig config, SchemataMappingOptions options) {
        foreach (var group in options.Mappings.GroupBy(m => (m.SourceType, m.DestinationType))) {
            var invoke = MapMethod.MakeGenericMethod(group.Key.SourceType, group.Key.DestinationType);
            invoke.Invoke(null, [config, group]);
        }

        return config;
    }

    private static void Map<TSource, TDestination>(TypeAdapterConfig config, IEnumerable<IMapping> mappings) {
        var setter = config.NewConfig<TSource, TDestination>();

        foreach (var mapping in mappings) {
            mapping.Invoke((with, destination, source, condition, ignored) => {
                if (with is Expression<Func<TSource, TDestination>> converter) {
                    setter.MapWith(converter);
                    return;
                }

                if (ignored) {
                    if (destination is Expression<Func<TDestination, object?>> ignoredMember) {
                        setter.Ignore(ignoredMember);
                    }
                    return;
                }

                if (destination is not Expression<Func<TDestination, object>> member) {
                    return;
                }

                if (condition is Expression<Func<TSource, TDestination, bool>> predicate) {
                    setter.IgnoreIf(predicate, member);
                }

                if (source is not Expression<Func<TSource, object>> expression) {
                    return;
                }

                setter.Map(member, expression);
            });
        }
    }
}
