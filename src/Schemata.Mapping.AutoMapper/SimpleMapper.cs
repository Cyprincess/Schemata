using System.Collections.Generic;
using AutoMapper;
using Schemata.Mapping.Foundation;
using Schemata.Mapping.Skeleton;

namespace Schemata.Mapping.AutoMapper;

/// <summary>
///     AutoMapper-backed implementation of <see cref="ISimpleMapper" />.
/// </summary>
public sealed class SimpleMapper : ISimpleMapper
{
    private readonly IMapper _mapper;
    private readonly IMapper _masked;

    /// <summary>
    ///     Initializes a new instance wrapping the given AutoMapper configuration.
    /// </summary>
    /// <param name="config">The AutoMapper configuration.</param>
    public SimpleMapper(MapperConfiguration config) : this(config, config) { }

    /// <summary>
    ///     Initializes a new instance with separate configurations for standard and masked projection.
    /// </summary>
    /// <param name="config">The AutoMapper configuration.</param>
    /// <param name="masked">The AutoMapper configuration preserving explicit null values for field-masked projection.</param>
    public SimpleMapper(MapperConfiguration config, MapperConfiguration masked) {
        _mapper = new Mapper(config);
        _masked = ReferenceEquals(config, masked) ? _mapper : new Mapper(masked);
    }

    #region ISimpleMapper Members

    public TDestination? Map<TSource, TDestination>(TSource source) {
        return _mapper.Map<TSource, TDestination>(source);
    }

    public void Map<TSource, TDestination>(TSource source, TDestination destination) {
        SimpleMapperHelper.MapMerging(source, destination, (s, d) => _mapper.Map(s, d));
    }

    public void Map<TSource, TDestination>(TSource source, TDestination destination, IEnumerable<string> fields) {
        SimpleMapperHelper.MapWithMask(
            source,
            destination,
            fields,
            (s, d) => _mapper.Map(s, d),
            s => _masked.Map<TSource, TDestination>(s));
    }

    #endregion
}
