using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Core.Building;
using Schemata.Scheduling.Skeleton;
using Schemata.Tests.Shared.Resources;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

public class PurgeJobKeyResolverShould
{
    [Fact]
    public void Standalone_Resource_Registration_Resolves_A_Persisted_Purge_Key() {
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(TrashStudent)), []);
        var services = new ServiceCollection();
        services.AddSingleton(registry);
        services.AddSchemataResources();
        using var provider = services.BuildServiceProvider();

        var jobs = provider.GetServices<IScheduledJobKeyResolver>();

        Assert.Equal(typeof(PurgeJob<TrashStudent>), Assert.Single(jobs.Select(job => job.ResolveType("purge:trashStudents")).OfType<System.Type>()));
    }
}
