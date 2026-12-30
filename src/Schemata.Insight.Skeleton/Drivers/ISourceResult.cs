using System;
using System.Collections.Generic;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;

namespace Schemata.Insight.Skeleton.Drivers;

/// <summary>
///     A source driver's streamed result: nested string-keyed rows and the schema describing them.
/// </summary>
public interface ISourceResult : IAsyncDisposable
{
    /// <summary>The streamed rows.</summary>
    IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Rows { get; }

    /// <summary>The schema describing each row.</summary>
    IReadOnlyList<FieldDescriptor> Schema { get; }

    /// <summary>
    ///     The applied <see cref="SubPlan.Page" /> request. A null result means the stream has
    ///     neither skipped nor truncated rows for that request.
    /// </summary>
    SourcePage? Page { get; }
}

/// <summary>Metadata for a page whose stream already includes the requested lookahead.</summary>
/// <param name="TotalSize">The total before paging, or null if unavailable or not requested.</param>
public sealed record SourcePage(int? TotalSize);
