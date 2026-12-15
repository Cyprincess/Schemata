using System;
using Microsoft.AspNetCore.Builder;
using Schemata.Core.Features;

namespace Schemata.Tenancy.Foundation.State;

internal sealed class TenantStatePipelineBranchProvider : IStatePipelineBranchProvider
{
    public bool TryUseBranch(IApplicationBuilder app, object branchKey, Action<IApplicationBuilder> configure) {
        app.UseTenantStatePipeline(branchKey, configure);
        return true;
    }
}
