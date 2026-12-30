using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Foundation.Queries;
using Schemata.Report.Grpc;
using Schemata.Report.Testing;
using static Schemata.Report.Testing.ReportCallerScenario;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class CallerContinuationShould
{
    private const string Snapshot = "reports/A/snapshots/daily";

    [Theory]
    [InlineData("bob")]
    [InlineData("anonymous")]
    [InlineData("anonymous-name")]
    [InlineData("other-scheme")]
    [InlineData("unidentified")]
    [InlineData("canonical-alice")]
    [InlineData("other-name-claim")]
    [InlineData("default-anonymous")]
    public async Task Rejects_Name_Only_Caller_Changes_Before_Snapshot_Row_Reads(string caller) {
        var keys = Directory.CreateTempSubdirectory("report-caller-");
        try {
            await using var fixture = Fixture(keys);
            await fixture.CreateAsync();
            using var scope = fixture.Services.CreateScope();
            var real = scope.ServiceProvider.GetRequiredService<IReportSnapshotStore>();
            var header = await real.GetAsync(Snapshot, CancellationToken.None);
            Assert.NotNull(header);
            Assert.NotEqual(Guid.Empty, header.Uid);
            var store = new Mock<IReportSnapshotStore>(MockBehavior.Strict);
            store.Setup(value => value.GetAsync(Snapshot, It.IsAny<CancellationToken>()))
                .ReturnsAsync(header);
            store.Setup(value => value.GetChunkAsync(Snapshot, It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((string name, int index, CancellationToken ct) => real.GetChunkAsync(name, index, ct));
            var handler = new ReadSnapshotHandler<SchemataReportSnapshot>(store.Object,
                Options.Create(new SchemataReportOptions()), fixture.Services.GetRequiredService<IDataProtectionProvider>());
            var first = await handler.HandleAsync(Request(Principal("alice")), new AdviceContext(fixture.Services));
            Assert.Equal(1, Value(Assert.Single(first.Rows)));
            Assert.NotNull(first.NextPageToken);
            store.Invocations.Clear();
            var error = await Assert.ThrowsAsync<InvalidArgumentException>(() => handler.HandleAsync(Request(Principal(caller), first.NextPageToken), new AdviceContext(fixture.Services)));
            Assert.Equal(SchemataResources.INVALID_PAGE_TOKEN, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
            store.Verify(value => value.GetAsync(Snapshot, It.IsAny<CancellationToken>()), Times.Once);
            store.Verify(value => value.GetChunkAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            store.Verify(value => value.ReadRowsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            store.VerifyNoOtherCalls();
        } finally { keys.Delete(true); }
    }

    [Theory]
    [InlineData("canonical-id-to-sub")]
    [InlineData("name-with-blank-id")]
    [InlineData("anonymous-named")]
    public async Task Preserves_Canonical_Subject_Precedence_And_Anonymous_Equivalence(string identity) {
        var keys = Directory.CreateTempSubdirectory("report-caller-");
        try {
            await using var fixture = Fixture(keys);
            await fixture.CreateAsync();
            using var scope = fixture.Services.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<ReadSnapshotHandler<SchemataReportSnapshot>>();
            var firstCaller = identity switch {
                "canonical-id-to-sub" => new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim(ClaimTypes.NameIdentifier, "Alice"), new Claim("sub", "Bob"), new Claim(ClaimTypes.Name, "display"),
                ], "test")),
                "name-with-blank-id" => new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim(ClaimTypes.NameIdentifier, " "), new Claim("sub", ""), new Claim(ClaimTypes.Name, "Alice"),
                ], "test")),
                _ => Principal("anonymous"),
            };
            var nextCaller = identity == "canonical-id-to-sub"
                ? new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "Alice")], "test"))
                : Principal(identity == "anonymous-named" ? "anonymous-name" : "alice");
            var first = await handler.HandleAsync(Request(firstCaller), new AdviceContext(fixture.Services));
            var second = await handler.HandleAsync(Request(nextCaller, first.NextPageToken), new AdviceContext(fixture.Services));
            Assert.Equal(1, Value(Assert.Single(first.Rows)));
            Assert.Equal(2, Value(Assert.Single(second.Rows)));
        } finally { keys.Delete(true); }
    }

    [Fact]
    public async Task Allows_Unidentified_Authenticated_Terminal_Read_But_Rejects_Continuation_Creation() {
        var keys = Directory.CreateTempSubdirectory("report-caller-");
        try {
            await using var fixture = Fixture(keys);
            await fixture.CreateAsync();
            using var scope = fixture.Services.CreateScope();
            var handler = scope.ServiceProvider.GetRequiredService<ReadSnapshotHandler<SchemataReportSnapshot>>();
            var terminal = await handler.HandleAsync(new() { CanonicalName = Snapshot, PageSize = 10, Principal = Principal("unidentified") }, new AdviceContext(fixture.Services));
            Assert.Equal(new[] { 1, 2, 3 }, terminal.Rows.Select(Value));
            Assert.Null(terminal.NextPageToken);
            var error = await Assert.ThrowsAsync<InvalidArgumentException>(() => handler.HandleAsync(Request(Principal("unidentified")), new AdviceContext(fixture.Services)));
            Assert.Equal(SchemataResources.INVALID_PAGE_TOKEN, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);
        } finally { keys.Delete(true); }
    }

    private static ReadSnapshotRequest Request(ClaimsPrincipal principal, string? token = null) => new() {
        CanonicalName = Snapshot, PageSize = 1, PageToken = token, Principal = principal,
    };

    private static int Value(System.Collections.Generic.IReadOnlyDictionary<string, object?> row) => ((JsonElement)row["value"]!).GetInt32();

}
