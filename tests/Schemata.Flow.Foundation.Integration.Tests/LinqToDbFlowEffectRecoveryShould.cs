using System;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Schemata.Flow.Skeleton.Observers;

namespace Schemata.Flow.Foundation.Integration.Tests;

public sealed class LinqToDbFlowEffectRecoveryShould : FlowEffectRecoveryShould
{
    protected override IFlowIntegrationFixture CreateFixture(FakeExternalSystem external, Action<IServiceCollection>? configure = null) {
        return new LinqToDbFlowFixture { ConfigureServices = services => {
            services.AddSingleton(external);
            services.AddSingleton<IFlowTransitionAdvisor>(new CrashAfterCallAdvisor(external));
            configure?.Invoke(services);
        } };
    }
}
