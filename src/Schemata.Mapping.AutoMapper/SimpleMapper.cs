using System.Collections.Generic;
using System.Runtime.CompilerServices;
using AutoMapper;
using Schemata.Mapping.Foundation;
using Schemata.Mapping.Skeleton;

namespace Schemata.Mapping.AutoMapper;

/// <summary>
///     AutoMapper-backed implementation of <see cref="ISimpleMapper" />.
/// </summary>
public sealed class SimpleMapper : ISimpleMapper
{
    private static readonly ConditionalWeakTable<MapperConfiguration, IMapper> MaskedMappers = new();

    private readonly MapperConfiguration _config;
    private readonly IMapper             _mapper;

    /// <summary>
    ///     Initializes a new instance wrapping the given AutoMapper configuration.
    /// </summary>
    /// <param name="config">The AutoMapper configuration.</param>
    public SimpleMapper(MapperConfiguration config) {
        _config = config;
        _mapper = new Mapper(config);
    }

    internal static void RegisterMasked(MapperConfiguration config, MapperConfiguration masked) {
        MaskedMappers.AddOrUpdate(config, new Mapper(masked));
    }

    #region ISimpleMapper Members

    public TDestination? Map<TSource, TDestination>(TSource source) {
        return _mapper.Map<TSource, TDestination>(source);
    }

    public void Map<TSource, TDestination>(TSource source, TDestination destination) {
        SimpleMapperHelper.MapMerging(source, destination, (s, d) => _mapper.Map(s, d));
    }

    public void Map<TSource, TDestination>(TSource source, TDestination destination, IEnumerable<string> fields) {
        var projector = MaskedMappers.TryGetValue(_config, out var masked) ? masked : _mapper;
        SimpleMapperHelper.MapWithMask(
            source,
            destination,
            fields,
            (s, d) => _mapper.Map(s, d),
            s => projector.Map<TSource, TDestination>(s));
    }

    #endregion
}
