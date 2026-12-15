using System;
using Microsoft.AspNetCore.Builder;

namespace Schemata.Core.Features;

/// <summary>
///     Routes state middleware registration through a branched request pipeline.
/// </summary>
public interface IStatePipelineBranchProvider
{
    /// <summary>
    ///     Wires a state middleware branch identified by <paramref name="branchKey" /> onto
    ///     <paramref name="app" /> using <paramref name="configure" />.
    /// </summary>
    bool TryUseBranch(IApplicationBuilder app, object branchKey, Action<IApplicationBuilder> configure);
}
