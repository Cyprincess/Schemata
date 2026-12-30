using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Flow.Foundation.Integration.Tests.Fixtures;

public interface IFlowIntegrationFixture
{
    IServiceScope CreateScope();
}
