using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RabbitMQ.Client;
using Schemata.Messaging.RabbitMq.Runtime;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Messaging.RabbitMq.Tests;

/// <summary>
///     Asserts <see cref="RabbitMqRequestDispatcher" /> answers all three dispatcher contracts and
///     that a module capability extension's in-process registration block never displaces it once
///     staged first — the same <c>TryAdd</c>-wins-first semantics a Schemata module extension relies
///     on. The connection provider connects lazily on first <c>SendAsync</c>, so building and
///     resolving the dispatcher here never touches a real broker.
/// </summary>
public class DispatcherRegistrationShould
{
    [Fact]
    public async Task Resolve_AllThreeDispatcherContracts_ToTheSameRabbitMqInstance() {
        var services = new ServiceCollection();
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(_ => { });

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();

        var request = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var command = scope.ServiceProvider.GetRequiredService<ICommandDispatcher>();
        var query   = scope.ServiceProvider.GetRequiredService<IQueryDispatcher>();

        Assert.IsType<RabbitMqRequestDispatcher>(request);
        Assert.Same(request, command);
        Assert.Same(request, query);
    }

    [Fact]
    public async Task KeepResolvingToRabbitMq_WhenAModuleExtensionRegistersInProcessAfterward() {
        var services = new ServiceCollection();
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(_ => { });

        AddModuleInProcessDispatcherBlock(services);

        await using var provider = services.BuildServiceProvider();
        await using var scope    = provider.CreateAsyncScope();

        Assert.IsType<RabbitMqRequestDispatcher>(scope.ServiceProvider.GetRequiredService<IRequestDispatcher>());
        Assert.IsType<RabbitMqRequestDispatcher>(scope.ServiceProvider.GetRequiredService<ICommandDispatcher>());
        Assert.IsType<RabbitMqRequestDispatcher>(scope.ServiceProvider.GetRequiredService<IQueryDispatcher>());
    }

    [Fact]
    public void FallBackToInProcess_WhenRabbitMqWasNeverRegistered() {
        var services = new ServiceCollection();
        AddModuleInProcessDispatcherBlock(services);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<InProcessRequestDispatcher>(scope.ServiceProvider.GetRequiredService<IRequestDispatcher>());
        Assert.IsType<InProcessRequestDispatcher>(scope.ServiceProvider.GetRequiredService<ICommandDispatcher>());
        Assert.IsType<InProcessRequestDispatcher>(scope.ServiceProvider.GetRequiredService<IQueryDispatcher>());
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Propagate_Caller_Scoped_Context_Per_Scope_While_Sharing_Singleton_Transport() {
        var replyChannel = new Mock<IChannel>();
        replyChannel.SetupGet(c => c.IsOpen).Returns(true);
        replyChannel.Setup(c => c.QueueDeclareAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new QueueDeclareOk("reply", 0, 0));
        replyChannel.Setup(c => c.BasicConsumeAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(), It.IsAny<bool>(),
            It.IsAny<bool>(), It.IsAny<IDictionary<string, object?>?>(),
            It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>())).ReturnsAsync("tag");

        var publishChannel = new Mock<IChannel>();
        publishChannel.SetupGet(c => c.IsOpen).Returns(true);
        publishChannel.Setup(c => c.ExchangeDeclareAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<IDictionary<string, object?>?>(), It.IsAny<bool>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var connection = new Mock<IConnection>();
        connection.SetupGet(c => c.IsOpen).Returns(true);
        connection.SetupSequence(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(replyChannel.Object)
                  .ReturnsAsync(publishChannel.Object);

        var connections = new Mock<IRabbitMqConnectionProvider>();
        connections.Setup(p => p.GetConnectionAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync(connection.Object);

        var services = new ServiceCollection();
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => options.Register<ProbeRequest, string>("probe"));
        services.AddScoped<ScopedContextDependency>();
        services.AddSingleton<IMessageContextPropagator, ScopedPropagator>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions {
            ValidateScopes  = true,
            ValidateOnBuild = true,
        });

        var capturedHeaders = new List<string>();
        var replyTos        = new List<string>();
        publishChannel.Setup(c => c.BasicPublishAsync(
                          It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(),
                          It.IsAny<BasicProperties>(), It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
                      .Callback<string, string, bool, BasicProperties, ReadOnlyMemory<byte>, CancellationToken>(
                          (_, _, _, props, _, _) => {
                              var raw = props.Headers![MessageContextHeaders.Prefix + "probe"] as byte[];
                              capturedHeaders.Add(Encoding.UTF8.GetString(raw!));
                              replyTos.Add(props.ReplyTo!);
                              provider.GetRequiredService<CorrelationTracker>().Complete(props.CorrelationId!, "ok");
                          })
                      .Returns(ValueTask.CompletedTask);

        await using var scopeA = provider.CreateAsyncScope();
        await using var scopeB = provider.CreateAsyncScope();

        scopeA.ServiceProvider.GetRequiredService<ScopedContextDependency>().Value = "tenant-a";
        scopeB.ServiceProvider.GetRequiredService<ScopedContextDependency>().Value = "tenant-b";

        var fromA = scopeA.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var fromB = scopeB.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        Assert.NotSame(fromA, fromB);
        Assert.Same(
            scopeA.ServiceProvider.GetRequiredService<RabbitMqRequestTransport>(),
            scopeB.ServiceProvider.GetRequiredService<RabbitMqRequestTransport>());

        Assert.Equal("ok", await fromA.SendAsync<ProbeRequest, string>(new()));
        Assert.Equal("ok", await fromB.SendAsync<ProbeRequest, string>(new()));

        Assert.Equal(["tenant-a", "tenant-b"], capturedHeaders);
        Assert.Equal(replyTos[0], replyTos[1]);
        connection.Verify(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private static void AddModuleInProcessDispatcherBlock(IServiceCollection services) {
        // The registration every module capability extension (AddSchemataFlow and friends) shares.
        // TryAdd inside means the RabbitMQ registration staged above wins.
        services.AddInProcessRequestDispatcher();
    }

    private sealed record ProbeRequest : IRequest<string>;

    private sealed class ScopedContextDependency
    {
        public string Value { get; set; } = "host";
    }

    private sealed class ScopedPropagator : IMessageContextPropagator
    {
        public void Capture(IDictionary<string, string?> items, IServiceProvider source) {
            items["probe"] = source.GetRequiredService<ScopedContextDependency>().Value;
        }

        public ValueTask RestoreAsync(
            IReadOnlyDictionary<string, string?> items,
            IServiceProvider                     target,
            CancellationToken                    ct = default) => ValueTask.CompletedTask;
    }
}
