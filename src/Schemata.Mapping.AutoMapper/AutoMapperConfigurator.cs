using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using AutoMapper;
using Schemata.Mapping.Skeleton;
using Schemata.Mapping.Skeleton.Configurations;

namespace Schemata.Mapping.AutoMapper;

/// <summary>
///     Translates Schemata mapping configurations into AutoMapper profile rules.
/// </summary>
public static class AutoMapperConfigurator
{
    private static readonly MethodInfo MapMethod =
        typeof(AutoMapperConfigurator).GetMethod(nameof(Map), 2, BindingFlags.Static | BindingFlags.NonPublic,
            null, [typeof(IMapperConfigurationExpression), typeof(IEnumerable<IMapping>), typeof(bool)], null)
        ?? throw new InvalidOperationException("Missing AutoMapper mapping registration method.");

    /// <summary>
    ///     Applies all <see cref="SchemataMappingOptions" /> mappings to the given AutoMapper configuration.
    /// </summary>
    /// <param name="config">The AutoMapper configuration expression.</param>
    /// <param name="options">The Schemata mapping options containing compiled mapping definitions.</param>
    /// <param name="ignoreNulls">
    ///     Whether null source members are ignored during merge mapping. Masked projection passes
    ///     <see langword="false" /> so explicit null leaves overwrite destination property initializers.
    /// </param>
    /// <returns>The configuration expression for chaining.</returns>
    public static IMapperConfigurationExpression Configure(
        IMapperConfigurationExpression config,
        SchemataMappingOptions         options,
        bool                           ignoreNulls = true
    ) {
        foreach (var group in options.Mappings.GroupBy(m => (m.SourceType, m.DestinationType))) {
            var invoke = MapMethod.MakeGenericMethod(group.Key.SourceType, group.Key.DestinationType);
            invoke.Invoke(null, [config, group, ignoreNulls]);
        }

        return config;
    }

    private static void Map<TSource, TDestination>(
        IMapperConfigurationExpression config,
        IEnumerable<IMapping>          mappings,
        bool                           ignoreNulls
    ) {
        var setter = config.CreateMap<TSource, TDestination>();

        if (ignoreNulls) {
            setter.ForAllMembers(opts => opts.Condition((_, _, srcMember) => srcMember != null));
        }
        setter.PreserveReferences();

        foreach (var mapping in mappings) {
            mapping.Invoke((with, destination, source, condition, ignored) => {
                if (with is Expression<Func<TSource, TDestination>> converter) {
                    setter.ConvertUsing(converter);
                    return;
                }

                if (destination is not Expression<Func<TDestination, object>> member) {
                    return;
                }

                if (ignored) {
                    setter.ForMember(member, options => { options.Ignore(); });
                    return;
                }

                if (condition is Expression<Func<TSource, TDestination, bool>> predicate && source is null) {
                    var shouldIgnore = predicate.Compile();
                    setter.ForMember(member, options => { options.Condition((s, d) => !shouldIgnore(s, d)); });
                    return;
                }

                if (source is not Expression<Func<TSource, object>> expression) {
                    return;
                }

                setter.ForMember(member, options => {
                    options.MapFrom(expression);

                    if (condition is not Expression<Func<TSource, TDestination, bool>> predicate) {
                        return;
                    }

                    var shouldIgnore = predicate.Compile();
                    options.Condition((s, d) => !shouldIgnore(s, d));
                });
            });
        }
    }
}
