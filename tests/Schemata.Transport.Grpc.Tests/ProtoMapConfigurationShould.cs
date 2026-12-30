using System.Collections.Generic;
using System.Linq;
using ProtoBuf.Meta;
using Schemata.Transport.Grpc.Proto;
using Xunit;

namespace Schemata.Transport.Grpc.Tests;

public sealed class ProtoMapConfigurationShould
{
    [Fact]
    public void Publish_String_Keyed_Dictionaries_As_Snake_Case_Maps() {
        var model = RuntimeTypeModel.Create();
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(LocalizedResource));

        var fields = model[typeof(LocalizedResource)].GetFields().OrderBy(field => field.Name).ToArray();
        Assert.Equal([("descriptions", true), ("display_names", true)], fields.Select(field => (field.Name, field.IsMap)));
    }

    public sealed class LocalizedResource
    {
        public Dictionary<string, string?>? DisplayNames { get; set; }

        public Dictionary<string, string?>? Descriptions { get; set; }
    }
}
