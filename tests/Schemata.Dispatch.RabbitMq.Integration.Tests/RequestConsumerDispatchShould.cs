using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using RabbitMQ.Client;
using Schemata.Abstractions.Advisors;
using Schemata.Dispatch.Advisors;
using Schemata.Dispatch.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

public class RequestConsumerDispatchShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Layer", "Integration")]
    public async Task ConsumedCommand_RunsLocally_WithOneContextForItsAdvisorAndHandler_AndIgnoresPlaintextHeaders(bool rabbitMqDispatcher) {
        var advisor                 = new RecordingCommandAdvisor();
        AdviceContext? observed     = null;
        string? observedTenant      = null;
        string? observedCallerName  = null;
        byte[]? replyBytes          = null;
        using var broker            = new RequestConsumerChannel();

        broker.Channel.Setup(c => c.BasicPublishAsync(
                   string.Empty, RequestConsumerChannel.DefaultReplyTo, false,
                   It.Is<BasicProperties>(p => p.CorrelationId == "corr-42" && p.ContentType == "application/octet-stream"),
                   It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
              .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                  (_, _, _, _, body, _) => replyBytes = body.ToArray())
              .Returns(ValueTask.CompletedTask);

        var services = broker.AddConsumer(new ServiceCollection());
        if (!rabbitMqDispatcher) {
            services.AddScoped<IRequestDispatcher, InProcessRequestDispatcher>();
        }
        services.AddRequestContract<Ping, string>("ping");
        services.AddScoped<TenantHolder>();
        services.AddSingleton<IMessageContextPropagator, TenantPropagator>();
        services.AddSingleton<IRequestPipelineAdvisor<Ping, string>>(advisor);
        services.AddScoped<IRequestHandler<Ping, string>>(
            sp => new PingHandler(
                sp.GetRequiredService<TenantHolder>(),
                (ctx, tenant, caller) => {
                    observed           = ctx;
                    observedTenant     = tenant;
                    observedCallerName = caller;
                }));
        await using var provider = services.BuildServiceProvider();

        var verifiedContext = new MessageContext(new Dictionary<string, string?> { ["tenancy.tenant"] = "real-tenant" });
        var verifiedCaller  = RequestIdentity.Capture(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "Bearer")));
        var forgedHeaders   = new Dictionary<string, object?> {
            [MessageContextHeaders.Prefix + "tenancy.tenant"] = Encoding.UTF8.GetBytes("forged-tenant"),
            ["x-caller"]                                      = Encoding.UTF8.GetBytes("mallory"),
        };

        var host = provider.GetRequiredService<IHostedService>();
        await broker.DeliverAsync(host, context: verifiedContext, caller: verifiedCaller, headers: forgedHeaders);

        Assert.NotNull(observed);
        Assert.Same(advisor.ObservedContext, observed);
        Assert.Equal("real-tenant", observedTenant);
        Assert.Equal("alice", observedCallerName);
        Assert.NotNull(replyBytes);
        var opened = broker.Protection.OpenReply(replyBytes, "ping", "corr-42");
        Assert.Equal("pong", opened.Body!.Value.GetString());
        broker.Channel.Verify(c => c.BasicAckAsync(42, false, It.IsAny<CancellationToken>()), Times.Once);
        broker.Channel.Verify(c => c.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed record Ping : ICommand<string>, IRequestPrincipal
    {
        public ClaimsPrincipal? Principal { get; set; }
    }

    private sealed class TenantHolder
    {
        public string? Value { get; set; }
    }

    private sealed class TenantPropagator : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) { }

        public ValueTask RestoreAsync(IReadOnlyDictionary<string, string?> items, IServiceProvider target, CancellationToken ct = default) {
            target.GetRequiredService<TenantHolder>().Value = items.GetValueOrDefault("tenancy.tenant");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingCommandAdvisor : IRequestPipelineAdvisor<Ping, string>
    {
        public AdviceContext? ObservedContext { get; private set; }

        public int Order => 0;

        public Task<string> AdviseAsync(
            AdviceContext ctx, Ping request, RequestHandlerContinuation<string> next, CancellationToken ct = default) {
            ObservedContext = ctx;
            return next(ct);
        }
    }

    private sealed class PingHandler(TenantHolder tenant, Action<AdviceContext, string?, string?> onHandle) : IRequestHandler<Ping, string>
    {
        public Task<string> HandleAsync(Ping request, AdviceContext context, CancellationToken ct = default) {
            onHandle(context, tenant.Value, request.Principal?.Identity?.Name);
            return Task.FromResult("pong");
        }
    }
}
