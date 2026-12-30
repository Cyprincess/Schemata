using System;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using System.Threading.Tasks;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Foundation;
using Schemata.Tests.Shared.Resources;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

public class SchemataResourceFeatureMappingShould
{
    [Fact]
    public async Task Declares_A_Resource_Without_Mapping_But_Executing_Create_Requires_It() {
        using var app   = BuildHostWithoutMappingProvider();
        using var scope = app.Services.CreateScope();

        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher
            .SendAsync<CreateResourceRequest<Student, Student, Student>, CreateResultBase<Student>>(
                new(new() { FullName = "Requires mapping" }, null)));

        Assert.Contains("ISimpleMapper", ex.Message, StringComparison.Ordinal);
    }

    private static WebApplication BuildHostWithoutMappingProvider() {
        var builder = WebApplication.CreateBuilder();

        builder.UseSchemata(schema => {
            var resource = schema.UseResource();
            resource.Use<Student>();
            schema.Services.AddScoped(_ => Mock.Of<IRepository<Student>>());
        });

        return builder.Build();
    }
}
