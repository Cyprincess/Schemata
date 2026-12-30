using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using ScheduleDbContext = Schemata.Push.Foundation.Integration.Tests.Fixtures.PushSchedulingFixture.ScheduleDbContext;

namespace Schemata.Push.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class PushMerchantPolicyShould
{
    private const string Provider = "testpush";
    private const string Merchant = "merchants/acme";
    private const string MerchantPermission = "merchants.acme.notify";
    private static readonly DateTimeOffset SubmittedAt = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Require_Control_And_Merchant_Permissions_Before_Enqueueing_On_The_Worker(
        bool clientTransportFirst, bool workerTransportFirst
    ) {
        using var broker = new BrokerPair(serviceName: "push-merchant", autoForward: true);
        using var setup = new CancellationTokenSource(BrokerPair.Timeout);
        var clock = new PushSchedulingFixture.MutableTimeProvider(SubmittedAt);
        var due = SubmittedAt.AddMinutes(30);
        var deliveries = new List<PushDelivery>();
        await using var database = new SqliteConnection("Data Source=:memory:");
        await database.OpenAsync(setup.Token);

        ServiceCollection Configure(bool worker, bool transportFirst) {
            var services = new ServiceCollection();
            void ConfigureTransport() {
                if (worker) broker.ConfigureWorker(services);
                else broker.ConfigureClient(services);
            }

            if (transportFirst) ConfigureTransport();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(clock);
            var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
            builder.UseSecurity(options => options.PermissionClaimType = ClaimTypes.Role);
            builder.UsePush().WithAuthentication().WithAuthorization();
            builder.Invoke(services);
            if (!transportFirst) ConfigureTransport();
            return services;
        }

        var workerServices = Configure(worker: true, workerTransportFirst);
        workerServices.AddSchemataJsonSerializer();
        workerServices.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
        workerServices.AddSchemataSchedulingRepositoryStore();
        workerServices.AddDbContextFactory<ScheduleDbContext>(options =>
            options.UseSqlite(database).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        workerServices.AddRepository<SchemataJob, EfCoreRepository<ScheduleDbContext, SchemataJob>>();
        workerServices.AddRepository<SchemataJobExecution, EfCoreRepository<ScheduleDbContext, SchemataJobExecution>>();
        workerServices.AddRepository<SchemataPushSubscription, EfCoreRepository<ScheduleDbContext, SchemataPushSubscription>>();
        workerServices.AddScoped<IUnitOfWork<ScheduleDbContext>, EfCoreUnitOfWork<ScheduleDbContext>>();
        workerServices.AddScoped<IRepositoryAddAdvisor<SchemataJobExecution>, MerchantExecutionNames>();
        workerServices.AddScoped<IRepositoryAddAdvisor<SchemataJobExecution>, AdviceAddCanonicalName<SchemataJobExecution>>();
        workerServices.AddKeyedSingleton<IPushTransport>(Provider, new RecordingTransport(deliveries));
        workerServices.AddScoped<IRepositoryAddAdvisor<SchemataPushSubscription>, MerchantSubscriptionNames>();
        workerServices.AddKeyedSingleton<IPushControlPolicy, MerchantSendPolicy>(Provider);

        var options = new ServiceProviderOptions { ValidateScopes = true };
        await using var sender = Configure(worker: false, clientTransportFirst).BuildServiceProvider(options);
        await using var worker = workerServices.BuildServiceProvider(options);
        await using (var seed = worker.CreateAsyncScope()) {
            await seed.ServiceProvider.GetRequiredService<ScheduleDbContext>().Database.EnsureCreatedAsync(setup.Token);
        }

        var endpoint = await PushSchedulingFixture.EnrollAsync(worker, Merchant, Provider, "merchant", setup.Token);
        var scheduler = worker.GetRequiredService<IScheduler>();
        await broker.RunWorkerAsync(worker, BrokerPair.Timeout, CancellationToken.None, async ct => {
            await using var scope = sender.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var wire = new SendPushWireRequest {
                Id = "merchant-notification", Mode = "scheduled", At = due,
                Content = new(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [0, 255]),
                Target = new(Kind: "recipient", Subject: Merchant),
                Subject = "payments/payment-17",
            };
            Task<PushResult> Send(ClaimsPrincipal? principal) => broker.ObserveDispatchAsync(
                dispatcher.SendAsync<SendPushControlRequest, PushResult>(new(principal, wire, SubmittedAt), ct), ct);

            var settled = 0;
            async Task ObserveSettlementAsync() {
                var request = Assert.Single(broker.Requests.Skip(settled));
                Assert.Equal(PushConstants.Contracts.SendControl, request.RoutingKey);
                var tag = request.DeliveryTag;
                Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
                Assert.DoesNotContain(tag, broker.Rejections);
                settled++;
            }

            await Assert.ThrowsAsync<UnauthenticatedException>(() => Send(null));
            await ObserveSettlementAsync();
            await Assert.ThrowsAsync<PermissionDeniedException>(() => Send(Caller("merchant", MerchantPermission)));
            await ObserveSettlementAsync();
            await Assert.ThrowsAsync<PermissionDeniedException>(() => Send(Caller("operator", PushPolicies.Send)));
            await ObserveSettlementAsync();
            Assert.Empty(await ReadExecutionsAsync(worker, ct));
            Assert.Empty(deliveries);

            var accepted = Assert.IsType<PushAccepted>(await Send(Caller("merchant", PushPolicies.Send, MerchantPermission)));
            await ObserveSettlementAsync();
            Assert.Equal(PushMode.Scheduled, accepted.Requested);
            var pending = Assert.Single(await ReadExecutionsAsync(worker, ct));
            Assert.Equal(accepted.Operation.CanonicalName, pending.CanonicalName);
            Assert.Equal(ExecutionState.Pending, pending.State);
            Assert.Equal(due.UtcDateTime, pending.StartTime);
            Assert.Equal(wire.Subject, pending.Subject);

            var executionDispatcher = worker.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
            await executionDispatcher.DispatchPendingAsync(ct);
            Assert.Empty(deliveries);
            clock.Advance(due - SubmittedAt);
            await executionDispatcher.DispatchPendingAsync(ct);

            var delivery = Assert.Single(deliveries);
            Assert.Equal(endpoint, delivery.Endpoint);
            Assert.Equal(wire.Subject, delivery.Subject);
            Assert.Equal(new byte[] { 0, 255 }, delivery.Content.Bytes.ToArray());
            var completed = Assert.Single(await ReadExecutionsAsync(worker, ct));
            Assert.Equal(pending.Uid, completed.Uid);
            Assert.Equal(ExecutionState.Succeeded, completed.State);
            Assert.Equal(settled, broker.Requests.Count);
        }, worker.GetServices<IHostedService>(), (scheduler.StartAsync, scheduler.StopAsync));
    }

    private static ClaimsPrincipal Caller(string subject, params string[] roles) {
        var claims = new List<Claim> {
            new(IdentityClaims.Subject, subject),
            new(ClaimTypes.Name, subject),
        };
        foreach (var role in roles) claims.Add(new(ClaimTypes.Role, role));
        return new(new ClaimsIdentity(claims, "Bearer"));
    }

    private static async Task<SchemataJobExecution[]> ReadExecutionsAsync(IServiceProvider worker, CancellationToken ct) {
        await using var scope = worker.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ScheduleDbContext>();
        return await database.Executions.AsNoTracking().ToArrayAsync(ct);
    }

    private sealed class MerchantExecutionNames : IRepositoryAddAdvisor<SchemataJobExecution>
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder - 1;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<SchemataJobExecution> repo,
            SchemataJobExecution entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name ??= $"merchant-op-{Guid.NewGuid():n}";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class MerchantSendPolicy : IPushControlPolicy
    {
        public ValueTask AuthorizeAsync(ClaimsPrincipal? principal, SendPushRequest request, CancellationToken ct = default) {
            if (request.Notification.Target is not RecipientTarget { Subject: Merchant }
             || principal?.IsInRole(MerchantPermission) != true) {
                throw new PermissionDeniedException();
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MerchantSubscriptionNames : IRepositoryAddAdvisor<SchemataPushSubscription>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name ??= "merchant-subscription";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class RecordingTransport(List<PushDelivery> deliveries) : IPushTransport
    {
        public string Name => Provider;

        public ValueTask<TransportResult> TrySendAsync(PushAttempt attempt, CancellationToken ct = default) {
            deliveries.Add(attempt.Delivery);
            return ValueTask.FromResult(new TransportResult(TransportStatus.Accepted));
        }
    }
}
