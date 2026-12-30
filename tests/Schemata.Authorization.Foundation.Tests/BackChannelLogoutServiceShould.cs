using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Tests;

/// <summary>
///     Behavioral coverage for <see cref="BackChannelLogoutService" />: one unsigned
///     recipient-fact message per notified relying party, dispatched as execution-side scheduler jobs.
/// </summary>
public class BackChannelLogoutServiceShould
{
    [Fact]
    public async Task Carry_Recipient_Facts_Without_Signing() {
        var service = Create(App());

        var snapshot = await service.PrepareAsync("user-1", "sid-1");

        var message = Assert.Single(snapshot.BackChannelMessages);
        Assert.Equal("https://rp.example/logout", message.Uri);
        Assert.Equal("client-1", message.Audience);
        Assert.Equal("user-1", message.Subject);
        Assert.Equal("sid-1", message.SessionId);
        Assert.Equal(SigningAlgorithms.RsaSha256, message.SigningAlgorithm);
    }

    [Fact]
    public async Task Carry_The_Registered_Signing_Algorithm_In_Recipient_Facts() {
        var app = App();
        app.IdTokenSignedResponseAlg = SigningAlgorithms.EcdsaSha384;
        var service = Create(app);

        var snapshot = await service.PrepareAsync("user-1", "sid-1");

        var message = Assert.Single(snapshot.BackChannelMessages);
        Assert.Equal(SigningAlgorithms.EcdsaSha384, message.SigningAlgorithm);
    }

    [Fact]
    public async Task Carry_The_Registered_Signing_Algorithm_Into_The_Job_Variables() {
        JobContext?    triggered = null;
        AdviceContext? captured  = null;
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<BackChannelLogoutJob<SchemataSecurity>>(
                     It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Callback<JobContext, AdviceContext, CancellationToken>((context, parent, _) => {
                     triggered = context;
                     captured  = parent;
                 })
                 .ReturnsAsync(new SchemataJobExecution());
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(IScheduler))).Returns(scheduler.Object);
        var app = App();
        app.IdTokenSignedResponseAlg = SigningAlgorithms.EcdsaSha384;
        var service = Create(services.Object, app);
        var advice  = new AdviceContext(services.Object);

        var snapshot = await service.PrepareAsync("user-1", "sid-1");
        await service.DispatchAsync(snapshot, advice, CancellationToken.None);

        Assert.NotNull(triggered);
        Assert.Same(advice, captured);
        Assert.Equal(SigningAlgorithms.EcdsaSha384,
            triggered.Variables[BackChannelLogoutService.VariableKeys.SigningAlgorithm]);
    }

    [Fact]
    public async Task Prepare_One_Message_Per_Notified_Relying_Party() {
        var service = Create(App("client-1"), App("client-2"));

        var snapshot = await service.PrepareAsync("user-1", "sid-1");

        Assert.Equal(2, snapshot.BackChannelMessages.Count);
        var audiences = snapshot.BackChannelMessages
                                .Select(message => Assert.IsType<string>(message.Audience))
                                .ToArray();
        Assert.Equal(["client-1", "client-2"], audiences);
    }

    [Fact]
    public async Task Skip_Queries_And_Scheduler_Resolution_When_There_Is_No_Target() {
        var provider = new Mock<IServiceProvider>(MockBehavior.Strict);
        var tokens   = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Strict);
        var apps     = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);
        var service  = new BackChannelLogoutService<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken>(
            apps.Object, tokens.Object, provider.Object);

        var snapshot = await service.PrepareAsync(null, null);
        await service.DispatchAsync(snapshot, new AdviceContext(provider.Object));

        Assert.Empty(snapshot.BackChannelMessages);
        provider.Verify(s => s.GetService(typeof(IScheduler)), Times.Never);
    }

    [Fact]
    public async Task Skip_All_Queries_When_Scheduler_Is_Absent() {
        var provider = new Mock<IServiceProvider>();
        var tokens   = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Strict);
        var apps     = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);
        var service  = new BackChannelLogoutService<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken>(
            apps.Object, tokens.Object, provider.Object);

        var snapshot = await service.PrepareAsync("user-1", "sid-1");
        await service.DispatchAsync(snapshot, new AdviceContext(provider.Object));

        Assert.Empty(snapshot.BackChannelMessages);
        var support = await service.GetSupportAsync();
        Assert.Equal(new BackChannelLogoutSupport(false, false), support);
        tokens.VerifyNoOtherCalls();
        apps.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Scheduler_Construction_Failure_Is_Not_Treated_As_Missing_Scheduler() {
        var provider = new Mock<IServiceProvider>();
        provider.Setup(s => s.GetService(typeof(IScheduler))).Throws(new InvalidOperationException("scheduler broken"));
        var tokens  = new Mock<ITokenStore<SchemataToken>>(MockBehavior.Strict);
        var apps    = new Mock<IApplicationManager<SchemataApplication>>(MockBehavior.Strict);
        var service = new BackChannelLogoutService<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken>(
            apps.Object, tokens.Object, provider.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepareAsync("user-1", "sid-1"));
        tokens.VerifyNoOtherCalls();
        apps.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Signed_Only_Delivery_Does_Not_Queue_For_An_Encrypted_Profile() {
        var app = App();
        app.IdTokenEncryptedResponseAlg = EncryptionAlgorithms.RsaOaep;
        var service = Create(app);

        var snapshot = await service.PrepareAsync("user-1", "sid-1");

        Assert.Empty(snapshot.BackChannelMessages);
    }

    [Fact]
    public async Task A_Failed_Scheduler_Outcome_Is_Not_Treated_As_Queued() {
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<BackChannelLogoutJob<SchemataSecurity>>(
            It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemataJobExecution { State = ExecutionState.Failed });
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(IScheduler))).Returns(scheduler.Object);
        var service  = Create(services.Object, App());
        var snapshot = await service.PrepareAsync("user-1", "sid-1");

        var error = await Assert.ThrowsAsync<OAuthException>(() => service.DispatchAsync(snapshot, new AdviceContext(services.Object)));

        Assert.Equal(OAuthErrors.ServerError, error.Status);
    }

    [Fact]
    public async Task Dispatch_The_Recipient_Facts_As_Job_Variables_Once_Per_Rp() {
        var triggered = new List<JobContext>();
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<BackChannelLogoutJob<SchemataSecurity>>(
                     It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
                 .Callback<JobContext, AdviceContext, CancellationToken>((context, _, _) => triggered.Add(context))
                 .ReturnsAsync(new SchemataJobExecution());
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(IScheduler))).Returns(scheduler.Object);
        var service = Create(services.Object, App("client-1"), App("client-2"));

        var snapshot = await service.PrepareAsync("user-1", "sid-1");
        await service.DispatchAsync(snapshot, new AdviceContext(services.Object), CancellationToken.None);
        Assert.Equal(2, triggered.Count);
        Assert.Equal("https://rp.example/logout", triggered[0].Variables[BackChannelLogoutService.VariableKeys.Uri]);
        Assert.Equal("client-1", triggered[0].Variables[BackChannelLogoutService.VariableKeys.Audience]);
        Assert.Equal("client-2", triggered[1].Variables[BackChannelLogoutService.VariableKeys.Audience]);
        Assert.Equal("user-1", triggered[0].Variables[BackChannelLogoutService.VariableKeys.Subject]);
        Assert.Equal("sid-1", triggered[0].Variables[BackChannelLogoutService.VariableKeys.SessionId]);
        Assert.Equal(SigningAlgorithms.RsaSha256, triggered[0].Variables[BackChannelLogoutService.VariableKeys.SigningAlgorithm]);
    }

    [Fact]
    public async Task Cancelling_The_Return_Stops_Observation_Without_Resubmitting_Delivery() {
        var scheduler = new Mock<IScheduler>(MockBehavior.Strict);
        scheduler.Setup(s => s.TriggerAsync<BackChannelLogoutJob<SchemataSecurity>>(
            It.IsAny<JobContext>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SchemataJobExecution { CanonicalName = "operations/queued", State = ExecutionState.Pending });
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new Mock<IOperationService>(MockBehavior.Strict);
        var services = new Mock<IServiceProvider>();
        services.Setup(s => s.GetService(typeof(IScheduler))).Returns(scheduler.Object);
        services.Setup(s => s.GetService(typeof(IOperationService))).Returns(operations.Object);
        var advice = new AdviceContext(services.Object);
        operations.Setup(s => s.WaitAsync("operations/queued", advice, It.IsAny<CancellationToken>()))
                  .Returns((string _, AdviceContext _, CancellationToken ct) => {
                      waiting.SetResult();
                      return new ValueTask<Operation>(new TaskCompletionSource<Operation>().Task.WaitAsync(ct));
                  });
        var service = Create(services.Object, App());
        var snapshot = await service.PrepareAsync("user-1", "sid-1");
        using var caller = new CancellationTokenSource();

        var dispatch = service.DispatchAsync(snapshot with { PostLogoutRedirectUri = "https://rp.example/done" }, advice, caller.Token);
        Assert.Same(waiting.Task, await Task.WhenAny(waiting.Task, dispatch).WaitAsync(TimeSpan.FromSeconds(5)));
        caller.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        scheduler.Verify(s => s.TriggerAsync<BackChannelLogoutJob<SchemataSecurity>>(
            It.IsAny<JobContext>(), advice, caller.Token), Times.Once);
    }

    private static BackChannelLogoutService<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken> Create(
        params SchemataApplication[] applications
    ) {
        var provider = new Mock<IServiceProvider>();
        provider.Setup(s => s.GetService(typeof(IScheduler))).Returns(Mock.Of<IScheduler>());
        return Create(provider.Object, applications);
    }

    private static BackChannelLogoutService<SchemataApplication, SchemataSubjectMapping, SchemataSecurity, SchemataToken> Create(
        IServiceProvider? services,
        params SchemataApplication[] applications
    ) {
        var tokens = new Mock<ITokenStore<SchemataToken>>();
        var participants = applications.Select(app => app.CanonicalName!).ToArray();
        tokens.Setup(m => m.ListParticipantsAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
              .ReturnsAsync(participants);
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(m => m.ListAsync(It.IsAny<Func<IQueryable<SchemataApplication>, IQueryable<SchemataApplication>>>(),
                                    It.IsAny<CancellationToken>()))
            .Returns((Func<IQueryable<SchemataApplication>, IQueryable<SchemataApplication>> query, CancellationToken _) =>
                Enumerate(query(applications.AsQueryable())));
        return new(apps.Object, tokens.Object, services ?? new Mock<IServiceProvider>().Object);
    }

    private static SchemataApplication App(string clientId = "client-1") {
        return new() {
            Uid                  = Guid.NewGuid(),
            ClientId             = clientId,
            CanonicalName        = $"applications/{clientId}",
            BackChannelLogoutUri = "https://rp.example/logout",
        };
    }

    private static async IAsyncEnumerable<SchemataApplication> Enumerate(IEnumerable<SchemataApplication> applications) {
        foreach (var app in applications) {
            await Task.CompletedTask;
            yield return app;
        }
    }
}
