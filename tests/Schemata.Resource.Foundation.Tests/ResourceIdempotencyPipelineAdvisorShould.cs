using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

[Trait("Layer", "Unit")]
public class ResourceIdempotencyPipelineAdvisorShould
{
    [Fact]
    public async Task Create_Reserves_Before_The_Handler_And_Replaces_The_Reservation_On_Commit() {
        const string name = "widgets/w1";
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        cache.Setup(c => c.GetAsync(It.IsAny<string>(), CancellationToken.None)).ReturnsAsync((byte[]?)null);
        cache.Setup(c => c.TryAddAsync(
                It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), CancellationToken.None))
            .ReturnsAsync(true);
        byte[]? committed = null;
        cache.Setup(c => c.TryReplaceAsync(
                It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CacheEntryOptions>(), CancellationToken.None))
            .Callback((string _, byte[] _, byte[] value, CacheEntryOptions _, CancellationToken _) => committed = value)
            .ReturnsAsync(true);
        var services = new Mock<IServiceProvider>();
        services.Setup(sp => sp.GetService(typeof(ICacheProvider))).Returns(cache.Object);
        var advisor = new ResourceCreateIdempotencyPipelineAdvisor<Widget, CreateRequest, Widget>();
        var envelope = new CreateResourceRequest<Widget, CreateRequest, Widget>(new() { RequestId = "create-1" }, null);
        ResourceDispatchExecution? reservation = null;
        var calls = 0;

        var result = await advisor.AdviseAsync(new AdviceContext(services.Object), envelope, _ => {
            calls++;
            var execution = Assert.IsType<ResourceDispatchExecution>(envelope.Dispatch);
            reservation = execution;
            cache.Verify(c => c.TryAddAsync(execution.Key, execution.Reservation,
                It.IsAny<CacheEntryOptions>(), CancellationToken.None), Times.Once);
            using var pending = JsonDocument.Parse(execution.Reservation);
            Assert.Equal("PENDING", pending.RootElement.GetProperty("Kind").GetString());
            Assert.Null(committed);
            execution.MarkCommitted();
            return Task.FromResult(new CreateResultBase<Widget> { Detail = new() { CanonicalName = name } });
        }, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(name, result.Detail?.CanonicalName);
        using var settled = JsonDocument.Parse(Assert.IsType<byte[]>(committed));
        Assert.Equal("DONE", settled.RootElement.GetProperty("Kind").GetString());
        Assert.Equal(name, settled.RootElement.GetProperty("Payload").GetProperty("CanonicalName").GetString());
        var reserved = Assert.IsType<ResourceDispatchExecution>(reservation);
        cache.Verify(c => c.TryReplaceAsync(reserved.Key, reserved.Reservation, It.IsAny<byte[]>(),
            It.IsAny<CacheEntryOptions>(), CancellationToken.None), Times.Once);
    }

    public sealed class CreateRequest : ICanonicalName, IRequestIdentification
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? RequestId { get; set; }
    }

    public sealed class Widget : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }
}
