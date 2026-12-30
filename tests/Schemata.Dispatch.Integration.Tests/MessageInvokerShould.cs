using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Schemata.Dispatch.Integration.Tests;

[Trait("Layer", "Integration")]
public class MessageInvokerShould
{
    [Fact]
    public async Task Visit_Invokes_Derived_Event_Subscribers_Before_General_Once_Per_Instance() {
        var services = new ServiceCollection();
        var shared = new Subscriber("shared");
        services.AddSingleton<ISubscriber<IEvent>>(new Subscriber("general"));
        services.AddSingleton<ISubscriber<IEvent>>(shared);
        services.AddSingleton<ISubscriber<WidgetRenamed>>(shared);
        services.AddSingleton<ISubscriber<WidgetRenamed>>(new Subscriber("shared"));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        using var source = new CancellationTokenSource();
        BaseEvent message = new WidgetRenamed("widget");

        var calls = await MessageInvoker.VisitAsync<BaseEvent, List<string>>(
            message, new SubscriberVisitor<BaseEvent>(scope.ServiceProvider, source.Token), source.Token);

        Assert.Equal(["shared:widget", "shared:widget", "general:widget"], calls);
    }

    [Fact]
    public async Task Visit_Adapts_General_Subscribers_For_A_Value_Type_Event() {
        var shared = new Subscriber("general");
        using var provider = new ServiceCollection().AddSingleton<ISubscriber<IEvent>>(shared)
              .AddSingleton<ISubscriber<IEvent>>(shared).BuildServiceProvider();
        using var scope = provider.CreateScope();

        var calls = await MessageInvoker.VisitAsync<IEvent, List<string>>(
            new WidgetCounted("4"), new SubscriberVisitor<IEvent>(scope.ServiceProvider, default), default);

        Assert.Equal(["general:4"], calls);
    }

    [Fact]
    public async Task Visit_Resolves_Subscribers_Only_From_The_Current_Scope() {
        using var provider = new ServiceCollection().AddScoped<ScopeLabel>()
              .AddScoped<ISubscriber<WidgetRenamed>>(sp => new Subscriber(sp.GetRequiredService<ScopeLabel>().Value))
              .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        first.ServiceProvider.GetRequiredService<ScopeLabel>().Value = "first";
        second.ServiceProvider.GetRequiredService<ScopeLabel>().Value = "second";
        IEvent message = new WidgetRenamed("widget");

        var firstCalls = await MessageInvoker.VisitAsync<IEvent, List<string>>(
            message, new SubscriberVisitor<IEvent>(first.ServiceProvider, default), default);
        var secondCalls = await MessageInvoker.VisitAsync<IEvent, List<string>>(
            message, new SubscriberVisitor<IEvent>(second.ServiceProvider, default), default);

        Assert.Equal(["first:widget"], firstCalls);
        Assert.Equal(["second:widget"], secondCalls);
    }

    [Fact]
    public async Task Resolve_Enumerates_An_Identical_Contract_Only_Once() {
        using var provider = new ServiceCollection().AddTransient<ISubscriber<IEvent>>(_ => new Subscriber("general"))
              .BuildServiceProvider();
        using var scope = provider.CreateScope();
        var calls = new List<string>();
        var subscribers = MessageInvoker.Resolve<ISubscriber<IEvent>, ISubscriber<IEvent>>(
            scope.ServiceProvider, static subscriber => subscriber);

        await MessageInvoker.InvokeAsync<IEvent, ISubscriber<IEvent>>(
            new WidgetCounted("8"), subscribers, (subscriber, value, _) => subscriber.HandleAsync(value, calls), default);

        Assert.Equal(["general:8"], calls);
    }

    private interface IEvent
    {
        string Description { get; }
    }

    private abstract record BaseEvent(string Description) : IEvent;

    private sealed record WidgetRenamed(string Name) : BaseEvent(Name);

    private readonly record struct WidgetCounted(string Description) : IEvent;

    private interface ISubscriber<in T> where T : IEvent
    {
        Task HandleAsync(T message, List<string> calls);
    }

    private sealed record Subscriber(string Label) : ISubscriber<IEvent>
    {
        public Task HandleAsync(IEvent message, List<string> calls) {
            calls.Add($"{Label}:{message.Description}");
            return Task.CompletedTask;
        }
    }

    private sealed record Adapter<T>(ISubscriber<IEvent> Subscriber) : ISubscriber<T> where T : IEvent
    {
        public Task HandleAsync(T message, List<string> calls) => Subscriber.HandleAsync(message, calls);
    }

    private sealed class ScopeLabel
    {
        public string Value { get; set; } = string.Empty;
    }

    private sealed class SubscriberVisitor<TBase>(IServiceProvider services, CancellationToken expected)
        : IMessageVisitor<TBase, List<string>> where TBase : IEvent
    {
        public async Task<List<string>> VisitAsync<T>(T message, CancellationToken ct) where T : TBase {
            var subscribers = MessageInvoker.Resolve<ISubscriber<T>, ISubscriber<IEvent>>(services, static subscriber => {
                Assert.True(typeof(T).IsValueType);
                return new Adapter<T>(subscriber);
            });
            var calls = new List<string>();
            await MessageInvoker.InvokeAsync<T, ISubscriber<T>>(message, subscribers, (subscriber, value, token) => {
                Assert.Equal(expected, token);
                return subscriber.HandleAsync(value, calls);
            }, ct);
            return calls;
        }
    }
}
