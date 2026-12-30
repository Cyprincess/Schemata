using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Transport.Grpc.Proto;
using Xunit;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;

namespace Schemata.Transport.Grpc.Integration.Tests;

public class ProtoModelGraphShould
{
    [Fact]
    public void Configures_Cyclic_Wire_Types_Without_Freezing_Model() {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;

        SchemataProtoModelConfigurator.ConfigureType(model, typeof(QueryInsightRequest));

        AssertNestedSelection(model);
    }

    [Fact]
    public void Configures_Same_Wire_Type_Graph_Twice() {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;

        SchemataProtoModelConfigurator.ConfigureType(model, typeof(QueryInsightRequest));
        SchemataProtoModelConfigurator.ConfigureType(model, typeof(QueryInsightRequest));

        AssertNestedSelection(model);
    }

    [Fact]
    public async Task Configures_Concurrent_Wire_Type_Graphs_Without_Duplicate_Type() {
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        using var ready = new CountdownEvent(2);
        using var start = new ManualResetEventSlim();

        var first  = Configure();
        var second = Configure();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try {
            ready.Wait(budget.Token);
        } finally {
            start.Set();
        }
        await Task.WhenAll(first, second).WaitAsync(budget.Token);

        AssertNestedSelection(model);
        return;

        Task Configure() {
            return Task.Run(() => {
                ready.Signal();
                start.Wait();
                SchemataProtoModelConfigurator.ConfigureType(model, typeof(QueryInsightRequest));
            });
        }
    }

    [Fact]
    public void Allocates_Base_Class_Tags_Before_Derived_Properties_And_Honors_Explicit_ProtoMember() {
        var baseModel = RuntimeTypeModel.Create();
        baseModel.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        SchemataProtoModelConfigurator.ConfigureType(baseModel, typeof(BaseWireDto));

        var derivedModel = RuntimeTypeModel.Create();
        derivedModel.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        derivedModel.AutoAddMissingTypes = false;
        SchemataProtoModelConfigurator.ConfigureType(derivedModel, typeof(DerivedWireDto));

        var baseFields    = baseModel[typeof(BaseWireDto)].GetFields().ToDictionary(f => f.Member.Name, f => f.FieldNumber);
        var derivedFields = derivedModel[typeof(DerivedWireDto)].GetFields().ToDictionary(f => f.Member.Name, f => f.FieldNumber);

        Assert.Equal(baseFields[nameof(BaseWireDto.Zeta)], derivedFields[nameof(BaseWireDto.Zeta)]);
        Assert.Equal(baseFields[nameof(BaseWireDto.Alpha)], derivedFields[nameof(BaseWireDto.Alpha)]);
        Assert.Equal(10, derivedFields[nameof(DerivedWireDto.Pinned)]);
        Assert.True(derivedFields[nameof(DerivedWireDto.AaaExtra)] > baseFields.Values.Max());
    }

    private static void AssertNestedSelection(RuntimeTypeModel model) {
        using var payload = new MemoryStream();
        model.Serialize(payload, new QueryInsightRequest {
            Selections = [new SelectionSpec { Field = "orders", Selections = [new SelectionSpec { Field = "total", Alias = "amount" }] }],
        });
        payload.Position = 0;
        var query = model.Deserialize<QueryInsightRequest>(payload);
        var parent = Assert.Single(query.Selections);
        Assert.Equal("orders", parent.Field);
        var child = Assert.Single(parent.Selections);
        Assert.Equal("total", child.Field);
        Assert.Equal("amount", child.Alias);
    }

    private class BaseWireDto
    {
        public string? Zeta { get; set; }
        public int Alpha { get; set; }
    }

    [ProtoContract]
    private sealed class DerivedWireDto : BaseWireDto
    {
        public string? AaaExtra { get; set; }

        [ProtoMember(10)]
        public string? Pinned { get; set; }
    }
}
