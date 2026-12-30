using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using Grpc.Core;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Transport.Grpc;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Insight.Grpc.Integration.Tests.Fixtures;
using Schemata.Insight.Grpc.Wire;
using Schemata.Insight.Integration.Tests.Fixtures;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;
using Xunit;
using Schemata.Common;

namespace Schemata.Insight.Grpc.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public sealed class CanonicalWireShould(WebAppFactory factory) : IClassFixture<WebAppFactory>
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Compute_Presence_Agrees_With_Descriptor_Client(bool ordered, bool computed) {

        var descriptor = factory.Services.GetServices<IGrpcServiceDescriptorContributor>()
            .SelectMany(contributor => contributor.GetServiceDescriptors(factory.Services))
            .Single(service => service.FullName == InsightGrpcMethods.ServiceName);
        var query = Assert.Single(descriptor.Methods);
        var sources = query.InputType.FindFieldByName("sources");
        var transformations = query.InputType.FindFieldByName("transformations");
        var source = Wire((sources.MessageType.FindFieldByName("name").FieldNumber, "buyers"),
            (sources.MessageType.FindFieldByName("alias").FieldNumber, "b"));
        var orderNumber = transformations.MessageType.FindFieldByName("order_by").FieldNumber;
        var order = Wire((orderNumber, "b.id desc"));
        var operations = new System.Collections.Generic.List<(int Number, object Value)>();
        if (computed) {
            var compute = transformations.MessageType.FindFieldByName("compute");
            var expression = compute.MessageType.FindFieldByName("expression");
            var value = Wire((expression.MessageType.FindFieldByName("source").FieldNumber, "b.id + 10"),
                (expression.MessageType.FindFieldByName("language").FieldNumber, "cel"));
            operations.Add((compute.FieldNumber, Wire((compute.MessageType.FindFieldByName("alias").FieldNumber, "derived"),
                (expression.FieldNumber, value))));
        }
        if (ordered) operations.Add((orderNumber, "b.id desc"));

        var request = computed && !ordered
            ? Wire((sources.FieldNumber, source), (transformations.FieldNumber, Wire(operations.ToArray())), (transformations.FieldNumber, order))
            : Wire((sources.FieldNumber, source), (transformations.FieldNumber, Wire(operations.ToArray())));
        using var channel = factory.CreateGrpcChannel();
        var method = new Method<byte[], QueryInsightGrpcResponse>(MethodType.Unary, descriptor.FullName, query.Name,
            new Marshaller<byte[]>(value => value, value => value), GrpcMarshallers.Create<QueryInsightGrpcResponse>(InsightGrpcMethods.Model));
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(), request);

        if (ordered == computed) {
            var error = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
            return;
        }

        var grpc = await call.ResponseAsync;
        Assert.Equal(new long?[] { 2L, 1L }, grpc.Rows.Select(row => row.Fields["id"].IntValue));

        if (computed) {
            Assert.Equal(new long?[] { 12L, 11L }, grpc.Rows.Select(row => row.Fields["derived"].IntValue));
        }
    }

    private static byte[] Wire(params (int Number, object Value)[] fields) {
        using var buffer = new MemoryStream();
        using (var stream = new CodedOutputStream(buffer, true)) {
            foreach (var (number, value) in fields) {
                stream.WriteTag(number, WireFormat.WireType.LengthDelimited);
                if (value is string text) stream.WriteString(text);
                else stream.WriteBytes(ByteString.CopyFrom((byte[])value));
            }
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task Empty_Group_Produces_One_Empty_Row_On_Grpc() {
        using var channel = factory.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Transformations = [new() { GroupBy = new() }],
        });
        Assert.Empty(Assert.Single((await call.ResponseAsync).Rows).Fields);
    }

    [Fact]
    public async Task Grouped_Map_Keys_Keep_Ordinary_Dotted_Traversal_And_Sorted_Values() {
        using var channel = factory.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "b", Name = "buyers" }], Selections = { new() {
                Field = "b.orders", Alias = "orders", Transformations = [
                    new() { GroupBy = new() { Keys = ["o.meta"] } },
                    new() { OrderBy = "meta.code asc" },
                ], Selections = [new() { Field = "o.meta", Alias = "meta" }, new() { Field = "meta.code", Alias = "code" }],
            }, new() { Field = "b.id", Alias = "id" } },
        });
        var response = await call.ResponseAsync;
        Assert.Equal(new long?[] { 1, 2 }, response.Rows.Select(row => row.Fields["id"].IntValue).OrderBy(id => id));
        Assert.All(response.Rows, row => {
            var children = row.Fields["orders"].ListValue!.Values;
            Assert.Equal(new[] { "A", "Z" }, children.Select(child => child.StructValue!.Fields["code"].StringValue));
            Assert.Equal(new[] { "A", "Z" }, children.Select(child => child.StructValue!.Fields["meta"].StructValue!.Fields["code"].StringValue));
        });
    }

    [Fact]
    public async Task Group_Output_Named_As_Qualifier_Remains_A_Bare_Scalar_And_Qualified_Field() {
        using var channel = factory.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "b", Name = "buyers" }], Selections = { new() {
                Field = "b.orders", Alias = "orders", Transformations = [
                    new() { GroupBy = new() { Keys = ["o.status"], Aggregations = [new() { Field = "o.amount", Function = AggregationFunction.Sum, Alias = "o" }] } },
                    new() { Filter = new() { Source = "o.o > 0.0 && o > 0.0", Language = "cel" } },
                    new() { OrderBy = "o.o desc" },
                    new() { Compute = [new() { Expression = new() { Source = "o.o + o", Language = "cel" }, Alias = "sum" }] },
                ], Selections = [new() { Field = "o.o", Alias = "qualified" }, new() { Field = "o", Alias = "bare" },
                    new() { Alias = "expression", Expression = new() { Source = "o", Language = "cel" } }, new() { Field = "sum" },
                    new() { Alias = "local", Expression = new() { Source = "[{'o':7}].map(o, o.o)[0]", Language = "cel" } }],
            }, new() { Field = "b.id", Alias = "id" } },
        });
        var response = await call.ResponseAsync;
        Assert.Equal(new long?[] { 1, 2 }, response.Rows.Select(row => row.Fields["id"].IntValue).OrderBy(id => id));
        Assert.All(response.Rows, row => {
            var fields = Assert.Single(row.Fields["orders"].ListValue!.Values).StructValue!.Fields;
            Assert.Equal(300d, fields["qualified"].NumberValue);
            Assert.Equal(300d, fields["bare"].NumberValue);
            Assert.Equal(300d, DynamicValueMapper.FromDynamic(fields["expression"]));
            Assert.Equal(600d, DynamicValueMapper.FromDynamic(fields["sum"]));
            Assert.Equal(7L, DynamicValueMapper.FromDynamic(fields["local"]));
        });
    }

    [Fact]
    public async Task Declared_Source_Alias_And_Grouped_Expressions_Keep_Their_Public_Bindings() {
        using var channel = factory.CreateGrpcChannel();
        using var collision = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "full_name", Name = "buyers" }],
            Selections = { new() { Field = "full_name.id", Alias = "id" },
                new() { Alias = "computed", Expression = new() { Source = "full_name.id + 1", Language = "cel" } } },
        });
        var projected = await collision.ResponseAsync;
        Assert.Equal(FieldType.Int64, projected.Schema.Single(field => field.Name == "id").Type);
        Assert.Equal(new (long?, long?)[] { (1L, 2L), (2L, 3L) }, projected.Rows.OrderBy(row => row.Fields["id"].IntValue)
            .Select(row => (row.Fields["id"].IntValue, row.Fields["computed"].IntValue)));
        Assert.All(projected.Rows, row => Assert.Null(row.Fields["id"].TypeLabel));
        using var groupedCall = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "b", Name = "buyers" }], Selections = { new() {
                Field = "b.orders", Alias = "orders", Transformations = [
                    new() { GroupBy = new() { Keys = ["o.status"], Aggregations = [new() { Field = "o.amount", Function = AggregationFunction.Sum, Alias = "amount" }] } },
                    new() { Filter = new() { Source = "o.amount > 0.0", Language = "cel" } },
                    new() { OrderBy = "o.amount desc" },
                    new() { Compute = [new() { Expression = new() { Source = "o.amount * 2.0", Language = "cel" }, Alias = "doubled" }] },
                ], Selections = [new() { Field = "o.amount" }, new() { Field = "doubled" },
                    new() { Alias = "observed", Expression = new() { Source = "o.amount + 1.0", Language = "cel" } }],
            }, new() { Field = "b.id", Alias = "id" } },
        });
        var grouped = await groupedCall.ResponseAsync;
        Assert.Equal(new long?[] { 1, 2 }, grouped.Rows.Select(row => row.Fields["id"].IntValue).OrderBy(id => id));
        Assert.Equal(FieldType.Double, grouped.Schema.Single(field => field.Name == "orders").Children.Single(field => field.Name == "amount").Type);
        Assert.All(grouped.Rows, row => {
            var values = Assert.Single(row.Fields["orders"].ListValue!.Values).StructValue!.Fields;
            Assert.Equal(300d, values["amount"].NumberValue);
            Assert.Equal(600d, DynamicValueMapper.FromDynamic(values["doubled"]));
            Assert.Equal(301d, DynamicValueMapper.FromDynamic(values["observed"]));
        });
    }

    [Fact]
    public async Task Grpc_Alias_Collision_And_Nested_Group_Return_Selected_Output_Types() {
        using var channel = factory.CreateGrpcChannel();
        using var aliasCall = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Selections = { new() { Field = "b.id", Alias = "full_name" },
                new() { Alias = "computed", Expression = new() { Source = "b.id + 1", Language = "cel" } } },
        });
        var aliased = await aliasCall.ResponseAsync;
        Assert.Equal(FieldType.Int64, aliased.Schema.Single(field => field.Name == "full_name").Type);
        Assert.Equal(new (long?, long?)[] { (1L, 2L), (2L, 3L) }, aliased.Rows.OrderBy(row => row.Fields["full_name"].IntValue)
            .Select(row => (row.Fields["full_name"].IntValue, row.Fields["computed"].IntValue)));
        using var nestedCall = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "b", Name = "buyers" }],
            Selections = { new() { Field = "b.orders", Alias = "orders",
                Transformations = [new() { GroupBy = new() {
                    Keys = ["o.status"], Aggregations = [new() { Field = "o.amount", Function = AggregationFunction.Sum, Alias = "amount" }],
                } }],
                Selections = [new() { Field = "o.amount" }],
            }, new() { Field = "b.id", Alias = "id" } },
        });
        var nested = await nestedCall.ResponseAsync;
        Assert.Equal(new long?[] { 1, 2 }, nested.Rows.Select(row => row.Fields["id"].IntValue).OrderBy(id => id));
        Assert.Equal(FieldType.Double, nested.Schema.Single(field => field.Name == "orders").Children.Single().Type);
        Assert.All(nested.Rows, row => Assert.Equal(300d, Assert.Single(row.Fields["orders"].ListValue!.Values).StructValue!.Fields["amount"].NumberValue));
    }

    [Fact]
    public async Task Public_Group_And_Dynamic_Precision_Leaves_Retain_Each_Value_Kind() {
        using var channel = factory.CreateGrpcChannel();
        var request = new QueryInsightRequest { Sources = [new() { Alias = "v", Name = "values" }],
            Transformations = {
                new() { Compute = [new() { Expression = new() { Source = "v.id == 1 ? 1 : '1'", Language = "cel" }, Alias = "key" }] },
                new() { GroupBy = new() { Keys = ["key"], Aggregations = [new() { Field = "*", Function = AggregationFunction.Count, Alias = "count" }] } },
            }, Selections = { new() { Field = "key" }, new() { Field = "count" } } };
        using var groupedCall = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), request);
        var grouped = await groupedCall.ResponseAsync;
        Assert.Equal(FieldType.Dynamic, grouped.Schema.Single(field => field.Name == "key").Type);
        Assert.Equal(2, grouped.Rows.Count);
        Assert.Contains(grouped.Rows, row => Equals(1L, DynamicValueMapper.FromDynamic(row.Fields["key"])));
        Assert.Contains(grouped.Rows, row => Equals("1", DynamicValueMapper.FromDynamic(row.Fields["key"])));
        Assert.All(grouped.Rows, row => Assert.Equal(1L, row.Fields["count"].IntValue));
        var expected = ValueQuery.From(1);
        foreach (var (name, value) in new (string, object)[] { ("precise", expected.Precise), ("unsigned", expected.Unsigned),
                     ("blob", expected.Blob), ("timestamp", expected.Timestamp), ("offset", expected.Offset), ("identifier", expected.Identifier),
                     ("duration", expected.Duration), ("character", expected.Character), ("flag", expected.Flag), ("number", expected.Number) }) {
            var projected = new QueryInsightRequest { Sources = [new() { Alias = "v", Name = "values" }],
                Selections = { new() { Field = "v.id", Alias = "id" }, new() { Alias = "value", Expression = new() { Source = "v." + name, Language = "cel" } } } };
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), projected);
            var response = await call.ResponseAsync;
            var leaf = response.Rows.Single(row => row.Fields["id"].IntValue == 1).Fields["value"];
            Assert.Equal(ScalarValue.Kind(value.GetType()), leaf.TypeLabel);
            var restored = DynamicValueMapper.FromDynamic(leaf);
            if (value is byte[] bytes) Assert.Equal(bytes, Assert.IsType<byte[]>(restored));
            else Assert.Equal(value, restored);
        }
    }

    [Fact]
    public async Task Query_RepositoryValues_RoundTrips_Grpc_Without_Precision_Loss() {
        using var channel = factory.CreateGrpcChannel();
        var descriptor = factory.Services.GetServices<IGrpcServiceDescriptorContributor>()
            .SelectMany(contributor => contributor.GetServiceDescriptors(factory.Services))
            .Single(service => service.FullName == InsightGrpcMethods.ServiceName);
        var query = Assert.Single(descriptor.Methods);
        var method = new Method<QueryInsightRequest, QueryInsightGrpcResponse>(MethodType.Unary,
            query.Service.FullName, query.Name,
            GrpcMarshallers.Create<QueryInsightRequest>(InsightGrpcMethods.Model),
            GrpcMarshallers.Create<QueryInsightGrpcResponse>(InsightGrpcMethods.Model));
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(method, null, new(),
            new() { Sources = [new() { Alias = "v", Name = "values" }] });
        var rowsType = query.OutputType.FindFieldByName("Rows").MessageType;
        Assert.True(rowsType.FindFieldByName("Fields").IsMap);
        var valueType = rowsType.FindFieldByName("Fields").MessageType.FindFieldByName("value").MessageType;
        Assert.True(valueType.FindFieldByName("IntValue").HasPresence);
        Assert.Equal(Google.Protobuf.Reflection.FieldType.Message, valueType.FindFieldByName("ListValue").FieldType);
        var grpc = await call.ResponseAsync;
        var row = grpc.Rows.Single(r => r.Fields["id"].IntValue == 1);
        var wire = row.Fields;
        var expected = ValueQuery.From(1);
        var schema = grpc.Schema.ToDictionary(f => f.Name);
        Assert.Equal(FieldType.UInt64, schema["unsigned"].Type);
        Assert.Equal("18446744073709551615", wire["unsigned"].StringValue);
        Assert.Equal(expected.Unsigned, ulong.Parse(wire["unsigned"].StringValue!, CultureInfo.InvariantCulture));
        Assert.Equal((long?)long.MaxValue, grpc.Rows.Single(r => r.Fields["id"].IntValue == 2).Fields["unsigned"].IntValue);
        Assert.Equal(FieldType.Decimal, schema["precise"].Type);
        Assert.Equal(expected.Precise, decimal.Parse(wire["precise"].StringValue!, CultureInfo.InvariantCulture));
        Assert.Equal(FieldType.Bytes, schema["blob"].Type);
        Assert.Equal(expected.Blob, Convert.FromBase64String(wire["blob"].StringValue!));
        Assert.Equal(FieldType.Guid, schema["identifier"].Type);
        Assert.Equal(expected.Identifier, Guid.ParseExact(wire["identifier"].StringValue!, "D"));
        Assert.Equal(FieldType.Timestamp, schema["timestamp"].Type);
        Assert.Equal(expected.Timestamp, DateTime.ParseExact(wire["timestamp"].StringValue!, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        Assert.Equal(FieldType.DateTimeOffset, schema["offset"].Type);
        var offset = DateTimeOffset.ParseExact(wire["offset"].StringValue!, "O", CultureInfo.InvariantCulture);
        Assert.Equal(expected.Offset.Ticks, offset.Ticks);
        Assert.Equal(expected.Offset.Offset, offset.Offset);
        Assert.Equal(FieldType.Duration, schema["duration"].Type);
        Assert.Equal(expected.Duration, TimeSpan.ParseExact(wire["duration"].StringValue!, "c", CultureInfo.InvariantCulture));
        Assert.Equal(FieldType.Enum, schema["kind"].Type);
        Assert.Equal("Ready", wire["kind"].StringValue);
        Assert.Equal(FieldType.Char, schema["character"].Type);
        Assert.Equal("λ", wire["character"].StringValue);
        Assert.Equal(true, wire["flag"].BoolValue);
        Assert.Equal(1.25, wire["number"].NumberValue);
        Assert.Equal((long?)long.MinValue, wire["signed"].IntValue);
        Assert.Equal((long?)uint.MaxValue, wire["positive"].IntValue);
        Assert.Equal((long?)sbyte.MinValue, wire["small_signed"].IntValue);
        Assert.Equal((long?)ushort.MaxValue, wire["small_unsigned"].IntValue);
        Assert.Equal((long?)short.MinValue, wire["short"].IntValue);
        Assert.Equal((long?)byte.MaxValue, wire["byte"].IntValue);
        Assert.Equal(-1.5, wire["float"].NumberValue);
        Assert.True(wire["missing"].NullValue);
        Assert.Equal(FieldType.Map, schema["amounts"].Type);
        Assert.Equal(FieldType.Decimal, schema["amounts"].Children.Single().Element!.Type);
        var amounts = wire["amounts"].StructValue!.Fields["exact"].ListValue!.Values;
        Assert.True(amounts[0].NullValue);
        Assert.Equal(expected.Precise, decimal.Parse(amounts[1].StringValue!, CultureInfo.InvariantCulture));
        Assert.True(schema["sequences"].IsList);
        Assert.True(schema["sequences"].Element!.IsList);
        Assert.Equal(FieldType.UInt64, schema["sequences"].Element!.Element!.Type);
        var sequence = wire["sequences"].ListValue!.Values[0].ListValue!.Values;
        Assert.True(sequence[0].NullValue);
        Assert.Equal(expected.Unsigned, ulong.Parse(sequence[1].StringValue!, CultureInfo.InvariantCulture));
        Assert.NotNull(wire["empty_list"].ListValue);
        Assert.Empty(wire["empty_list"].ListValue!.Values);
        Assert.False(wire["empty_list"].NullValue);
        Assert.NotNull(wire["empty_map"].StructValue);
        Assert.Empty(wire["empty_map"].StructValue!.Fields);
    }

    [Theory]
    [InlineData("en-US", "Unknown resource 'missing'.")]
    [InlineData("fr", "Ressource 'missing' inconnue.")]
    public async Task Query_UnknownSource_PreservesCanonicalReasonMetadataAndLocalizationOver_Grpc(string locale, string localized) {
        using var channel = factory.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null,
            new(headers: new() { { "accept-language", locale } }), new() { Sources = [new() { Alias = "x", Name = "missing" }] });
        var failure = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
        Assert.Equal(StatusCode.NotFound, failure.StatusCode);
        var status = Google.Rpc.Status.Parser.ParseFrom(failure.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.Equal("Unknown resource 'missing'.", status.Message);
        var rpcInfo = status.Details.Single(d => d.Is(ErrorInfo.Descriptor)).Unpack<ErrorInfo>();
        Assert.Equal("UNKNOWN_SOURCE_NAME", rpcInfo.Reason);
        Assert.Equal("schemata.insight", rpcInfo.Domain);
        Assert.Equal("missing", rpcInfo.Metadata["name"]);
        Assert.Equal(localized, status.Details.Single(d => d.Is(LocalizedMessage.Descriptor)).Unpack<LocalizedMessage>().Message);
    }

    [Fact]
    public async Task Query_DuplicateAlias_PreservesInvalidArgumentReasonAndArgumentsOver_Grpc() {
        using var channel = factory.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(), new() {
            Sources = [new() { Alias = "v", Name = "values" }, new() { Alias = "v", Name = "buyers" }],
        });
        var failure = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, failure.StatusCode);
        var status = Google.Rpc.Status.Parser.ParseFrom(failure.Trailers.GetValueBytes("grpc-status-details-bin"));
        var rpcInfo = status.Details.Single(d => d.Is(ErrorInfo.Descriptor)).Unpack<ErrorInfo>();
        Assert.Equal("INVALID_ARGUMENT", rpcInfo.Reason);
        Assert.Equal("v", rpcInfo.Metadata["alias"]);
        Assert.Equal("Duplicate source alias 'v'.", status.Message);
    }


    [Fact]
    public async Task Query_UnsupportedTopLevelTransform_Is_Unimplemented() {
        using var channel = factory.CreateGrpcChannel();
        using var call = channel.CreateCallInvoker().AsyncUnaryCall(InsightGrpcMethods.Query, null, new(),
            new() { Sources = [new() { Alias = "v", Name = "values" }], Transformations = { new() { Top = 1 } } });
        var error = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
        Assert.Equal(StatusCode.Unimplemented, error.StatusCode);
        var status = Google.Rpc.Status.Parser.ParseFrom(error.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.Equal("UNIMPLEMENTED", status.Details.Single(d => d.Is(ErrorInfo.Descriptor)).Unpack<ErrorInfo>().Reason);
    }

    [Theory]
    [InlineData(InsightGrpcDispatchMode.Default)]
    [InlineData(InsightGrpcDispatchMode.RabbitMqAfter)]
    public async Task Preserves_Nested_Value_Types_Fields_And_Precision_Over_Grpc_Across_Hosts(
        InsightGrpcDispatchMode dispatchMode
    ) {
        var remoteFactory = new WebAppFactory().WithDispatchMode(dispatchMode);
        await remoteFactory.RunAsync(async unusedToken => {
            using var channel       = remoteFactory.CreateGrpcChannel();
            using var call = channel.CreateCallInvoker().AsyncUnaryCall(
                InsightGrpcMethods.Query,
                null,
                new(),
                new() { Sources = [new() { Alias = "v", Name = "values" }] });

            var grpc = await call.ResponseAsync;

            var expected = ValueQuery.From(1);
            var row      = grpc.Rows.Single(r => r.Fields["id"].IntValue == 1);
            var wire     = row.Fields;
            var schema   = grpc.Schema.ToDictionary(f => f.Name);

            Assert.Equal(FieldType.UInt64, schema["unsigned"].Type);
            Assert.Equal(expected.Unsigned, ulong.Parse(wire["unsigned"].StringValue!, CultureInfo.InvariantCulture));
            Assert.Equal(FieldType.Decimal, schema["precise"].Type);
            Assert.Equal(expected.Precise, decimal.Parse(wire["precise"].StringValue!, CultureInfo.InvariantCulture));
            Assert.Equal(expected.Blob, Convert.FromBase64String(wire["blob"].StringValue!));
            Assert.Equal(expected.Identifier, Guid.ParseExact(wire["identifier"].StringValue!, "D"));
            Assert.Equal(expected.Timestamp, DateTime.ParseExact(wire["timestamp"].StringValue!, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            Assert.Equal(expected.Duration, TimeSpan.ParseExact(wire["duration"].StringValue!, "c", CultureInfo.InvariantCulture));
            Assert.True(wire["missing"].NullValue);

            var amounts = wire["amounts"].StructValue!.Fields["exact"].ListValue!.Values;
            Assert.True(amounts[0].NullValue);
            Assert.Equal(expected.Precise, decimal.Parse(amounts[1].StringValue!, CultureInfo.InvariantCulture));

            var sequence = wire["sequences"].ListValue!.Values[0].ListValue!.Values;
            Assert.True(sequence[0].NullValue);
            Assert.Equal(expected.Unsigned, ulong.Parse(sequence[1].StringValue!, CultureInfo.InvariantCulture));

            Assert.NotNull(wire["empty_list"].ListValue);
            Assert.Empty(wire["empty_list"].ListValue!.Values);
            Assert.NotNull(wire["empty_map"].StructValue);
            Assert.Empty(wire["empty_map"].StructValue!.Fields);

            if (remoteFactory.IsRemote) {
                Assert.Single(remoteFactory.Broker!.Requests);
            }
        });
    }
}
