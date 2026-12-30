using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Mapping.Skeleton;
using Schemata.Mapping.TestSupport;
using Xunit;

namespace Schemata.Mapping.AutoMapper.Integration.Tests;

[Trait("Category", "Integration")]
public class AutoMapperMergeShould
{
    private static WebApplication CreateHost() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            schema.UseAutoMapper()
                  .Map<Source, Destination>(map => { map.For(d => d.Sex).From(s => s.Sex.ToString()); });
        });

        return builder.Build();
    }

    [Fact]
    public async Task Merge_NullSourceMember_PreservesDestinationValue() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();

        var source      = new Source { Age      = 31, Nickname = null };
        var destination = new Destination { Age = 1, Nickname  = "Kept" };

        mapper.Map(source, destination);

        Assert.Equal(31, destination.Age);
        Assert.Equal("Kept", destination.Nickname);
    }

    [Fact]
    public async Task Merge_BlankSourceMember_PreservesDestinationValue() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();

        var source      = new Source { Age      = 31, Nickname = "   " };
        var destination = new Destination { Age = 1, Nickname  = "Kept" };

        mapper.Map(source, destination);

        Assert.Equal("Kept", destination.Nickname);
    }

    [Fact]
    public async Task Merge_PopulatedSourceMember_Overwrites() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();

        var source      = new Source { Nickname      = "New" };
        var destination = new Destination { Nickname = "Old" };

        mapper.Map(source, destination);

        Assert.Equal("New", destination.Nickname);
    }

    [Fact]
    public async Task Merge_FieldList_StillClearsMaskedFields() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();

        var source      = new Source { Nickname      = null };
        var destination = new Destination { Nickname = "Old" };

        mapper.Map(source, destination, ["Nickname"]);

        Assert.Null(destination.Nickname);
    }

    [Fact]
    public async Task Map_NewInstance_Preserves_Initialized_Value_For_A_Null_Member() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();

        var source = new Source { Age = 31, Nickname = null };

        var result = mapper.Map<Source, Destination>(source);

        Assert.NotNull(result);
        Assert.Equal("unset", result.Nickname);
        Assert.Equal(31, result.Age);
    }
}
