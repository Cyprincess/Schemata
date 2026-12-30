#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Models;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Flow.Scheduling.Runtime;

internal sealed class FlowTimerRegistration<TJob>(IServiceProvider services) : IFlowRunTimerValidator
    where TJob : SchemataJob, new()
{
    public async ValueTask ValidateAsync(RunTimerRequest request, IUnitOfWork unitOfWork, CancellationToken ct) {
        if (request.ExecutionUid == Guid.Empty) {
            throw Stale(request.ProcessCanonicalName, request.Element);
        }

        var binding = await LoadAsync(services, request.Job, request.ScheduleVersion, request.ProcessCanonicalName,
            request.Element, unitOfWork, ct);
        var serializerOptions = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        if (binding.Token != request.Token || binding.Element != request.Element
         || binding.Definition != JsonSerializer.Serialize(request.Trigger, serializerOptions)) {
            throw Stale(request.ProcessCanonicalName, request.Element);
        }
    }

    internal static async ValueTask<FlowTimerBinding> LoadAsync(IServiceProvider services, string? name, Guid version,
        string process, string element, IUnitOfWork? unitOfWork, CancellationToken ct) {
        if (string.IsNullOrEmpty(name) || version == Guid.Empty) throw Stale(process, element);

        var jobs = services.GetRequiredService<IRepository<TJob>>();
        if (unitOfWork is not null) jobs.Join(unitOfWork);
        var row = await jobs.FirstOrDefaultAsync(query => query.Where(job => job.CanonicalName == name), ct,
            new QueryOptions(IgnoreCache: true));
        if (row is not { State: JobState.Active, Variables: { } variables } || row.ScheduleVersion != version
         || row.Subject != process
         || row.JobKey != services.GetRequiredService<IScheduledJobRegistry>().ResolveKey(typeof(FlowTimerJob<TJob>))) {
            throw Stale(process, element);
        }

        var binding = FlowTimerBinding.FromVariables(variables);
        if (binding.Process != process || row.Key != FlowTimerBinding.Slot(binding.Process, binding.Token, binding.Element)) {
            throw Stale(process, element);
        }
        return binding;
    }

    internal static FailedPreconditionException Stale(string process, string element) => new(
        FlowResources.FLOW_TIMER_STALE_FIRING,
        new Dictionary<string, string?> { ["name"] = process, ["element"] = element });
}

internal readonly record struct FlowTimerBinding(string Process, string Token, string Element, string Definition)
{
    private const string ProcessName = "processName";
    private const string TokenName = "tokenName";
    private const string ElementName = "elementName";
    private const string TimerDefinitionName = "timerDef";

    internal static string Slot(string process, string token, string element) =>
        $"flow-{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { process, token, element })))}";

    internal static FlowTimerBinding FromVariables(IReadOnlyDictionary<string, string?> variables) => new(
        Require(variables, ProcessName), Require(variables, TokenName), Require(variables, ElementName), Require(variables, TimerDefinitionName));

    internal static Dictionary<string, string?> ToVariables(string? process, string token, string element, TimerDefinition timer, JsonSerializerOptions serializerOptions) => new() {
        [ProcessName] = process,
        [TokenName] = token,
        [ElementName] = element,
        [TimerDefinitionName] = JsonSerializer.Serialize(timer, serializerOptions),
    };

    internal TimerDefinition ReadTimer(JsonSerializerOptions serializerOptions) => JsonSerializer.Deserialize<TimerDefinition>(Definition, serializerOptions)
        ?? throw Missing(TimerDefinitionName);

    private static string Require(IReadOnlyDictionary<string, string?> variables, string name) =>
        variables.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) ? value : throw Missing(name);

    private static FailedPreconditionException Missing(string name) => new(
        FlowResources.FLOW_TIMER_MISSING_VARIABLE, new Dictionary<string, string?> { ["variable"] = name });
}
