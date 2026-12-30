using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Xunit;

namespace Schemata.Core.Integration.Tests;

public sealed class DefaultResourceTypeResolverShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Resolve_A_Registered_Type_With_Or_Without_A_Host_Callback(bool configure) {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        var environment = Mock.Of<IWebHostEnvironment>();
        if (configure) {
            services.AddSchemata(configuration, environment, builder => RegisterStudent(ResourceRegistry.GetOrAdd(builder.Options, builder.Services)));
        } else {
            services.AddSchemata(configuration, environment);
        }

        using var provider = services.BuildServiceProvider();
        if (!configure) {
            RegisterStudent(provider.GetRequiredService<ResourceRegistry>());
        }

        Assert.Equal(typeof(Student), provider.GetRequiredService<IResourceTypeResolver>().Resolve("students/xyz"));
    }

    private static void RegisterStudent(ResourceRegistry registry) => registry.Add(new(typeof(Student)), []);

    [CanonicalName("students/{student}")]
    private sealed class Student;
}
