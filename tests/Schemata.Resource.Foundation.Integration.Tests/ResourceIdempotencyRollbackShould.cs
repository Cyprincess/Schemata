using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using Schemata.Core.Building;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;
using static Schemata.Tests.Shared.LinqToDbCommitFaultFixture;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ResourceIdempotencyRollbackShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disposal_Rollback_Failure_Retains_Resource_Idempotency_Reservation(bool cancellation) {
        using var fixture = new FaultFixture(new() { FailRollback = true });
        var (repository, _, scope) = fixture.CreateScope();
        using (scope) {
            var services = new ServiceCollection();
            services.AddMemoryCacheProvider();
            services.AddSingleton(repository);
            services.AddScoped<IResourceMutation<FaultRow>, ResourceMutation<FaultRow>>();
            await using var cacheServices = services.BuildServiceProvider();
            var request = new CreateResourceRequest<FaultRow, IdentifiedStudent, FaultRow>(new() { RequestId = "unknown-write", Name = "pending" }, null);
            var advisor = new ResourceIdempotencyPipelineAdvisor<FaultRow, IdentifiedStudent,
                CreateResourceRequest<FaultRow, IdentifiedStudent, FaultRow>, FaultRow, CreateResultBase<FaultRow>>(
                _ => "create", value => value.Request, _ => "faultRows",
                detail => new() { Detail = detail }, result => result.Detail);
            var mapper = new Mock<ISimpleMapper>();
            mapper.Setup(value => value.Map<IdentifiedStudent, FaultRow>(request.Request))
                .Returns(new FaultRow { Uid = Guid.NewGuid(), Name = "pending", FullName = "Pending", Age = 20, Grade = 1 });
            mapper.Setup(value => value.Map<FaultRow, FaultRow>(It.IsAny<FaultRow>()))
                .Throws(cancellation ? new OperationCanceledException() : new InvalidOperationException("projection failed"));
            var handler = new ResourceOperationHandler<FaultRow, IdentifiedStudent, FaultRow, FaultRow>(cacheServices, repository, mapper.Object);
            ResourceDispatchExecution? observed = null;
            var failure = await Assert.ThrowsAsync<AggregateException>(() => advisor.AdviseAsync(new AdviceContext(cacheServices), request,
                token => {
                    observed = request.Dispatch;
                    return handler.CreateAsync(request.Request, null, new AdviceContext(cacheServices), token, observed);
                }, CancellationToken.None));

            Assert.Equal(cancellation ? typeof(OperationCanceledException) : typeof(InvalidOperationException), failure.InnerExceptions[0].GetType());
            Assert.Equal("rollback failed", failure.InnerExceptions[1].Message);

            var dispatch = Assert.IsType<ResourceDispatchExecution>(observed);
            Assert.Equal(ResourceDispatchOutcome.Reached, dispatch.Outcome);
            using var verification = cacheServices.CreateScope();
            var retained = await verification.ServiceProvider.GetRequiredService<ICacheProvider>().GetAsync(dispatch.Key);
            Assert.Equal(dispatch.Reservation, retained);
            Assert.Equal(0, await fixture.FreshCountAsync("pending"));
            Assert.Equal(1, fixture.Settings.Events.Count(value => value == "rollback"));
        }
    }

    [Fact]
    public async Task Confirmed_PreCommit_Rollback_Allows_An_Identified_Request_To_Be_Retried() {
        using var fixture = new FaultFixture(new());
        var (_, _, fixtureScope) = fixture.CreateScope();
        using var connectionScope = fixtureScope;
        var services = new ServiceCollection();
        services.AddMemoryCacheProvider();
        services.Configure<SchemataResourceOptions>(options => options.IdempotencyPendingWait = TimeSpan.Zero);
        services.AddSingleton(connectionScope.ServiceProvider.GetRequiredService<Func<FaultContext>>());
        services.AddRepository<FaultRow, LinqToDbRepository<FaultContext, FaultRow>>();
        await using var root = services.BuildServiceProvider();

        var mapper = new Mock<ISimpleMapper>();
        mapper.Setup(value => value.Map<IdentifiedStudent, FaultRow>(It.IsAny<IdentifiedStudent>()))
            .Returns(() => new FaultRow { Name = "retry", FullName = "Retried", Age = 20, Grade = 1 });
        mapper.SetupSequence(value => value.Map<FaultRow, FaultRow>(It.IsAny<FaultRow>()))
            .Throws(new InvalidOperationException("projection failed"))
            .Returns(new FaultRow { Name = "retry", CanonicalName = "faultRows/retry", FullName = "Retried" });
        var advisor = new ResourceIdempotencyPipelineAdvisor<FaultRow, IdentifiedStudent,
            CreateResourceRequest<FaultRow, IdentifiedStudent, FaultRow>, FaultRow, CreateResultBase<FaultRow>>(
            _ => "create", value => value.Request, _ => "students",
            detail => new() { Detail = detail }, result => result.Detail);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(InvokeAsync);
        Assert.Equal("projection failed", failure.Message);
        Assert.Equal(0, await fixture.FreshCountAsync("retry"));

        Assert.Equal("faultRows/retry", (await InvokeAsync()).Detail?.CanonicalName);
        Assert.Equal(1, await fixture.FreshCountAsync("retry"));
        Assert.Equal("Retried", (await InvokeAsync()).Detail?.FullName);
        Assert.Equal(1, await fixture.FreshCountAsync("retry"));

        async Task<CreateResultBase<FaultRow>> InvokeAsync() {
            using var scope = root.CreateScope();
            var provider = scope.ServiceProvider;
            var repository = provider.GetRequiredService<IRepository<FaultRow>>();
            var handler = new ResourceOperationHandler<FaultRow, IdentifiedStudent, FaultRow, FaultRow>(provider, repository, mapper.Object);
            var request = new CreateResourceRequest<FaultRow, IdentifiedStudent, FaultRow>(
                new() { RequestId = "retry-after-rollback", Name = "retry" }, null);
            var advice = new AdviceContext(provider);
            return await advisor.AdviseAsync(advice, request,
                ct => handler.CreateAsync(request.Request, null, advice, ct, request.Dispatch), CancellationToken.None);
        }
    }

    private sealed class IdentifiedStudent : IRequestIdentification, ICanonicalName {
        public string? RequestId { get; set; }
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }
}
