using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Xunit;

namespace Schemata.Transport.Http.Integration.Tests;

public class ResourceListJsonNamingShould
{
    [Fact]
    public void Shared_Summary_Uses_Each_Entity_Name_In_Json() {
        var services = new ServiceCollection();
        services.AddSchemataJsonSerializer(_ => { });
        services.AddSchemataJsonTraits();
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var stores = new ListResultBase<Store, Summary> { Entities = [new() { Label = "store" }] };
        var people = new ListResultBase<Person, Summary> { Entities = [new() { Label = "person" }] };

        using var storeJson = JsonDocument.Parse(JsonSerializer.Serialize(stores, options));
        using var personJson = JsonDocument.Parse(JsonSerializer.Serialize(people, options));
        Assert.Equal("store", Assert.Single(storeJson.RootElement.GetProperty("shops").EnumerateArray()).GetProperty("label").GetString());
        Assert.Equal("person", Assert.Single(personJson.RootElement.GetProperty("people").EnumerateArray()).GetProperty("label").GetString());
        Assert.False(storeJson.RootElement.TryGetProperty("wrong", out _));
        Assert.False(personJson.RootElement.TryGetProperty("shops", out _));
    }

    [CanonicalName("shops/{shop}")]
    private sealed class Store;

    private sealed class Person;

    [CanonicalName("wrong/{wrong}")]
    public sealed class Summary
    {
        public string? Label { get; set; }
    }
}
