using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Report.Foundation.Handlers;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Xunit;

namespace Schemata.Report.Foundation.Tests;

public sealed class ReportPageValidationShould
{
    private const string Snapshot = "reports/A/snapshots/daily";

    [Fact]
    public async Task Reject_Negative_Page_Size_Before_Reading_Snapshot() {
        var store = new Mock<IReportSnapshotStore>(MockBehavior.Strict);
        var handler = Handler(store.Object, Protection());
        await Assert.ThrowsAsync<InvalidArgumentException>(() => handler.HandleAsync(new() { Name = Snapshot, PageSize = -1 }, Advice()));
        store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Preserve_Repository_Failures_Outside_Token_Decoding() {
        var failure = new IOException("snapshot-storage-failure");
        var store = new Mock<IReportSnapshotStore>();
        store.Setup(value => value.GetAsync(Snapshot, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var handler = Handler(store.Object, Protection());
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => handler.HandleAsync(new() { Name = Snapshot }, Advice())));
    }

    private static ReadSnapshotHandler<SchemataReportSnapshot> Handler(IReportSnapshotStore store, IDataProtectionProvider protection) =>
        new(store, Options.Create(new SchemataReportOptions { MaxReadPageSize = 2 }), protection);

    private static IDataProtectionProvider Protection() {
        var provider = new Mock<IDataProtectionProvider>(MockBehavior.Strict);
        provider.Setup(value => value.CreateProtector(It.IsAny<string>())).Returns(Mock.Of<IDataProtector>());
        return provider.Object;
    }

    private static AdviceContext Advice() => new(Mock.Of<IServiceProvider>());
}
