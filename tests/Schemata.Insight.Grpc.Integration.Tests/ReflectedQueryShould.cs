using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Google.Protobuf.Reflection;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Expressions.Cel;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Insight.Skeleton;
using Schemata.Tests.Fixtures;
using Xunit;

namespace Schemata.Insight.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ReflectedQueryShould
{
    [Fact]
    public async Task Invoke_Reflected_Query_With_Exact_Typed_And_Dynamic_Values() {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing", ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        var connectionString = $"Data Source=reflection-{Guid.NewGuid():n};Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        var amounts = new Dictionary<string, decimal?> { ["exact"] = 7922816251426433759354395033.5m };
        builder.UseSchemata(schema => {
            schema.UseInsight(insight => insight.UseCel().AddRepositorySource<Entry, ValueRow>("values", entry => new ValueRow {
                Unsigned = ulong.MaxValue, Precise = 7922816251426433759354395033.5m,
                Empty = Array.Empty<int>(), Map = amounts,
            }).AddSourceDriver<RepositoryDriver>(RepositoryDriver.DriverName)).MapGrpc();
            schema.Services.AddDbContextFactory<ReflectionDb>(options => options.UseSqlite(connectionString).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            schema.Services.AddRepository<Entry, EfCoreRepository<ReflectionDb, Entry>>();
        });
        await using var app = builder.Build();
        await using (var scope = app.Services.CreateAsyncScope()) {
            var db = scope.ServiceProvider.GetRequiredService<ReflectionDb>();
            await db.Database.EnsureCreatedAsync();
            db.Entries.Add(new() { Uid = Guid.NewGuid(), Name = "one", CanonicalName = "entries/one" });
            await db.SaveChangesAsync();
        }
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var channel = GrpcChannel.ForAddress(address, new() { HttpHandler = new SocketsHttpHandler { UseProxy = false } });
        var invoker = channel.CreateCallInvoker();
        var insight = await ReflectionClient.Discover(invoker, "schemata.insight.v1.InsightService");
        var query = insight.Methods.Single(method => method.Name == "Query");
        Assert.DoesNotContain(query.InputType.Fields.InFieldNumberOrder(),
            field => field.Name.Equals("principal", StringComparison.OrdinalIgnoreCase));
        var sources = new object?[] { new Dictionary<string, object?> { ["alias"] = "v", ["name"] = "values" } };
        var queryBytes = await Unary(invoker, query, new() { ["sources"] = sources });
        var joinKind = query.InputType.FindFieldByName("joins").MessageType.FindFieldByName("kind").EnumType;
        var missingPredicate = await Assert.ThrowsAsync<RpcException>(() => Unary(invoker, query, new() {
            ["sources"] = new object?[] { sources[0], new Dictionary<string, object?> { ["alias"] = "w", ["name"] = "values" } },
            ["joins"] = new object?[] { new Dictionary<string, object?> {
                ["left"] = "v", ["right"] = "w",
                ["kind"] = joinKind.Values.Single(value => value.Name.EndsWith("_Inner", StringComparison.Ordinal)).Number,
            } },
        }));
        Assert.Equal(StatusCode.InvalidArgument, missingPredicate.StatusCode);
        var rowType = query.OutputType.FindFieldByName("Rows").MessageType;
        Assert.True(rowType.FindFieldByName("Fields").IsMap);
        var dynamicType = rowType.FindFieldByName("Fields").MessageType.FindFieldByName("value").MessageType;
        Assert.Equal(FieldType.Message, dynamicType.FindFieldByName("ListValue").FieldType);
        var label = dynamicType.FindFieldByName("TypeLabel");
        Assert.True(label.HasPresence);
        Assert.Equal(FieldType.Enum, label.FieldType);
        var dynamicBytes = await Unary(invoker, query, new() {
            ["sources"] = sources,
            ["selections"] = new object?[] { new Dictionary<string, object?> {
                ["alias"] = "computed", ["expression"] = new Dictionary<string, object?> { ["source"] = "1", ["language"] = "cel" },
            } },
        });
        var dynamicResult = ReflectionClient.Decode(query.OutputType, dynamicBytes);
        var dynamicRow = (Dictionary<string, List<object>>)Assert.Single(dynamicResult["Rows"]);
        var dynamicLeaf = (Dictionary<string, List<object>>)Assert.Single(
            ((Dictionary<string, List<object>>)Assert.Single(dynamicRow["Fields"]))["value"]);
        Assert.Equal(1L, Assert.Single(dynamicLeaf["IntValue"]));
        Assert.Equal(label.EnumType.Values.Single(value => value.Name.EndsWith("_Int64", StringComparison.Ordinal)).Number,
            Assert.Single(dynamicLeaf[label.Name]));
        var groupedBytes = await Unary(invoker, query, new() {
            ["sources"] = sources,
            ["transformations"] = new object?[] { new Dictionary<string, object?> {
                ["group_by"] = new Dictionary<string, object?> { ["keys"] = new[] { "v.unsigned" } },
            } },
        });
        var grouped = ReflectionClient.Decode(query.OutputType, groupedBytes);
        var group = (Dictionary<string, List<object>>)Assert.Single(grouped["Rows"]);
        var entry = (Dictionary<string, List<object>>)Assert.Single(group["Fields"]);
        Assert.Equal("unsigned", Assert.Single(entry["key"]));
        var groupedValue = (Dictionary<string, List<object>>)Assert.Single(entry["value"]);
        Assert.Equal("18446744073709551615", Assert.Single(groupedValue["StringValue"]));
        var queryResult = ReflectionClient.Decode(query.OutputType, queryBytes);
        var row = (Dictionary<string, List<object>>)Assert.Single(queryResult["Rows"]);
        var fields = row["Fields"].Cast<Dictionary<string, List<object>>>().ToDictionary(
            pair => (string)Assert.Single(pair["key"]), pair => (Dictionary<string, List<object>>)Assert.Single(pair["value"]));
        Assert.Equal("18446744073709551615", Assert.Single(fields["unsigned"]["StringValue"]));
        Assert.Equal("7922816251426433759354395033.5", Assert.Single(fields["precise"]["StringValue"]));
        Assert.Empty((Dictionary<string, List<object>>)Assert.Single(fields["empty"]["ListValue"]));
        Assert.Equal(0L, Assert.Single(fields["zero"]["IntValue"]));
        Assert.Equal(false, Assert.Single(fields["false"]["BoolValue"]));
        Assert.True(dynamicType.FindFieldByName("IntValue").HasPresence);
        Assert.True(dynamicType.FindFieldByName("BoolValue").HasPresence);
    }

    private static async Task<byte[]> Unary(CallInvoker invoker, MethodDescriptor method, Dictionary<string, object?> values) {
        using var call = invoker.AsyncUnaryCall(ReflectionClient.Method(method), null, new(deadline: DateTime.UtcNow.AddSeconds(10)), ReflectionClient.Encode(method.InputType, values));
        return await call.ResponseAsync;
    }

    [CanonicalName("entries/{entry}")]
    [Schemata.Abstractions.Entities.PrimaryKey(nameof(Uid))]
    public sealed class Entry : ICanonicalName, IIdentifier {
        public Guid Uid { get; set; }
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }
    public sealed class ReflectionDb(DbContextOptions<ReflectionDb> options) : DbContext(options) {
        public DbSet<Entry> Entries { get; set; } = null!;
    }
    public sealed class ValueRow {
        public ulong Unsigned { get; set; }
        public decimal Precise { get; set; }
        public int[] Empty { get; set; } = [];
        public Dictionary<string, decimal?> Map { get; set; } = [];
        public int Zero { get; set; }
        public bool False { get; set; }
    }
}
