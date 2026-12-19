using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Mapster;
using MapsterMapper;
using Schemata.Mapping.Foundation;
using Schemata.Mapping.Skeleton;

namespace Schemata.Mapping.Mapster;

/// <summary>
///     Mapster-backed implementation of <see cref="ISimpleMapper" />.
/// </summary>
public sealed class SimpleMapper : ISimpleMapper
{
    private static readonly ConditionalWeakTable<TypeAdapterConfig, Mapper> MaskedMappers = new();

    private readonly TypeAdapterConfig _config;
    private readonly Mapper _mapper;

    /// <summary>
    ///     Initializes a new instance wrapping the given Mapster configuration.
    /// </summary>
    /// <param name="config">The Mapster type adapter configuration.</param>
    public SimpleMapper(TypeAdapterConfig config) {
        _config = config;
        _mapper = new(config);
    }

    #region ISimpleMapper Members

    public TDestination? Map<TSource, TDestination>(TSource source) {
        return _mapper.Map<TSource, TDestination>(source);
    }

    public void Map<TSource, TDestination>(TSource source, TDestination destination) {
        SimpleMapperHelper.MapMerging(source, destination,
                                      (s, d) => SimpleMapperHelper.ReconcileReplacement(_mapper.Map(s, d), d));
    }

    public void Map<TSource, TDestination>(TSource source, TDestination destination, IEnumerable<string> fields) {
        SimpleMapperHelper.MapWithMask(
            source,
            destination,
            fields,
            (s, d) => SimpleMapperHelper.ReconcileReplacement(_mapper.Map(s, d), d),
            s => MaskedMappers.GetValue(_config, static config => {
                var masked = config.Clone();
                masked.Default.IgnoreNullValues(false);
                return new(masked);
            }).Map<TSource, TDestination>(s));
    }

    #endregion
}
