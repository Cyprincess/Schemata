using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class EfCoreFlowIdempotencyShould : FlowIdempotencyShould, IClassFixture<EfCoreFlowFixture>
{
    public EfCoreFlowIdempotencyShould(EfCoreFlowFixture fixture) : base(fixture) { }
}