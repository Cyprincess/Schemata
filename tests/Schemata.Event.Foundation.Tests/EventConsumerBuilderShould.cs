using Microsoft.Extensions.DependencyInjection;
using Schemata.Event.Foundation.Builders;
using Schemata.Event.Skeleton;
using Xunit;

namespace Schemata.Event.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class EventConsumerBuilderShould
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfigureScope_Freezes_Dynamic_Kinds_Independently_Of_Call_Order_And_Does_Not_Merge_Across_Builders(bool scopeFirst) {
        var services = new ServiceCollection();
        var builder  = new EventBuilder(services);
        EventConsumptionScope? first  = null;
        EventConsumptionScope? second = null;

        builder.UseConsumer(c => {
            if (scopeFirst) {
                c.ConfigureScope("scope-a", scope => first = scope).MatchDynamic("flow");
            } else {
                c.MatchDynamic("flow").ConfigureScope("scope-a", scope => first = scope);
            }
        });

        builder.UseConsumer(c => c.ConfigureScope("scope-b", scope => second = scope));

        Assert.NotNull(first);
        Assert.Equal("scope-a", first.Name);
        Assert.Contains("flow", first.SubscriptionKinds);
        Assert.DoesNotContain("FLOW", first.SubscriptionKinds);

        Assert.NotNull(second);
        Assert.Equal("scope-b", second.Name);
        Assert.Empty(second.SubscriptionKinds);
    }
}
