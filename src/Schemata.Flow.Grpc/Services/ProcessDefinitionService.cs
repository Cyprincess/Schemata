using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using ProtoBuf.Grpc;
using Schemata.Abstractions.Resource;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Grpc.Wire;
using Schemata.Messaging.Skeleton;

namespace Schemata.Flow.Grpc.Services;

/// <summary>Lists registry-backed Flow process definitions for gRPC clients.</summary>
public sealed class ProcessDefinitionService(IQueryDispatcher dispatcher)
{
    /// <summary>Lists registered process definitions matching the requested name and version.</summary>
    public async ValueTask<ListResultBase<ProcessDefinitionInfo, ProcessDefinitionInfo>> ListProcessDefinitionsAsync(
        ListProcessDefinitionsRequest request,
        CallContext context = default
    ) {
        var results = await dispatcher.SendAsync<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>(
            new(request.DefinitionName, request.DefinitionVersion), context.CancellationToken);
        return new() { Entities = results.ToList() };
    }
}
