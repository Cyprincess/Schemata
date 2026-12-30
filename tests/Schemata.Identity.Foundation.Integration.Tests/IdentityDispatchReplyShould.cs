using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Identity.Foundation;
using Schemata.Identity.Foundation.Commands;
using Schemata.Identity.Foundation.Integration.Tests.Fixtures;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Entities;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Identity.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class IdentityDispatchReplyShould
{
    [Fact]
    public async Task Reject_Malformed_Login_Cleanup_At_The_RabbitMq_Caller() {
        var factory = new WebAppFactory().WithRabbitMq().WithWorkerServices(services => {
            services.Replace(ServiceDescriptor.Singleton<IRequestHandler<LoginUserRequest<SchemataUser>, SignInDecision>>(new RejectLogin()));
            services.AddSingleton<IRequestFailureCodec>(new MalformedCleanupFailureCodec());
        });
        await factory.RunAsync(async unusedToken => {
            await using var scope = factory.Services.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            var error = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<LoginUserRequest<SchemataUser>, SignInDecision>(
                new(new() { Username = "alice", Password = "Fixture-Pass123!" }, null)));

            Assert.Equal(DispatchOutcome.Unknown, error.Outcome);
            Assert.Null(error.InnerException);
            Assert.Single(factory.Broker!.Replies);
        });
    }

    [Theory]
    [InlineData((IdentityStatus)99)]
    [InlineData(IdentityStatus.Success)]
    public async Task Reject_Unusable_Registration_Decision_At_The_RabbitMq_Caller(IdentityStatus status) {
        var factory = CreateRegistrationWorker(status);
        await factory.RunAsync(async unusedToken => {
            await using var scope = factory.Services.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            var error = await Assert.ThrowsAsync<RequestDispatchException>(() => dispatcher.SendAsync<RegisterUserRequest<SchemataUser>, SignInDecision>(
                new(new() { Username = "alice", Password = "Fixture-Pass123!" }, null)));

            Assert.Equal(DispatchOutcome.Unknown, error.Outcome);
            Assert.IsType<InvalidDataException>(error.InnerException);
        });
    }

    [Fact]
    public async Task Deliver_A_Registration_Challenge_Without_A_Principal() {
        var factory = CreateRegistrationWorker(IdentityStatus.Challenge);
        await factory.RunAsync(async unusedToken => {
            await using var scope = factory.Services.CreateAsyncScope();
            var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();

            var response = await dispatcher.SendAsync<RegisterUserRequest<SchemataUser>, SignInDecision>(
                new(new() { Username = "alice", Password = "Fixture-Pass123!" }, null));

            Assert.Equal(IdentityStatus.Challenge, response.Status);
            Assert.Null(response.Principal);
        });
    }

    private static WebAppFactory CreateRegistrationWorker(IdentityStatus status) =>
        new WebAppFactory().WithRabbitMq().WithWorkerServices(services => services.Replace(
            ServiceDescriptor.Singleton<IRequestHandler<RegisterUserRequest<SchemataUser>, SignInDecision>>(new RegistrationDecision(status))));

    private sealed class RegistrationDecision(IdentityStatus status) : IRequestHandler<RegisterUserRequest<SchemataUser>, SignInDecision>
    {
        public Task<SignInDecision> HandleAsync(RegisterUserRequest<SchemataUser> request, AdviceContext context, CancellationToken ct) =>
            Task.FromResult(new SignInDecision(status, null, null, false, false));
    }

    private sealed class RejectLogin : IRequestHandler<LoginUserRequest<SchemataUser>, SignInDecision>
    {
        public Task<SignInDecision> HandleAsync(LoginUserRequest<SchemataUser> request, AdviceContext context, CancellationToken ct) =>
            throw new LoginRejection();
    }

    private sealed class LoginRejection : Exception;

    private sealed class MalformedCleanupFailureCodec : IRequestFailureCodec
    {
        public RequestFailure? Encode(Exception error) => error is LoginRejection
            ? new RequestFailure(RequestFailureKinds.Domain, 403, ErrorCodes.PermissionDenied,
                JsonSerializer.SerializeToElement(new { kind = SchemataIdentityConstants.Contracts.LoginCleanup, error = Array.Empty<object>() }))
            : null;

        public Exception? Decode(RequestFailure failure) => null;
    }
}
