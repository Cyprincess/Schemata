using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine.Extensions;

namespace Schemata.Tests.FlowTransport;

internal static class FlowTransportDefinitions
{
    internal const string CatchDefinition = "transport-catch";

    internal const string CatalogueDefinition = "labelled-catalogue";

    internal static ValueTask RegisterCatalogueAsync(IServiceProvider services) =>
        services.GetRequiredService<IProcessRegistry>().RegisterAsync<CatalogueProcess>(FlowConstants.Engines.Bpmn, configuration => {
            configuration.Name = CatalogueDefinition;
            configuration.Version = "2";
        });

    internal static async Task<IReadOnlyList<ProcessDefinitionInfo>> QueryCatalogueAsync(IServiceProvider services, CancellationToken ct) {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                          .SendAsync<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>(new(), ct);
    }

    internal sealed class CatalogueAdvisor : IRequestPipelineAdvisor<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public int Order => 0;

        public async Task<IReadOnlyList<ProcessDefinitionInfo>> AdviseAsync(
            AdviceContext context, ListProcessDefinitionsQuery request,
            RequestHandlerContinuation<IReadOnlyList<ProcessDefinitionInfo>> next, CancellationToken ct = default
        ) {
            Interlocked.Increment(ref _count);
            var result = await next(ct);
            foreach (var row in result) row.DisplayName = $"Reviewed: {row.DisplayName}";
            return result;
        }
    }

    [DisplayName("Order review")]
    [Description("Review the order.")]
    [Localized("fr", "Révision", "Examiner la commande.")]
    public sealed class CatalogueProcess : ProcessDefinition
    {
        public CatalogueProcess() {
            var start = new StartEvent { Name = "Begin", DisplayName = "Begin review",
                Description = "Start processing", DisplayNames = new() { ["fr"] = "Début" }, Descriptions = new() { ["fr"] = "Commencer la révision." } };
            var review = new UserTask { Name = "Review", DisplayName = "Review", Description = "Review the data.",
                DisplayNames = new() { ["fr"] = "Contrôle" }, Descriptions = new() { ["fr"] = "Contrôler les données." },
                LoopCharacteristics = new StandardLoopCharacteristics() };
            var approval = new Message { Name = "Approval", DisplayName = "Approval", Description = "Review approval.",
                DisplayNames = new() { ["fr"] = "Accord" }, Descriptions = new() { ["fr"] = "Accorder la révision." } };
            var gateway = new EventBasedGateway { Name = "AwaitReview" };
            var caught = new FlowEvent { Name = "CatchApproval", Position = EventPosition.IntermediateCatch, Definition = approval,
                DisplayNames = new() { ["fr"] = "Attente" } };
            var boundary = new FlowEvent { Name = "ReviewApproved", Position = EventPosition.Boundary,
                Definition = approval, AttachedTo = review, Interrupting = false };
            var scopeStart = new StartEvent { Name = "BeginArchive", Definition = approval };
            var archive = new NoneTask { Name = "Archive" };
            var scopeEnd = new EndEvent { Name = "EndArchive" };
            var archival = new EventSubProcess {
                Name = "Archival", TriggeredByEvent = true,
                Children = { scopeStart, archive, scopeEnd },
                ChildFlows = { new() { Source = scopeStart, Target = archive }, new() { Source = archive, Target = scopeEnd } },
            };
            var done = new EndEvent { Name = "Done", IsTerminate = true };

            Elements.AddRange([start, review, gateway, caught, boundary, archival, done]);
            Flows.AddRange([
                new() { Source = start, Target = review, Condition = new LambdaConditionExpression { Lambda = _ => new(true) },
                    DisplayName = "Open review", Description = "Move into review.",
                    DisplayNames = new() { ["fr"] = "Ouvrir" }, Descriptions = new() { ["fr"] = "Passer au contrôle." } },
                new() { Source = review, Target = gateway, IsDefault = true },
                new() { Source = gateway, Target = caught },
                new() { Source = caught, Target = archival },
                new() { Source = boundary, Target = done },
                new() { Source = archival, Target = done },
            ]);
            Messages.Add(approval);
        }
    }

    internal static void ConfigureCatch(IServiceCollection services, ConcurrentQueue<CatchObservation> observed) {
        services.AddSingleton(observed);
        services.RemoveAll<IFlowEffectRecorder>();
        services.AddSingleton<IFlowCatchHandler, AllowAllCatchesHandler>();
    }

    internal static async Task RegisterCatchAsync(FlowWebAppFactory factory, System.Threading.CancellationToken ct) {
        await Register(factory.Services);
        if (factory.IsRemote) await Register(factory.ExecutionServices);

        async Task Register(IServiceProvider services) {
            var registry = services.GetRequiredService<IProcessRegistry>();
            await registry.RegisterAsync<CatchPayloadProcess>(configure: c => {
                c.Name = CatchDefinition;
                c.Version = "one";
            }, ct: ct);
            await registry.RegisterAsync<CatchPayloadProcess>(configure: c => {
                c.Name = CatchDefinition;
                c.Version = "two";
                c.IsLatest = true;
            }, ct: ct);
        }
    }

    internal static async Task<string> Register(IServiceProvider services) {
        var name = "filter-" + Guid.NewGuid().ToString("n");
        var registry = services.GetRequiredService<IProcessRegistry>();
        foreach (var definition in new[] { name, name + "-other" })
            foreach (var version in new[] { "one", "two" })
                await registry.RegisterAsync<OriginalFlow>(configure: configuration => {
                    configuration.Name = definition; configuration.Version = version;
                });
        using var scope = services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        database.Processes.Add(new() { Uid = Guid.NewGuid(), Name = name, CanonicalName = $"processes/{name}",
            DefinitionName = name, DefinitionVersion = "two", State = "Running" });
        await database.SaveChangesAsync();
        return name;
    }

    public sealed record CatchCountPayload(int Count);

    internal sealed record CatchObservation(string Process, string Trigger, object? Payload);

    private sealed class AllowAllCatchesHandler : IFlowCatchHandler
    {
        public bool Handles(FlowCatchKind kind) => true;
        public ValueTask ArmAsync(FlowTransitionContext context, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    public sealed class CatchPayloadProcess : ProcessDefinition
    {
        public NoneTask Waiting { get; set; } = null!;
        public EndEvent Done    { get; set; } = null!;

        public Message<CatchCountPayload> AcceptMsg { get; set; } = null!;
        public Signal<CatchCountPayload>  AcceptSig { get; set; } = null!;

        public CatchPayloadProcess() {
            this.Start().Go(Waiting);
            this.During(Waiting).Await(
                this.On(AcceptMsg)
                    .OnEnter((ctx, _) => {
                        ctx.GetRequiredService<ConcurrentQueue<CatchObservation>>()
                           .Enqueue(new(ctx.Process.CanonicalName!, nameof(AcceptMsg), ctx.Payload));
                        return ValueTask.CompletedTask;
                    })
                    .Go(Done),
                this.On(AcceptSig)
                    .OnEnter((ctx, _) => {
                        ctx.GetRequiredService<ConcurrentQueue<CatchObservation>>()
                           .Enqueue(new(ctx.Process.CanonicalName!, nameof(AcceptSig), ctx.Payload));
                        return ValueTask.CompletedTask;
                    })
                    .Go(Done));
        }
    }
}
