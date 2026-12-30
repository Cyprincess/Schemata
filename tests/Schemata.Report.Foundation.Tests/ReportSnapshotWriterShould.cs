using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.Repository;
using Schemata.Report.Foundation;
using Schemata.Report.Foundation.Snapshots;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Enums;
using Xunit;

using Schemata.Abstractions.Advisors;
namespace Schemata.Report.Foundation.Tests;

public sealed class ReportSnapshotWriterShould
{

    private readonly Mock<IResourceMutation<SchemataReportSnapshot>>        _headers = new();
    private readonly Mock<IResourceMutation<SchemataReportSnapshotChunk>>  _chunks  = new();
    private readonly Mock<IServiceProvider>                                _provider = new(MockBehavior.Strict);
    private readonly Mock<IServiceScopeFactory>                            _scopes = new(MockBehavior.Strict);
    private readonly List<SnapshotState>                                   _creates = [];
    private readonly List<(SnapshotState State, string? Error, bool Cancelled)> _updates = [];

    private Exception? _createFailure;
    private Exception? _runningFailure;

    public ReportSnapshotWriterShould() {
        _provider.Setup(value => value.GetService(typeof(IResourceMutation<SchemataReportSnapshot>))).Returns(_headers.Object);
        _provider.Setup(value => value.GetService(typeof(IResourceMutation<SchemataReportSnapshotChunk>))).Returns(_chunks.Object);
        _scopes.Setup(value => value.CreateScope()).Returns(() => {
            var scope = new Mock<IServiceScope>(MockBehavior.Strict);
            scope.SetupGet(value => value.ServiceProvider).Returns(_provider.Object);
            scope.Setup(value => value.Dispose());
            return scope.Object;
        });
        _headers.Setup(value => value.CreateAsync(
                      It.IsAny<SchemataReportSnapshot>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                 .Returns((SchemataReportSnapshot header, IUnitOfWork? _, CancellationToken _) => {
                     if (_createFailure is { } failure) {
                         return Task.FromException<MutationResult>(failure);
                     }

                     _creates.Add(header.State);
                     return Task.FromResult(MutationResult.Applied);
                 });
        _headers.Setup(value => value.UpdateAsync(
                      It.IsAny<SchemataReportSnapshot>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(),
                      It.IsAny<CancellationToken>()))
                 .Returns((SchemataReportSnapshot header, IUnitOfWork? _, Operations _, CancellationToken ct) => {
                     if (_runningFailure is { } failure) {
                         _runningFailure = null;
                         return Task.FromException<MutationResult>(failure);
                     }

                     _updates.Add((header.State, header.Error, ct.IsCancellationRequested));
                     return Task.FromResult(MutationResult.Applied);
                 });
    }

    [Fact]
    public async Task Settle_Committed_Pending_Header_Failed_When_Running_Update_Fails() {
        _runningFailure = new InvalidOperationException("mutation-dependency");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Writer().WriteAsync(
                new() { Name = "daily" }, ReportRunKind.ImmediatePersisted,
                static _ => throw new UnreachableException("materialize must not run before the Running transition"),
                new AdviceContext(_provider.Object)).AsTask());

        Assert.Equal("mutation-dependency", failure.Message);
        Assert.Equal([SnapshotState.Pending], _creates);
        var settlement = Assert.Single(_updates);
        Assert.Equal(SnapshotState.Failed, settlement.State);
        Assert.Equal("mutation-dependency", settlement.Error);
        Assert.False(settlement.Cancelled);
    }

    [Fact]
    public async Task Settle_Committed_Pending_Header_Cancelled_When_Running_Update_Is_Cancelled() {
        _runningFailure = new OperationCanceledException();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Writer().WriteAsync(
                new() { Name = "daily" }, ReportRunKind.ImmediatePersisted,
                static _ => throw new UnreachableException("materialize must not run before the Running transition"),
                new AdviceContext(_provider.Object)).AsTask());

        Assert.Equal([SnapshotState.Pending], _creates);
        var settlement = Assert.Single(_updates);
        Assert.Equal(SnapshotState.Cancelled, settlement.State);
        Assert.Null(settlement.Error);
        Assert.False(settlement.Cancelled);
    }

    [Fact]
    public async Task Leave_No_Failed_Settlement_When_Header_Creation_Fails() {
        _createFailure = new IOException("snapshot-store-down");

        var failure = await Assert.ThrowsAsync<IOException>(
            () => Writer().WriteAsync(
                new() { Name = "daily" }, ReportRunKind.ImmediatePersisted,
                static _ => throw new UnreachableException("materialize must not run before the header exists"),
                new AdviceContext(_provider.Object)).AsTask());

        Assert.Equal("snapshot-store-down", failure.Message);
        Assert.Empty(_creates);
        Assert.Empty(_updates);
        _chunks.VerifyNoOtherCalls();
    }

    private ReportSnapshotWriter<SchemataReport, SchemataReportSnapshot, SchemataReportSnapshotChunk> Writer() {
        var options = Options.Create(new SchemataReportOptions { ChunkSize = 2 });
        var clock = new Mock<TimeProvider>(MockBehavior.Strict);
        return new(_scopes.Object, options,
            new ReportRetentionEnforcer<SchemataReportSnapshot, SchemataReportSnapshotChunk>(_scopes.Object, options), clock.Object);
    }
}
