using System.Collections.Generic;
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
    private readonly Mapper _mapper;
    private readonly Mapper _masked;

    /// <summary>
    ///     Initializes a new instance wrapping the given Mapster configuration.
    /// </summary>
    /// <param name="config">The Mapster type adapter configuration.</param>
    public SimpleMapper(TypeAdapterConfig config) {
        _mapper = new(config);

        var masked = config.Clone();
        masked.Default.IgnoreNullValues(false);
        _masked = new(masked);
    }

    /// <summary>
    ///     Initializes a new instance with separate configurations for standard and masked projection.
    /// </summary>
    /// <param name="config">The Mapster type adapter configuration.</param>
    /// <param name="masked">The Mapster type adapter configuration preserving explicit null values for field-masked projection.</param>
    public SimpleMapper(TypeAdapterConfig config, TypeAdapterConfig masked) {
        _mapper = new(config);
        _masked = ReferenceEquals(config, masked) ? _mapper : new(masked);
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
            s => _masked.Map<TSource, TDestination>(s));
    }

    #endregion
}
