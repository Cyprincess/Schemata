using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Mapping.Skeleton;
using Schemata.Mapping.TestSupport;
using Xunit;

namespace Schemata.Mapping.AutoMapper.Integration.Tests;

public class AutoMapperShould
{
    private static WebApplication CreateHost() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            schema.UseAutoMapper()
                  .Map<Source, Destination>(map => {
                       map.For(d => d.DisplayName)
                          .From(s => (s.Sex == Sex.Male ? "Mr." : "Ms.") + " " + s.Name);
                       map.For(d => d.Sex).From(s => s.Sex.ToString());
                       map.For(d => d.Grade).Ignore();
                   });
        });

        return builder.Build();
    }

    [Fact]
    public async Task Map_CustomConverter_AppliesTransformation() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();

        var male = new Source {
            Name  = "John",
            Age   = 30,
            Grade = 5,
            Sex   = Sex.Male,
        };

        var female = new Source {
            Name  = "Jane",
            Age   = 28,
            Grade = 3,
            Sex   = Sex.Female,
        };

        var maleResult   = mapper.Map<Source, Destination>(male);
        var femaleResult = mapper.Map<Source, Destination>(female);

        Assert.NotNull(maleResult);
        Assert.Equal("Mr. John", maleResult.DisplayName);
        Assert.Equal(nameof(Sex.Male), maleResult.Sex);

        Assert.NotNull(femaleResult);
        Assert.Equal("Ms. Jane", femaleResult.DisplayName);
        Assert.Equal(nameof(Sex.Female), femaleResult.Sex);
    }

    [Fact]
    public async Task Map_IgnoredField_YieldsDefault() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();

        var source = new Source {
            Name  = "Bob",
            Age   = 22,
            Grade = 12,
            Sex   = Sex.Male,
        };

        var result = mapper.Map<Source, Destination>(source);

        Assert.NotNull(result);
        Assert.Equal(0, result.Grade);
    }

}
