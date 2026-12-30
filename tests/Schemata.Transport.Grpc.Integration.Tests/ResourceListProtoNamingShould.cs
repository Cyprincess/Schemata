using System.Linq;
using ProtoBuf.Meta;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Transport.Grpc.Proto;
using Xunit;

namespace Schemata.Transport.Grpc.Integration.Tests;

public class ResourceListProtoNamingShould
{
    [Fact]
    public void Shared_Summary_Uses_Each_Entity_Name_In_The_Proto_Contract() {
        var model = RuntimeTypeModel.Create();
        SchemataProtoModelConfigurator.ConfigureListTypes(model, [(typeof(Store), typeof(Summary)), (typeof(Person), typeof(Summary))]);
        Assert.Equal("shops", model[typeof(ListResultBase<Store, Summary>)].GetFields().Single(f => f.FieldNumber == 1).Name);
        Assert.Equal("people", model[typeof(ListResultBase<Person, Summary>)].GetFields().Single(f => f.FieldNumber == 1).Name);

        var store = (ListResultBase<Store, Summary>)model.DeepClone(new ListResultBase<Store, Summary> { Entities = [new() { Label = "store" }] });
        var person = (ListResultBase<Person, Summary>)model.DeepClone(new ListResultBase<Person, Summary> { Entities = [new() { Label = "person" }] });
        Assert.Equal("store", Assert.Single(store.Entities!).Label);
        Assert.Equal("person", Assert.Single(person.Entities!).Label);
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
