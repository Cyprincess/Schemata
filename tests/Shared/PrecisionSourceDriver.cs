using Moq;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Plan;
using Schemata.Insight.Skeleton.Queries;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Tests.Shared;

internal sealed class PrecisionSourceDriver(int pageRows = 1) : ISourceDriver
{
    public string Name => "probe";

    public DriverCapabilities Capabilities => DriverCapabilities.None;

    public ValueTask<ISourceResult> ExecuteAsync(
        SubPlan             plan,
        QueryInsightRequest request,
        ClaimsPrincipal?    principal,
        CancellationToken   ct = default
    ) {
        ImmutableArray<FieldDescriptor> schema = [
            new("big_int", FieldType.Int64, "r", false, []),
            new("big_uint", FieldType.UInt64, "r", false, []),
            new("exact_dec", FieldType.Decimal, "r", false, []),
            new("ts", FieldType.Timestamp, "r", false, []),
            new("dur", FieldType.Duration, "r", false, []),
            new("raw", FieldType.Bytes, "r", false, []),
            new("dyn", FieldType.Dynamic, "r", false, []),
            new("tags", FieldType.String, "r", true, []),
            new("nested", FieldType.Object, "r", false, [new("count", FieldType.Int64, "r", false, [])]),
            new("MixedKey", FieldType.String, "r", false, []),
            new("mixed_key", FieldType.String, "r", false, []),
        ];

        var list = new List<IReadOnlyDictionary<string, object?>>();
        for (var i = 0; i < pageRows; i++) {
            list.Add(new Dictionary<string, object?>(StringComparer.Ordinal) {
                ["big_int"]   = 9007199254740993L + i,
                ["big_uint"]  = 18446744073709551615UL,
                ["exact_dec"] = 12345678901234567890.12345678m,
                ["ts"]        = new DateTime(2026, 12, 19, 15, 0, 0, DateTimeKind.Utc),
                ["dur"]       = TimeSpan.FromMinutes(95),
                ["raw"]       = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF },
                ["dyn"]       = 42.5m,
                ["tags"]      = new List<object?> { "a", "b" },
                ["nested"]    = new Dictionary<string, object?>(StringComparer.Ordinal) { ["count"] = 7L },
                ["MixedKey"]  = "upper",
                ["mixed_key"] = null,
            });
        }

        var result = new Mock<ISourceResult>(MockBehavior.Strict);
        result.SetupGet(r => r.Page).Returns((SourcePage?)null);
        result.SetupGet(r => r.Schema).Returns(schema);
        result.SetupGet(r => r.Rows).Returns(Stream(list));
        result.Setup(r => r.DisposeAsync()).Returns(ValueTask.CompletedTask);
        return ValueTask.FromResult(result.Object);
    }

    private static async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> Stream(
        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows
    ) {
        foreach (var row in rows) {
            yield return row;
            await Task.Yield();
        }
    }
}
