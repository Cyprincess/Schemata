using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Flow.Foundation;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Handlers;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Observers;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Flow.StateMachine;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Tests.Shared.DomainRequestFixture;
using PrimaryKeyAttribute = Schemata.Abstractions.Entities.PrimaryKeyAttribute;
using ThrowProcessSignalCommand = Schemata.Flow.Foundation.Commands.ThrowSignalRequest;
using ValidationException = Schemata.Abstractions.Exceptions.ValidationException;

namespace Schemata.Flow.Foundation.Integration.Tests;

public sealed class FlowRequestContractsShould
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Flow_Preserves_Custom_Process_Payloads_RunEvent_And_Public_Signal_Failure_Reason(
        bool otherFirst, bool includeOther
    ) {
        using var broker = new BrokerPair(serviceName: "flow-domain", autoForward: true);
        var setupToken   = CancellationToken.None;
        var observed     = new List<object?>();
        var failSignalWithSecret = false;
        string? deniedProcess = null;

        using var workerDb = new SqliteConnection("Data Source=:memory:");
        using var clientDb = new SqliteConnection("Data Source=:memory:");
        await workerDb.OpenAsync(setupToken);
        await clientDb.OpenAsync(setupToken);

        void ConfigureFlow(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.Configure<JsonSerializerOptions>(o => {
                o.PropertyNameCaseInsensitive = true;
                SchemataJson.ConfigureDefaults(o);
            });
            services.AddDbContextFactory<FlowDomainDbContext>(o => o
                .UseSqlite(isWorker ? workerDb : clientDb)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<FlowOrderSource, EfCoreRepository<FlowDomainDbContext, FlowOrderSource>>();
            services.AddRepository<CustomFlowProcess, EfCoreRepository<FlowDomainDbContext, CustomFlowProcess>>();
            services.AddRepository<SchemataProcessToken, EfCoreRepository<FlowDomainDbContext, SchemataProcessToken>>();
            services.AddRepository<SchemataProcessTransition, EfCoreRepository<FlowDomainDbContext, SchemataProcessTransition>>();
            services.AddRepository<SchemataProcessCompensation, EfCoreRepository<FlowDomainDbContext, SchemataProcessCompensation>>();
            services.AddRepository<SchemataProcessParticipant, EfCoreRepository<FlowDomainDbContext, SchemataProcessParticipant>>();
            services.AddRepository<SchemataProcessSource, EfCoreRepository<FlowDomainDbContext, SchemataProcessSource>>();
            services.AddScoped<IUnitOfWork<FlowDomainDbContext>, EfCoreUnitOfWork<FlowDomainDbContext>>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<FlowOrderSource>, AutoNameAdvisor<FlowOrderSource>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<FlowOrderSource>, AdviceAddCanonicalName<FlowOrderSource>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomFlowProcess>, AutoNameAdvisor<CustomFlowProcess>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomFlowProcess>, AdviceAddCanonicalName<CustomFlowProcess>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessToken>, AutoNameAdvisor<SchemataProcessToken>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessToken>, AdviceAddCanonicalName<SchemataProcessToken>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessTransition>, AutoNameAdvisor<SchemataProcessTransition>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessTransition>, AdviceAddCanonicalName<SchemataProcessTransition>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessSource>, AutoNameAdvisor<SchemataProcessSource>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataProcessSource>, AdviceAddCanonicalName<SchemataProcessSource>>());
            if (isWorker) {
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomFlowProcess>, StampCustomFlowProcessAdvisor>());
            }

            if (isWorker) {
                services.AddSingleton(observed);
                services.AddSingleton(new FlowSignalFailureSwitch(() => failSignalWithSecret, name => name == deniedProcess));
            }
            services.AddSingleton<IFlowCatchHandler, NoOpFlowCatchHandler>();
            services.AddSchemataFlow<
                CustomFlowProcess,
                SchemataProcessToken,
                SchemataProcessTransition,
                SchemataProcessCompensation,
                SchemataProcessParticipant,
                SchemataProcessSource>();
            services.TryAddKeyedSingleton<
                IFlowRuntime<CustomFlowProcess, SchemataProcessToken, SchemataProcessTransition>,
                StateMachineEngine<CustomFlowProcess, SchemataProcessToken, SchemataProcessTransition>>(FlowConstants.Engines.StateMachine);
            services.TryAddKeyedSingleton<IFlowRuntime>(FlowConstants.Engines.StateMachine,
                (sp, _) => sp.GetRequiredKeyedService<IFlowRuntime<CustomFlowProcess, SchemataProcessToken, SchemataProcessTransition>>(FlowConstants.Engines.StateMachine));
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IFlowEngineValidator, StateMachineFlowEngineValidator>());
            services.Configure<SchemataFlowOptions>(o => {
                var probe = new ProcessConfiguration { Name = PayloadProbeProcess.ProcessName, DefinitionType = typeof(PayloadProbeProcess) };
                var other = new ProcessConfiguration { Name = OtherPayloadProbeProcess.ProcessName, DefinitionType = typeof(OtherPayloadProbeProcess) };
                if (isWorker && includeOther && otherFirst) o.Configurations.Add(other);
                o.Configurations.Add(probe);
                if (isWorker && includeOther && !otherFirst) o.Configurations.Add(other);
                if (isWorker) {
                    o.Configurations.Add(new() { Name = "versioned-trigger", Version = "1", DefinitionType = typeof(TriggerVersionOne) });
                    o.Configurations.Add(new() { Name = "versioned-trigger", Version = "2", DefinitionType = typeof(TriggerVersionTwo) });
                }
                o.SignalBroadcastConcurrency = 1;
            });

            if (isWorker) {
                broker.ConfigureWorker(services);
            } else {
                broker.ConfigureClient(services);
            }
        }

        var clientServices = new ServiceCollection();
        ConfigureFlow(clientServices, isWorker: false);
        var workerServices = new ServiceCollection();
        ConfigureFlow(workerServices, isWorker: true);

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<FlowDomainDbContext>().Database.EnsureCreatedAsync(setupToken);
        }

        await broker.RunDomainWorkerAsync(workerRoot, setupToken, async ct => {
            // Internal commands are NOT public contracts.
            var contracts = workerRoot.GetRequiredService<RequestContracts>();
            Assert.Throws<InvalidOperationException>(() => contracts.Require(typeof(DeliverMatchedCatchRequest), typeof(SignalDeliveryResult)));
            Assert.Throws<InvalidOperationException>(() => contracts.Require(typeof(RunTimerRequest), typeof(ProcessSnapshot)));
            Assert.Throws<InvalidOperationException>(() => contracts.Require(typeof(DeliverSignalRequest), typeof(SignalDeliveryResult)));

            await using var scope = clientRoot.CreateAsyncScope();
            var runner     = scope.ServiceProvider.GetRequiredService<IFlowRunner<CustomFlowProcess, SchemataProcessToken>>();
            var concrete   = scope.ServiceProvider.GetRequiredService<FlowRunner<CustomFlowProcess, SchemataProcessToken>>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var alice      = Caller("alice");

            // ListProcessDefinitionsQuery round-trips cleanly.
            var defs = await dispatcher.SendAsync<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>(new(), ct);
            Assert.Contains(defs, d => d.CanonicalName == $"definitions/{PayloadProbeProcess.ProcessName}/versions/1");

            // Start custom process with bound source snapshot (reconstructs SourceType via IProcessRegistry key, no CLR names!).
            FlowOrderSource seededOrder;
            await using (var seedScope = workerRoot.CreateAsyncScope()) {
                var orders = seedScope.ServiceProvider.GetRequiredService<IRepository<FlowOrderSource>>();
                seededOrder = new FlowOrderSource { Name = "ord-1", Title = "RemoteOrder" };
                await orders.AddAsync(seededOrder, ct);
                await orders.CommitAsync(ct);
            }
            var startedWithSource = await runner.StartAsync(PayloadProbeProcess.ProcessName, seededOrder, ct: ct);
            Assert.IsType<CustomFlowProcess>(startedWithSource);
            Assert.Equal("stamped-by-worker", startedWithSource.CustomTag);
            await runner.TerminateAsync(startedWithSource, alice, ct);

            // Start custom process: return type, extension field, and canonical name match storage.
            async Task<(CustomFlowProcess Process, string TokenName)> StartWaitingAsync(string definition = PayloadProbeProcess.ProcessName) {
                var started = await runner.StartAsync(definition, ct: ct);
                var snap    = await runner.CompleteAsync(started, null, alice, ct);
                return (started, snap.Tokens.Single().CanonicalName!);
            }

            var (p1, _) = await StartWaitingAsync();
            Assert.IsType<CustomFlowProcess>(p1);
            Assert.Equal("stamped-by-worker", p1.CustomTag);
            Assert.False(string.IsNullOrWhiteSpace(p1.CanonicalName));

            // 1. Correlate with null, literal string (JSON-looking!), raw JSON, and registered typed object.
            await runner.CorrelateAsync(p1, nameof(PayloadProbeProcess.CheckMsg), (string?)null, null, alice, ct);
            Assert.Null(observed[^1]);

            var (p2, _) = await StartWaitingAsync();
            await runner.CorrelateAsync(p2, nameof(PayloadProbeProcess.LiteralMessage), (object)"""{"count":3}""", null, alice, ct);
            Assert.Equal("""{"count":3}""", Assert.IsType<string>(observed[^1]));

            var (p3, _) = await StartWaitingAsync();
            await runner.CorrelateAsync(p3, nameof(PayloadProbeProcess.CheckMsg), """{"count":3}""", null, alice, ct);
            Assert.Equal(3, Assert.IsType<CountPayload>(observed[^1]).Count);

            var (p4, _) = await StartWaitingAsync();
            var obsBefore = observed.Count;
            var sentBefore = broker.Requests.Count;
            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                runner.CorrelateAsync(p4, nameof(PayloadProbeProcess.CheckMsg), new OtherCountPayload(9), null, alice, ct).AsTask());
            Assert.Equal(obsBefore, observed.Count);
            Assert.Equal(sentBefore + 1, broker.Requests.Count);

            await runner.CorrelateAsync(p4, nameof(PayloadProbeProcess.CheckMsg), new CountPayload(42), null, alice, ct);
            Assert.Equal(42, Assert.IsType<CountPayload>(observed[^1]).Count);

            if (includeOther) {
                var (otherProcess, _) = await StartWaitingAsync(OtherPayloadProbeProcess.ProcessName);
                await runner.CorrelateAsync(otherProcess, nameof(OtherPayloadProbeProcess.CheckMsg), new OtherCountPayload(19), null, alice, ct);
                Assert.Equal(19, Assert.IsType<OtherCountPayload>(observed[^1]).Count);
            }

            // 2. Signal with null, literal string, raw JSON, registered typed value, and public-only failure reason.
            var (s1, _) = await StartWaitingAsync();
            await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.PingSig), (string?)null, null, alice, ct);
            Assert.Null(observed[^1]);

            var (s2, _) = await StartWaitingAsync();
            await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.LiteralSignal), (object)"""{"count":3}""", null, alice, ct);
            Assert.Equal("""{"count":3}""", Assert.IsType<string>(observed[^1]));

            var (s3, _) = await StartWaitingAsync();
            await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.PingSig), """{"count":3}""", null, alice, ct);
            Assert.Equal(3, Assert.IsType<CountPayload>(observed[^1]).Count);

            var (s4, _) = await StartWaitingAsync();
            await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.PingSig), new CountPayload(11), null, alice, ct);
            Assert.Equal(11, Assert.IsType<CountPayload>(observed[^1]).Count);

            var (s5, _) = await StartWaitingAsync();
            failSignalWithSecret = true;
            var failedResults = await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.PingSig), new CountPayload(1), null, alice, ct);
            failSignalWithSecret = false;
            var failedItem = Assert.Single(failedResults, r => r.ProcessCanonicalName == s5.CanonicalName);
            Assert.Equal(SignalDeliveryStatus.Failed, failedItem.Status);
            Assert.NotNull(failedItem.Error);
            Assert.DoesNotContain("top-secret-flow-error", failedItem.Error!.Message, StringComparison.Ordinal);

            var (successfulSignal, _) = await StartWaitingAsync();
            deniedProcess = s5.CanonicalName;
            var mixed = await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.PingSig), new CountPayload(2), null, alice, ct);
            var denied = Assert.Single(mixed, result => result.ProcessCanonicalName == s5.CanonicalName);
            Assert.Equal(SignalDeliveryStatus.Failed, denied.Status);
            Assert.Equal(PayloadProbeProcess.ProcessName, denied.DefinitionName);
            Assert.Equal("1", denied.DefinitionVersion);
            var error = Assert.IsType<PermissionDeniedException>(denied.Error);
            var info = Assert.Single(error.Details!.OfType<ErrorInfoDetail>());
            Assert.Equal("workflow", info.Domain);
            Assert.Equal("DELIVERY_DENIED", info.Reason);
            Assert.Equal("1", info.Metadata!["version"]);
            var delivered = Assert.Single(mixed, result => result.ProcessCanonicalName == successfulSignal.CanonicalName);
            Assert.Equal(SignalDeliveryStatus.Delivered, delivered.Status);
            Assert.Null(delivered.Error);
            await runner.TerminateAsync(s5, alice, ct);

            var (nullableMessage, _) = await StartWaitingAsync();
            var (nullableSignal, nullableSignalToken) = await StartWaitingAsync();
            var beforeNullable = observed.Count;
            var beforeInvalid = broker.Requests.Count;
            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                runner.CorrelateAsync(nullableMessage, nameof(PayloadProbeProcess.NullableMessage), 17L, null, alice, ct).AsTask());
            var invalidSignal = Assert.Single(
                await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.NullableSignal), 17L, nullableSignalToken, alice, ct),
                item => item.ProcessCanonicalName == nullableSignal.CanonicalName);
            Assert.Equal(SignalDeliveryStatus.Failed, invalidSignal.Status);
            Assert.IsType<InvalidArgumentException>(invalidSignal.Error);
            Assert.Equal(beforeInvalid + 2, broker.Requests.Count);
            Assert.Equal(beforeNullable, observed.Count);

            int? value = 17;
            var correlated = await runner.CorrelateAsync(nullableMessage, nameof(PayloadProbeProcess.NullableMessage), value, null, alice, ct);
            Assert.Equal("Completed", correlated.Process.State);
            var signaled = Assert.Single(
                await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.NullableSignal), value, nullableSignalToken, alice, ct),
                item => item.ProcessCanonicalName == nullableSignal.CanonicalName);
            Assert.Equal(SignalDeliveryStatus.Delivered, signaled.Status);
            Assert.Null(signaled.Error);
            Assert.Collection(observed.Skip(beforeNullable),
                payload => Assert.Equal(17, Assert.IsType<int>(payload)),
                payload => Assert.Equal(17, Assert.IsType<int>(payload)));

            var (absentMessage, _) = await StartWaitingAsync();
            var (absentSignal, absentSignalToken) = await StartWaitingAsync();
            var beforeAbsent = observed.Count;
            value = null;
            var correlatedAbsent = await runner.CorrelateAsync(absentMessage, nameof(PayloadProbeProcess.NullableMessage), value, null, alice, ct);
            Assert.Equal("Completed", correlatedAbsent.Process.State);
            var signaledAbsent = Assert.Single(
                await runner.ThrowSignalAsync(nameof(PayloadProbeProcess.NullableSignal), value, absentSignalToken, alice, ct),
                item => item.ProcessCanonicalName == absentSignal.CanonicalName);
            Assert.Equal(SignalDeliveryStatus.Delivered, signaledAbsent.Status);
            Assert.Null(signaledAbsent.Error);
            Assert.Collection(observed.Skip(beforeAbsent), Assert.Null, Assert.Null);

            var signalContract = contracts.Require(
                typeof(ResourceMethodRequest<CustomFlowProcess, ThrowProcessSignalCommand, IReadOnlyList<SignalDeliveryResult>>),
                typeof(IReadOnlyList<SignalDeliveryResult>));
            using var damagedDetail = JsonDocument.Parse("""
                [{"process_canonical_name":"processes/one","status":"failed","definition_name":"payload-probe","definition_version":"1","failure":[]},
                 {"process_canonical_name":"processes/two","status":"delivered","definition_name":"payload-probe","definition_version":"1","failure":null}]
                """);
            var partial = Assert.IsAssignableFrom<IReadOnlyList<SignalDeliveryResult>>(
                signalContract.DecodeResponse(damagedDetail.RootElement, scope.ServiceProvider));
            Assert.Collection(partial,
                item => {
                    Assert.Equal("processes/one", item.ProcessCanonicalName);
                    Assert.Equal("1", item.DefinitionVersion);
                    Assert.Equal(500, Assert.IsType<SchemataException>(item.Error).Code);
                },
                item => {
                    Assert.Equal("processes/two", item.ProcessCanonicalName);
                    Assert.Equal(SignalDeliveryStatus.Delivered, item.Status);
                    Assert.Null(item.Error);
                });

            // 3. RunEvent with null, plain string (NOT FlowPayload.Typed!), registered typed object, and unknown event rejection.
            var def = clientRoot.GetRequiredService<IProcessRegistry>().GetRegistration(PayloadProbeProcess.ProcessName, "1")!.Definition;
            var msgTrigger = def.Messages.Single(m => m.Name == nameof(PayloadProbeProcess.CheckMsg));

            var (re1, re1Tok) = await StartWaitingAsync();
            var beforeNullEvent = observed.Count;
            var nullEvent = await concrete.RunEventAsync(re1.CanonicalName!, re1Tok, msgTrigger, null, ct);
            Assert.Equal("Completed", nullEvent.Process.State);
            Assert.Null(Assert.Single(observed.Skip(beforeNullEvent)));

            var (re2, re2Tok) = await StartWaitingAsync();
            var literalTrigger = def.Messages.Single(m => m.Name == nameof(PayloadProbeProcess.LiteralMessage));
            var beforeLiteralEvent = observed.Count;
            var literalEvent = await concrete.RunEventAsync(re2.CanonicalName!, re2Tok, literalTrigger, """{"count":3}""", ct);
            Assert.Equal("Completed", literalEvent.Process.State);
            Assert.Equal("""{"count":3}""", Assert.IsType<string>(Assert.Single(observed.Skip(beforeLiteralEvent))));

            var (re3, re3Tok) = await StartWaitingAsync();
            var beforeTypedEvent = observed.Count;
            var typedEvent = await concrete.RunEventAsync(re3.CanonicalName!, re3Tok, msgTrigger, new CountPayload(42), ct);
            Assert.Equal("Completed", typedEvent.Process.State);
            Assert.Equal(42, Assert.IsType<CountPayload>(Assert.Single(observed.Skip(beforeTypedEvent))).Count);

            var (addressed, addressedToken) = await StartWaitingAsync();
            var nullableTrigger = def.Messages.Single(m => m.Name == nameof(PayloadProbeProcess.NullableMessage));
            var addressedResult = await concrete.RunEventAsync(addressed.CanonicalName!, addressedToken, nullableTrigger, (int?)31, ct);
            Assert.Equal("Completed", addressedResult.Process.State);
            Assert.Equal(31, Assert.IsType<int>(observed[^1]));

            var (pending, pendingToken) = await StartWaitingAsync();
            var obsBeforeBadRun = observed.Count;
            var published = broker.Requests.Count;
            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                concrete.RunEventAsync(pending.CanonicalName!, pendingToken, new Message { Name = "UnknownMsg" }, null, ct).AsTask());
            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                concrete.RunEventAsync(pending.CanonicalName!, pendingToken, msgTrigger, new UnregisteredPayload("bad"), ct).AsTask());
            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                concrete.RunEventAsync(pending.CanonicalName!, pendingToken, new Message<OtherCountPayload> { Name = msgTrigger.Name }, null, ct).AsTask());
            Assert.Equal(published + 3, broker.Requests.Count);
            Assert.Equal(obsBeforeBadRun, observed.Count);

            var refused = await Assert.ThrowsAsync<FlowTriggerConditionNotMetException>(() =>
                concrete.RunEventAsync(pending.CanonicalName!, pendingToken, msgTrigger, new CountPayload(0), ct).AsTask());
            Assert.Equal(nameof(PayloadProbeProcess.CheckMsg),
                Assert.Single(refused.Details!.OfType<ErrorInfoDetail>()).Metadata!["trigger"]);
            Assert.Equal(published + 4, broker.Requests.Count);
            Assert.Equal(obsBeforeBadRun, observed.Count);

            var resumed = await concrete.RunEventAsync(pending.CanonicalName!, pendingToken, msgTrigger, new CountPayload(7), ct);
            Assert.Equal("Completed", resumed.Process.State);
            Assert.Single(resumed.Transitions);
            Assert.Equal(obsBeforeBadRun + 1, observed.Count);
            Assert.Equal(7, Assert.IsType<CountPayload>(observed[^1]).Count);

            foreach (var (wrong, right) in new (IEventDefinition, IEventDefinition)[] {
                         (new EscalationDefinition { Name = "escalate", EscalationCode = "first" },
                          new EscalationDefinition { Name = "escalate", EscalationCode = "second" }),
                         (new TimerDefinition { Name = "wake", TimerType = TimerType.Duration, TimeExpression = "PT1H" },
                          new TimerDefinition { Name = "wake", TimerType = TimerType.Duration, TimeExpression = "PT2H" }),
                     }) {
                var firstVersion = await runner.StartAsync("versioned-trigger", options: new() { DefinitionVersion = "1" }, ct: ct);
                var secondVersion = await runner.StartAsync("versioned-trigger", options: new() { DefinitionVersion = "2" }, ct: ct);
                await using var read = workerRoot.CreateAsyncScope();
                var database = read.ServiceProvider.GetRequiredService<FlowDomainDbContext>();
                var token = await database.Tokens.AsNoTracking().SingleAsync(row => row.Process == secondVersion.CanonicalName, ct);
                await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                    concrete.RunEventAsync(secondVersion.CanonicalName!, token.CanonicalName, wrong, null, ct).AsTask());
                Assert.Equal("Active", (await database.Tokens.AsNoTracking().SingleAsync(row => row.Uid == token.Uid, ct)).State);

                var completed = await concrete.RunEventAsync(secondVersion.CanonicalName!, token.CanonicalName, right, null, ct);
                Assert.Equal("Completed", completed.Process.State);
                var unchanged = await database.Tokens.AsNoTracking().SingleAsync(row => row.Process == firstVersion.CanonicalName, ct);
                Assert.Equal("Active", unchanged.State);
            }
        });
    }

    public sealed record CountPayload(int Count);
    public sealed record OtherCountPayload(int Count);
    public sealed record UnregisteredPayload(string Text);

    [Table("CustomFlowProcesses")]
    [CanonicalName("processes/{process}")]
    [PrimaryKey(nameof(Uid))]
    public sealed class CustomFlowProcess : SchemataProcess
    {
        public string? CustomTag { get; set; }
    }

    private sealed class StampCustomFlowProcessAdvisor : IRepositoryAddAdvisor<CustomFlowProcess>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                  ctx,
            IRepository<CustomFlowProcess> repo,
            CustomFlowProcess              entity,
            MutationOptions                options,
            CancellationToken              ct = default
        ) {
            entity.CustomTag = "stamped-by-worker";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class FlowSignalFailureSwitch(Func<bool> secret, Func<string?, bool> denied)
    {
        public void Check(string? process) {
            if (secret()) throw new InvalidOperationException("top-secret-flow-error");
            if (denied(process)) {
                throw new PermissionDeniedException {
                    Details = [new ErrorInfoDetail { Domain = "workflow", Reason = "DELIVERY_DENIED", Metadata = new() { ["version"] = "1" } }],
                };
            }
        }
    }

    private sealed class NoOpFlowCatchHandler : IFlowCatchHandler
    {
        public bool Handles(FlowCatchKind kind) => true;

        public ValueTask ArmAsync(FlowTransitionContext context, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    [Table("FlowOrderSources")]
    [CanonicalName("flowOrders/{flow_order}")]
    [PrimaryKey(nameof(Uid))]
    public sealed class FlowOrderSource : IIdentifier, ICanonicalName, IConcurrency
    {
        public Guid    Uid           { get; set; }
        public string? Name          { get; set; }
        public string? CanonicalName { get; set; }
        public string? Title         { get; set; }
        public Guid    Timestamp     { get; set; }
    }

    private sealed class PayloadProbeProcess : ProcessDefinition
    {
        public const string ProcessName = "payload-probe";

        public NoneTask   Waiting { get; set; } = null!;
        public EndEvent   Done    { get; set; } = null!;

        public Message<CountPayload> CheckMsg        { get; set; } = null!;
        public Signal<CountPayload>  PingSig         { get; set; } = null!;
        public Message<int?>         NullableMessage { get; set; } = null!;
        public Signal<int?>          NullableSignal  { get; set; } = null!;
        public Message<string>       LiteralMessage  { get; set; } = null!;
        public Signal<string>        LiteralSignal   { get; set; } = null!;

        public PayloadProbeProcess() {
            Name = ProcessName;
            BindSource<FlowOrderSource>();
            this.Start().Go(Waiting);
            var observe = new ProcedureTask { Name = "observe-message", Body = ObservePayload };
            Elements.Add(observe);
            Flows.Add(new() { Source = observe, Target = Done });
            this.During(Waiting).Await(
                this.On(CheckMsg).Decide(new Branch(observe, new LambdaConditionExpression {
                    Lambda = ctx => new(ctx.Payload is not CountPayload { Count: 0 }),
                })),
                this.On(PingSig)
                    .OnEnter((ctx, _) => {
                        ctx.GetRequiredService<FlowSignalFailureSwitch>().Check(ctx.Process.CanonicalName);

                        ctx.GetRequiredService<List<object?>>().Add(ctx.Payload);
                        return ValueTask.CompletedTask;
                    })
                    .Go(Done),
                this.On(NullableMessage).OnEnter(ObservePayload).Go(Done),
                this.On(NullableSignal).OnEnter(ObservePayload).Go(Done),
                this.On(LiteralMessage).OnEnter(ObservePayload).Go(Done),
                this.On(LiteralSignal).OnEnter(ObservePayload).Go(Done));
        }

        private static ValueTask ObservePayload(FlowTaskContext context, CancellationToken ct) {
            context.GetRequiredService<List<object?>>().Add(context.Payload);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class OtherPayloadProbeProcess : ProcessDefinition
    {
        public const string ProcessName = "aaa-other";

        public NoneTask Waiting { get; set; } = null!;
        public EndEvent Done { get; set; } = null!;
        public Message<OtherCountPayload> CheckMsg { get; set; } = null!;

        public OtherPayloadProbeProcess() {
            Name = ProcessName;
            this.Start().Go(Waiting);
            this.During(Waiting).Await(this.On(CheckMsg).OnEnter((ctx, _) => {
                ctx.GetRequiredService<List<object?>>().Add(ctx.Payload);
                return ValueTask.CompletedTask;
            }).Go(Done));
        }
    }

    private sealed class TriggerVersionOne() : VersionedTriggerProcess("first", "PT1H");
    private sealed class TriggerVersionTwo() : VersionedTriggerProcess("second", "PT2H");

    private abstract class VersionedTriggerProcess : ProcessDefinition
    {
        protected VersionedTriggerProcess(string code, string duration) {
            Name = "versioned-trigger";
            var start = new FlowEvent { Name = "start", Position = EventPosition.Start };
            var wait = new NoneTask { Name = "waiting" };
            var done = new EndEvent { Name = "done" };
            var escalation = new EscalationDefinition { Name = "escalate", EscalationCode = code };
            var timer = new TimerDefinition { Name = "wake", TimerType = TimerType.Duration, TimeExpression = duration };
            var escalated = new FlowEvent {
                Name = "escalated", Position = EventPosition.Boundary, AttachedTo = wait, Interrupting = true, Definition = escalation,
            };
            var timed = new FlowEvent {
                Name = "timed", Position = EventPosition.Boundary, AttachedTo = wait, Interrupting = true, Definition = timer,
            };
            Escalations.Add(escalation);
            Elements.AddRange([start, wait, done, escalated, timed]);
            Flows.Add(new() { Source = start, Target = wait });
            Flows.Add(new() { Source = wait, Target = done });
            Flows.Add(new() { Source = escalated, Target = done });
            Flows.Add(new() { Source = timed, Target = done });
        }
    }

    private sealed class FlowDomainDbContext(DbContextOptions<FlowDomainDbContext> options) : DbContext(options)
    {
        public DbSet<FlowOrderSource>             Orders        => Set<FlowOrderSource>();
        public DbSet<CustomFlowProcess>           Processes     => Set<CustomFlowProcess>();
        public DbSet<SchemataProcessToken>        Tokens        => Set<SchemataProcessToken>();
        public DbSet<SchemataProcessTransition>   Transitions   => Set<SchemataProcessTransition>();
        public DbSet<SchemataProcessCompensation> Compensations => Set<SchemataProcessCompensation>();
        public DbSet<SchemataProcessParticipant>  Participants  => Set<SchemataProcessParticipant>();
        public DbSet<SchemataProcessSource>       Sources       => Set<SchemataProcessSource>();
    }
}
