using Schemata.Flow.Skeleton.Models;

namespace Schemata.Flow.Foundation.Integration.Tests.Fixtures;

internal static class BridgeDefinitionHelpers
{
    internal static TimerDefinition Timer(string name) {
        return new() {
            Name           = name,
            TimerType      = TimerType.Duration,
            TimeExpression = "PT1M",
        };
    }
}