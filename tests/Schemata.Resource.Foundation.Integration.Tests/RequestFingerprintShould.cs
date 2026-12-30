using System;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Dispatch.Runtime;
using Schemata.Entity.Repository;
using Schemata.Resource.Skeleton.Commands;
using static Schemata.Abstractions.SchemataConstants;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class RequestFingerprintShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_Once_Across_Local_And_Remote_Dispatch_In_Either_Order(bool remoteFirst) {
        using var broker = new BrokerPair(autoForward: true);
        var effects = new ConcurrentQueue<(string Caller, string Label)>();
        var clientServices = new ServiceCollection();
        broker.ConfigureClient(clientServices);
        RegisterMethod<CreditHandler>(clientServices, "credit");
        var workerServices = new ServiceCollection();
        broker.ConfigureWorker(workerServices);
        RegisterMethod<CreditHandler>(workerServices, "credit");
        workerServices.AddSingleton(effects);

        await using var client = clientServices.BuildServiceProvider();
        await using var worker = workerServices.BuildServiceProvider();
        await broker.RunWorkerAsync(worker, BrokerPair.Timeout, CancellationToken.None, async ct => {
            await using var localScope = worker.CreateAsyncScope();
            await using var remoteScope = client.CreateAsyncScope();
            var local = new InProcessRequestDispatcher(localScope.ServiceProvider);
            var remote = remoteScope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
            var first = remoteFirst ? remote : local;
            var second = remoteFirst ? local : remote;
            var alice = Caller("alice", "credit");

            var original = await SendAsync(first, alice, 7, "invoice");
            var replay = await SendAsync(second, alice, 7, "invoice");

            Assert.Equal(("alice", "invoice:7"), (original.Caller, original.Label));
            Assert.Equal(original, replay);
            Assert.Equal(("alice", "invoice:7"), Assert.Single(effects));

            AssertMismatch(await Assert.ThrowsAsync<ValidationException>(() => SendAsync(second, alice, 8, "invoice")));
            AssertMismatch(await Assert.ThrowsAsync<ValidationException>(() => SendAsync(second, alice, 7, "adjustment")));
            await Assert.ThrowsAsync<PermissionDeniedException>(() => SendAsync(second, Caller("alice"), 7, "invoice"));
            Assert.Equal(("alice", "invoice:7"), Assert.Single(effects));

            var independent = await SendAsync(second, Caller("bob", "credit"), 7, "invoice");
            Assert.Equal(("bob", "invoice:7"), (independent.Caller, independent.Label));
            Assert.Equal([("alice", "invoice:7"), ("bob", "invoice:7")], effects.ToArray());

            async Task<Receipt> SendAsync(IRequestDispatcher dispatcher, ClaimsPrincipal caller, int amount, string label) {
                var request = new Credit { RequestId = "credit-1", Amount = amount, Attribution = new(label) };
                var send = dispatcher.SendAsync<ResourceMethodRequest<Account, Credit, Receipt>, Receipt>(
                    new("credit", null, request, caller), ct);
                return ReferenceEquals(dispatcher, remote) ? await broker.ObserveDispatchAsync(send, ct) : await send;
            }
        });
    }

    [Fact]
    public async Task Fingerprint_A_Same_Named_Business_Property_Independent_Of_The_Explicit_Caller_Contract() {
        var services = new ServiceCollection();
        RegisterMethod<MarkHandler>(services, "mark");
        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var alice = Caller("alice", "mark");

        var first = await SendAsync("reviewer-a");
        Assert.Equal(("alice", "reviewer-a"), (first.Caller, first.Label));
        AssertMismatch(await Assert.ThrowsAsync<ValidationException>(() => SendAsync("reviewer-b")));

        Task<Receipt> SendAsync(string attribution) =>
            dispatcher.SendAsync<ResourceMethodRequest<Account, Mark, Receipt>, Receipt>(
                new("mark", null, new Mark {
                    RequestId = "mark-1", Principal = new(new AttributionIdentity(attribution)),
                }, alice));
    }

    private static void RegisterMethod<THandler>(IServiceCollection services, string verb) {
        services.AddLogging();
        services.AddMemoryCacheProvider();
        services.AddSingleton(new Mock<IRepository<Account>>(MockBehavior.Strict).Object);
        var builder = new SchemataBuilder(new ConfigurationBuilder().Build(), null!);
        builder.UseSecurity(static options => options.PermissionClaimType = ClaimTypes.Role);
        builder.Invoke(services);

        var options = new SchemataOptions();
        var registry = ResourceRegistry.GetOrAdd(options, services);
        registry.ActivateAuthorization(typeof(Account));
        registry.Add(new ResourceAttribute(typeof(Account)) { Operations = [] },
            [new(verb, typeof(THandler), ResourceMethodScope.Collection)]);
        services.AddSchemataResources(options);
    }

    private static ClaimsPrincipal Caller(string subject, string? verb = null) {
        var claims = new ClaimsIdentity([new Claim(IdentityClaims.Subject, subject), new Claim(ClaimTypes.Name, subject)], "Bearer");
        if (verb is not null) {
            claims.AddClaim(new Claim(ClaimTypes.Role, $"account.{verb}"));
        }

        return new(claims);
    }

    private static void AssertMismatch(ValidationException error) {
        var badRequest = Assert.Single(error.Details ?? [], static detail => detail is BadRequestDetail);
        var violation = Assert.Single(Assert.IsType<BadRequestDetail>(badRequest).FieldViolations ?? []);
        Assert.Equal(("request_id", ErrorReasons.RequestIdPayloadMismatch), (violation.Field, violation.Reason));
    }

    [CanonicalName("accounts/{account}")]
    public sealed class Account : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class Credit : ICommand<Receipt>, ICanonicalName, IRequestPrincipal, IRequestIdentification
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? RequestId { get; set; }
        [JsonPropertyName("runtime_caller")]
        public ClaimsPrincipal? Principal { get; set; }
        public int Amount { get; init; }
        public required Attribution Attribution { get; init; }
    }

    private sealed record Attribution(string Principal);

    private sealed class AttributionIdentity(string name) : ClaimsIdentity
    {
        public override string Name => name;
    }

    private sealed class Mark : ICommand<Receipt>, ICanonicalName, IRequestPrincipal, IRequestIdentification
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? RequestId { get; set; }
        public required ClaimsPrincipal Principal { get; init; }
        ClaimsPrincipal? IRequestPrincipal.Principal { get; set; }
    }

    private sealed record Receipt(string? Caller, string? Label) : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class CreditHandler(ConcurrentQueue<(string Caller, string Label)> effects) : IRequestHandler<Credit, Receipt>
    {
        public Task<Receipt> HandleAsync(Credit request, AdviceContext context, CancellationToken ct) {
            var caller = request.Principal?.FindFirst(IdentityClaims.Subject)?.Value
                ?? throw new InvalidOperationException("The credit handler did not receive the caller.");
            var label = $"{request.Attribution.Principal}:{request.Amount}";
            effects.Enqueue((caller, label));
            return Task.FromResult(new Receipt(caller, label));
        }
    }

    private sealed class MarkHandler : IRequestHandler<Mark, Receipt>
    {
        public Task<Receipt> HandleAsync(Mark request, AdviceContext context, CancellationToken ct) =>
            Task.FromResult(new Receipt(((IRequestPrincipal)request).Principal?.Identity?.Name, request.Principal.Identity?.Name));
    }
}
