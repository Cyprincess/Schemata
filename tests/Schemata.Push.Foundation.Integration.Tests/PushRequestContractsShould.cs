using Microsoft.AspNetCore.Builder;
using Moq;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Core;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Security.Skeleton;
using Schemata.Tests.Shared;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Tests.Shared.DomainRequestFixture;
using PrimaryKeyAttribute = Schemata.Abstractions.Entities.PrimaryKeyAttribute;
using ValidationException = Schemata.Abstractions.Exceptions.ValidationException;

namespace Schemata.Push.Foundation.Integration.Tests;

public sealed class PushRequestContractsShould
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Push_Preserves_Send_Control_NotSent_Custom_Subscriptions_And_Single_Rpc_Control(
        bool clientTransportFirst, bool workerTransportFirst
    ) {
        using var broker = new BrokerPair(serviceName: "push-domain", autoForward: true);
        var setupToken   = CancellationToken.None;
        var vetoAdd      = false;
        byte[]? observedBytes = null;
        var clock = new ControllableTime(BaseTime);
        var submissions = new Dictionary<string, SendPushRequest>(StringComparer.Ordinal);
        var vetoRemove = false;

        using var workerDb = new SqliteConnection("Data Source=:memory:");
        using var clientDb = new SqliteConnection("Data Source=:memory:");
        await workerDb.OpenAsync(setupToken);
        await clientDb.OpenAsync(setupToken);

        void ConfigurePush(IServiceCollection services, bool isWorker) {
            services.AddLogging();
            services.AddDbContextFactory<PushDomainDbContext>(o => o
                .UseSqlite(isWorker ? workerDb : clientDb)
                .ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<CustomPushSubscription, EfCoreRepository<PushDomainDbContext, CustomPushSubscription>>();
            services.AddScoped<IUnitOfWork<PushDomainDbContext>, EfCoreUnitOfWork<PushDomainDbContext>>();
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomPushSubscription>, AutoNameAdvisor<CustomPushSubscription>>());
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomPushSubscription>, AdviceAddCanonicalName<CustomPushSubscription>>());

            services.AddSingleton<TimeProvider>(clock);
            ConfigurePushControl(services);
            PushTestResources.AddResourceTypeResolver(services, typeof(CustomPushSubscription));
            if (isWorker) {
                var validator = new Mock<IPushRegistrationValidator>(MockBehavior.Strict);
                validator.Setup(value => value.Validate(It.IsAny<string>(), It.IsAny<PushBindingMaterial>(),
                    It.IsAny<IReadOnlyDictionary<string, string?>?>()));
                services.AddKeyedSingleton("testpush", validator.Object);
                services.AddScoped<IRepositoryAddAdvisor<CustomPushSubscription>>(_ =>
                    new ToggleVetoAdvisor<CustomPushSubscription>(() => vetoAdd));
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<CustomPushSubscription>, StampCustomSubAdvisor>());
                services.AddKeyedSingleton<IPushTransport>("testpush", new RecordingPushTransport(bytes => observedBytes = bytes));
                services.AddKeyedScoped<IPushTargetResolver>(("testpush", "probe"), (_, _) => new ProbeTargetResolver("testpush"));
                services.AddKeyedScoped<IPushTargetResolver>(("otherpush", "probe"), (_, _) => new ProbeTargetResolver("otherpush"));
                services.AddKeyedSingleton<IPushSubscriptionControlPolicy, AllowAllSubControlPolicy>("testpush");
                services.AddKeyedSingleton<IPushControlPolicy>("testpush", new ObserveSendControlPolicy(request => submissions["testpush"] = request));
                services.AddKeyedSingleton<IPushTransport>("otherpush", new UnknownPushTransport());
                services.AddKeyedSingleton<IPushControlPolicy>("otherpush", new ObserveSendControlPolicy(request => submissions["otherpush"] = request));
                services.AddScoped<IRepositoryRemoveAdvisor<CustomPushSubscription>>(_ => new VetoSubscriptionDelete(() => vetoRemove));
            }
        }

        var clientServices = new ServiceCollection();
        Configure(broker, clientServices, false, clientTransportFirst, services => ConfigurePush(services, false));
        var workerServices = new ServiceCollection();
        Configure(broker, workerServices, true, workerTransportFirst, services => ConfigurePush(services, true));

        await using var clientRoot = clientServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var workerRoot = workerServices.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var init = workerRoot.CreateAsyncScope()) {
            await init.ServiceProvider.GetRequiredService<PushDomainDbContext>().Database.EnsureCreatedAsync(setupToken);
        }

        await broker.RunDomainWorkerAsync(workerRoot, setupToken, async ct => {
            await using var scope = clientRoot.CreateAsyncScope();
            var subs       = scope.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var push       = scope.ServiceProvider.GetRequiredService<IPushService>();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var alice      = Caller("users/alice", PushPolicies.Create, PushPolicies.List, PushPolicies.Delete, PushPolicies.Send);

            var registration = new PushSubscriptionRegistration(new("https://push.example.test/recipient"));
            var controlRegistration = new PushSubscriptionRegistration(new("https://push.example.test/control"));
            var beforeDeniedCreate = broker.Requests.Count;
            await Assert.ThrowsAsync<PermissionDeniedException>(() =>
                dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
                    new(Caller("users/alice", PushPolicies.List), "testpush", "ep-denied", Registration: registration), ct));
            Assert.Equal(beforeDeniedCreate + 1, broker.Requests.Count);
            await using (var rejected = workerRoot.CreateAsyncScope()) {
                var database = rejected.ServiceProvider.GetRequiredService<PushDomainDbContext>();
                Assert.Empty(await database.Subscriptions.ToArrayAsync(ct));
            }

            // 1. Vetoed add returns null.
            vetoAdd = true;
            Assert.Null(await subs.AddAsync("users/alice", "testpush", "ep-1", ct: ct, registration: registration));
            vetoAdd = false;

            // 2. Add, Exists, GetForOwnerAsync (single unary RPC!), Remove, Restore with custom entity fields.
            var added = await subs.AddAsync("users/alice", "testpush", "ep-1", new Dictionary<string, string?> { ["testpush.tag"] = "v" }, ct, registration);
            var customAdded = Assert.IsType<CustomPushSubscription>(added);
            Assert.Equal("custom-push-tier", customAdded.Tier);
            var v1 = customAdded.BindingVersion;

            Assert.True(await subs.ExistsAsync("users/alice", "testpush", "ep-1", ct));

            var reqsBeforeList = broker.Requests.Count;
            var listed = new List<SchemataPushSubscription>();
            await foreach (var item in subs.GetForOwnerAsync("users/alice", "testpush", ct)) {
                listed.Add(item);
            }
            Assert.Equal(reqsBeforeList + 1, broker.Requests.Count);
            Assert.Equal("custom-push-tier", Assert.IsType<CustomPushSubscription>(Assert.Single(listed)).Tier);

            await subs.RemoveAsync("users/alice", customAdded.CanonicalName!, customAdded.BindingVersion, customAdded.Timestamp, ct);
            Assert.False(await subs.ExistsAsync("users/alice", "testpush", "ep-1", ct));

            var restored = await subs.AddAsync("users/alice", "testpush", "ep-1", ct: ct, registration: registration);
            Assert.NotNull(restored);
            Assert.Equal(customAdded.Uid, restored!.Uid);
            Assert.NotEqual(v1, restored.BindingVersion);

            // 3. Control-layer Create/List/Delete execute inner subscription handlers locally (1 RPC each, not 2!).
            var reqsBeforeControl = broker.Requests.Count;
            var ctrlCreated = await dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
                new(alice, "testpush", "ep-ctrl", Registration: controlRegistration), ct);
            Assert.NotNull(ctrlCreated);
            Assert.Equal(reqsBeforeControl + 1, broker.Requests.Count);

            var ctrlListed = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
                new(alice, "testpush", PageSize: 1), ct);
            Assert.Single(ctrlListed.Subscriptions);
            Assert.NotNull(ctrlListed.NextPageToken);
            Assert.Equal(reqsBeforeControl + 2, broker.Requests.Count);

            var next = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
                new(alice, "testpush", PageSize: 3, PageToken: ctrlListed.NextPageToken), ct);
            Assert.Single(next.Subscriptions);
            Assert.Null(next.NextPageToken);
            var bob = Caller("users/bob", PushPolicies.List);
            await Assert.ThrowsAsync<InvalidArgumentException>(() =>
                dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
                    new(bob, "testpush", PageToken: ctrlListed.NextPageToken), ct));
            await Assert.ThrowsAsync<UnauthenticatedException>(() =>
                dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
                    new(null, "testpush", PageToken: ctrlListed.NextPageToken), ct));
            vetoRemove = true;
            await Assert.ThrowsAsync<FailedPreconditionException>(() =>
                dispatcher.SendAsync<DeletePushControlRequest, Unit>(new(alice, ctrlCreated.CanonicalName, ctrlCreated.BindingVersion, ctrlCreated.Timestamp), ct));
            vetoRemove = false;
            await dispatcher.SendAsync<DeletePushControlRequest, Unit>(new(alice, ctrlCreated.CanonicalName, ctrlCreated.BindingVersion, ctrlCreated.Timestamp), ct);
            Assert.Equal(reqsBeforeControl + 7, broker.Requests.Count);

            // 4. SendPushRequest preserves raw bytes and missing-scheduler fallback.
            var rawPayload = new byte[] { 0x00, 0x01, 0x7F, 0xFE, 0xFF };
            var notif = new PushNotification(
                "notif-bytes",
                PushContent.FromBytes(PushConstants.Content.Bytes, "application/octet-stream", rawPayload),
                new RecipientTarget("users/alice"),
                PushOptions.Default);

            var queuedResult = await push.EnqueueAsync(notif, ct);
            var executed = Assert.IsType<PushExecuted>(queuedResult);
            Assert.Equal("scheduler_unavailable", executed.FallbackReason);
            Assert.Equal(rawPayload, observedBytes);
            var outcome = Assert.Single(executed.Report.Outcomes);
            Assert.Equal(TransportStatus.Accepted, outcome.Result.Status);

            // 5. PushNotSent subtype survives across the wire.
            var skippedNotif = notif with {
                Id      = "notif-skip",
                Content = PushContent.FromBytes(PushConstants.Content.Text, "text/plain", Encoding.UTF8.GetBytes("SKIP")),
            };
            var skipResult = Assert.IsType<PushExecuted>(await push.SendAsync(skippedNotif, ct));
            var skipOutcome = Assert.Single(skipResult.Report.Outcomes);
            Assert.Equal("filtered", Assert.IsType<PushNotSent>(skipOutcome.Result).Reason);
            Assert.Equal(TransportStatus.Skipped, skipOutcome.Result.Status);
            Assert.Null(skipOutcome.Attempt);
            Assert.Null(skipOutcome.StartedAt);

            // 6. SendPushControlRequest runs SendPushRequest locally (1 RPC!).
            var reqsBeforeCtrlSend = broker.Requests.Count;
            var ctrlSend = await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
                new(
                    alice,
                    new SendPushWireRequest {
                        Id = "notif-ctrl",
                        Mode = "scheduled",
                        At = BaseTime.AddMinutes(10),
                        OccurredAt = BaseTime.AddHours(-1),
                        Subject = "orders/42",
                        Source = "/orders",
                        Content = new PushControlContent(PushConstants.Content.Bytes, "application/octet-stream", rawPayload),
                        Target = new PushControlTarget(Kind: "custom", CustomKind: "probe",
                            Params: new(StringComparer.Ordinal) { ["MixedKey"] = "same", ["mixed_key"] = null }),
                    },
                    BaseTime), ct);
            var sent = Assert.IsType<PushExecuted>(ctrlSend);
            Assert.Equal(PushMode.Scheduled, sent.Requested);
            Assert.Equal("scheduler_unavailable", sent.FallbackReason);
            Assert.Equal(TransportStatus.Accepted, Assert.Single(sent.Report.Outcomes, r => r.Endpoint.Provider == "testpush").Result.Status);
            Assert.Equal(TransportStatus.Unknown, Assert.Single(sent.Report.Outcomes, r => r.Endpoint.Provider == "otherpush").Result.Status);
            Assert.Equal(reqsBeforeCtrlSend + 1, broker.Requests.Count);
            Assert.Equal(2, submissions.Count);
            foreach (var submission in submissions.Values) {
                Assert.Equal(BaseTime, submission.SubmittedAt);
                Assert.Equal(BaseTime.AddMinutes(10), submission.At);
                var notification = submission.Notification;
                Assert.Equal("/orders", notification.Source);
                Assert.Equal("orders/42", notification.Subject);
                Assert.Equal(BaseTime.AddHours(-1), notification.OccurredAt);
                Assert.Equal(rawPayload, notification.Content.Bytes.ToArray());
                var custom = Assert.IsType<CustomTarget>(notification.Target);
                Assert.Equal("same", custom.Params["MixedKey"]);
                Assert.Null(custom.Params["mixed_key"]);
            }
        });
    }

    [Table("CustomPushSubs")]
    [CanonicalName("pushSubscriptions/{push_subscription}")]
    [PrimaryKey(nameof(Uid))]
    public sealed class CustomPushSubscription : SchemataPushSubscription
    {
        public string? Tier { get; set; }
    }

    private sealed class StampCustomSubAdvisor : IRepositoryAddAdvisor<CustomPushSubscription>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext                       ctx,
            IRepository<CustomPushSubscription> repo,
            CustomPushSubscription              entity,
            MutationOptions                     options,
            CancellationToken                   ct = default
        ) {
            entity.Tier = "custom-push-tier";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class RecordingPushTransport(Action<byte[]> onBytes) : IPushTransport
    {
        public string Name => "testpush";

        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
            var bytes = attempt.Delivery.Content.Bytes.ToArray();
            if (attempt.Delivery.Content.Contract == PushConstants.Content.Text
             && Encoding.UTF8.GetString(bytes) == "SKIP") {
                return ValueTask.FromResult<TransportResult>(new PushNotSent(TransportStatus.Skipped, "filtered"));
            }

            onBytes(bytes);
            return ValueTask.FromResult(new TransportResult(TransportStatus.Accepted, Receipt: "rcpt-1"));
        }
    }

    private sealed class ProbeTargetResolver(string provider) : IPushTargetResolver
    {
        private readonly PushEndpoint _custom = new(provider, $"test/{provider}", Guid.NewGuid());

        public ValueTask<IReadOnlyList<PushEndpoint>> ResolveAsync(PushTarget target, CancellationToken ct = default) =>
            ValueTask.FromResult<IReadOnlyList<PushEndpoint>>(target is CustomTarget { CustomKind: "probe" } ? [_custom] : []);

        public ValueTask<TransportStatus?> CheckAsync(PushEndpoint endpoint, CancellationToken ct = default) =>
            ValueTask.FromResult<TransportStatus?>(null);
    }

    private sealed class AllowAllSubControlPolicy : IPushSubscriptionControlPolicy
    {
        public ValueTask AuthorizeCreateAsync(
            ClaimsPrincipal?                     principal,
            string                               owner,
            string                               providerKey,
            IReadOnlyDictionary<string, string?>? metadata,
            CancellationToken                    ct = default
        ) => ValueTask.CompletedTask;
    }

    private sealed class ObserveSendControlPolicy(Action<SendPushRequest> observe) : IPushControlPolicy
    {
        public ValueTask AuthorizeAsync(ClaimsPrincipal? principal, SendPushRequest request, CancellationToken ct = default) {
            observe(request);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class UnknownPushTransport : IPushTransport
    {
        public string Name => "otherpush";

        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) =>
            ValueTask.FromResult(new TransportResult(TransportStatus.Unknown));
    }

    private sealed class VetoSubscriptionDelete(Func<bool> veto) : IRepositoryRemoveAdvisor<CustomPushSubscription>
    {
        public int Order => AdviceRemoveSoftDelete.DefaultOrder - 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<CustomPushSubscription> repo,
            CustomPushSubscription entity, MutationOptions options, CancellationToken ct = default) =>
            Task.FromResult(veto() ? AdviseResult.Block : AdviseResult.Continue);
    }

    private static void ConfigurePushControl(IServiceCollection services) {
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseSecurity(options => options.PermissionClaimType = ClaimTypes.Role);
        builder.UsePush<CustomPushSubscription>().WithAuthentication().WithAuthorization();
        builder.Invoke(services);
    }

    private sealed class PushDomainDbContext(DbContextOptions<PushDomainDbContext> options) : DbContext(options)
    {
        public DbSet<CustomPushSubscription> Subscriptions => Set<CustomPushSubscription>();
    }
}
