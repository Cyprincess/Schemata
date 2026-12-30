using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class EfCoreSourceWriteBackShould : SourceWriteBackShould, IClassFixture<EfCoreFlowFixture>
{
    public EfCoreSourceWriteBackShould(EfCoreFlowFixture fixture) : base(fixture) { }
}