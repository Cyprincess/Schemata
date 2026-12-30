using System;
using Schemata.Event.Foundation.Runtime;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Event.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class EventTypeRegistryShould
{
    [Fact]
    public void Type_Registry_Enforces_Closed_Instantiable_IEvent_And_Atomic_One_To_One_Mapping() {
        var registry = new DefaultEventTypeRegistry();

        Assert.Throws<ArgumentException>(() => registry.Register(typeof(string), "not-an-event"));
        Assert.Throws<ArgumentException>(() => registry.Register(typeof(IEvent), "interface"));
        Assert.Throws<ArgumentException>(() => registry.Register(typeof(AbstractEvent), "abstract"));
        Assert.Throws<ArgumentException>(() => registry.Register(typeof(OpenGenericEvent<>), "open"));

        registry.Register(typeof(SampleEvent), "sample");
        registry.Register(typeof(SampleEvent), "sample"); // idempotent

        Assert.Throws<InvalidOperationException>(() => registry.Register(typeof(SampleEvent), "other"));
        Assert.Null(registry.Resolve("other"));
        Assert.Equal("sample", registry.GetName(typeof(SampleEvent)));

        Assert.Throws<InvalidOperationException>(() => registry.Register(typeof(SecondEvent), "sample"));
        Assert.Null(registry.GetName(typeof(SecondEvent)));
        Assert.Equal(typeof(SampleEvent), registry.Resolve("sample"));

        // Ordinal name comparison: "Sample" != "sample"
        registry.Register(typeof(ValueEvent), "Sample");
        Assert.Equal(typeof(ValueEvent), registry.Resolve("Sample"));
    }

    private sealed class SampleEvent : IEvent;
    private sealed class SecondEvent : IEvent;
    private readonly record struct ValueEvent(int Number) : IEvent;
    private abstract class AbstractEvent : IEvent;
    private sealed class OpenGenericEvent<T> : IEvent;
}
