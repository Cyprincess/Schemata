using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Mapping.Mapster.Integration.Tests.Fixtures;
using Schemata.Mapping.Skeleton;
using Schemata.Mapping.TestSupport;
using Xunit;

namespace Schemata.Mapping.Mapster.Integration.Tests;

[Trait("Category", "Integration")]
public class MapsterRecordTargetShould
{
    private static WebApplication CreateHost() {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            schema.UseMapster()
                  .Map<RecordSource, RecordDestination>()
                  .Map<SourceProfile, DestinationProfile>();
        });

        return builder.Build();
    }

    private static RecordDestination Existing() {
        return new("Original", 0.1m, 5, true, ["keep"], "note");
    }

    [Fact]
    public async Task MaskedRecordUpdate_PopulatedDecimal_PersistsAndKeepsUnmasked() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new RecordSource("ignored", 0.2m, 9, false, ["new"], "changed");
        var destination = Existing();

        mapper.Map(source, destination, ["Rate"]);

        Assert.Equal(0.2m, destination.Rate);
        Assert.Equal("Original", destination.Description);
        Assert.Equal(5, destination.Count);
        Assert.True(destination.Active);
        Assert.Equal(new() { "keep" }, destination.Tags);
        Assert.Equal("note", destination.Note);
    }

    [Fact]
    public async Task MaskedRecordUpdate_PopulatedString_Persists() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new RecordSource("Updated", 0.2m, 9, false, ["new"], "changed");
        var destination = Existing();

        mapper.Map(source, destination, ["Description"]);

        Assert.Equal("Updated", destination.Description);
        Assert.Equal(0.1m, destination.Rate);
        Assert.Equal("note", destination.Note);
    }

    [Fact]
    public async Task MaskedRecordUpdate_PopulatedCollection_Persists() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new RecordSource("ignored", 0.2m, 9, false, ["a", "b"], "changed");
        var destination = Existing();

        mapper.Map(source, destination, ["Tags"]);

        Assert.Equal(new() { "a", "b" }, destination.Tags);
        Assert.Equal(0.1m, destination.Rate);
        Assert.Equal("Original", destination.Description);
    }

    [Fact]
    public async Task MaskedRecordUpdate_ExplicitFalse_ClearsMaskedField() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new RecordSource("ignored", 0.2m, 9, false, ["new"], "changed");
        var destination = Existing();

        mapper.Map(source, destination, ["Active"]);

        Assert.False(destination.Active);
        Assert.Equal(0.1m, destination.Rate);
    }

    [Fact]
    public async Task MaskedRecordUpdate_ExplicitZero_ClearsMaskedField() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new RecordSource("ignored", 0.2m, 0, false, ["new"], "changed");
        var destination = Existing();

        mapper.Map(source, destination, ["Count"]);

        Assert.Equal(0, destination.Count);
        Assert.Equal(0.1m, destination.Rate);
        Assert.True(destination.Active);
    }

    [Fact]
    public async Task MaskedRecordUpdate_ExplicitNull_ClearsMaskedField() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new RecordSource(null, 0.2m, 9, false, ["new"], "changed");
        var destination = Existing();

        mapper.Map(source, destination, ["Description"]);

        Assert.Null(destination.Description);
        Assert.Equal(0.1m, destination.Rate);
        Assert.Equal("note", destination.Note);
    }

    [Fact]
    public async Task MaskedClassUpdate_PopulatedString_WritesOnlyTheMaskedMember() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new SourceProfile { DisplayName = "Updated", Bio = "new", Locale = "fr" };
        var destination = new DestinationProfile { DisplayName = "Original", Bio = "old", Locale = "en" };

        mapper.Map(source, destination, ["DisplayName"]);

        Assert.Equal("Updated", destination.DisplayName);
        Assert.Equal("old", destination.Bio);
        Assert.Equal("en", destination.Locale);
    }

    [Fact]
    public async Task MaskedRecordUpdate_Every_Member_Replaces_The_Record_State() {
        await using var host = CreateHost();
        using var scope = host.Services.CreateScope();
        var mapper = scope.ServiceProvider.GetRequiredService<ISimpleMapper>();
        var source      = new RecordSource("Updated", 0.2m, 9, false, ["a", "b"], "changed");
        var destination = Existing();

        mapper.Map(source, destination, ["Description", "Rate", "Count", "Active", "Tags", "Note"]);

        Assert.Equal("Updated", destination.Description);
        Assert.Equal(0.2m, destination.Rate);
        Assert.Equal(9, destination.Count);
        Assert.False(destination.Active);
        Assert.Equal(new() { "a", "b" }, destination.Tags);
        Assert.Equal("changed", destination.Note);
    }
}
