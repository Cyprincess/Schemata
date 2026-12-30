using Schemata.Flow.Foundation.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Flow.Foundation.Integration.Tests;

[Trait("Category", "Integration")]
public sealed class LinqToDbSourceWriteBackShould : SourceWriteBackShould, IClassFixture<LinqToDbFlowFixture>
{
    public LinqToDbSourceWriteBackShould(LinqToDbFlowFixture fixture) : base(fixture) { }
}