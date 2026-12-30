using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Quota.Foundation.Algorithms;
using Schemata.Quota.Foundation.Runtime;
using Schemata.Quota.Skeleton;
using Schemata.Quota.Skeleton.Entities;
using Xunit;

namespace Schemata.Quota.Foundation.Tests;

public class QuotaAccountingShould
{
    private static readonly DateTimeOffset Now = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid ReservationUid = new("765c9043-1f82-4505-b44d-cc295573a8f5");

    [Fact]
    public async Task Reject_Missing_Scope_Before_Beginning_A_Transaction() {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var accounting = CreateAccounting(store);

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(async () =>
            await accounting.ReserveAsync(Request()));

        Assert.Equal("FAILED_PRECONDITION", error.Status);
        store.Verify(value => value.Begin(It.IsAny<System.Data.IsolationLevel>()), Times.Never);
        store.Verify(value => value.AddAccountAsync(It.IsAny<SchemataQuotaAccount>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(value => value.AddReservationAsync(It.IsAny<SchemataQuotaReservation>(), It.IsAny<IReadOnlyList<SchemataQuotaReservationItem>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Reject_Blank_Operation_Ids_Before_Beginning_A_Transaction(string operationId) {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var accounting = CreateAccounting(store, new("scope"));

        await Assert.ThrowsAsync<InvalidArgumentException>(async () =>
            await accounting.ReserveAsync(Request(operationId: operationId)));

        store.Verify(value => value.Begin(It.IsAny<System.Data.IsolationLevel>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Reject_Non_Positive_Weighted_Charges_Before_Beginning_A_Transaction(long amount) {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var accounting = CreateAccounting(store, new("scope"));

        await Assert.ThrowsAsync<InvalidArgumentException>(async () =>
            await accounting.ReserveAsync(Request(amount: amount)));

        store.Verify(value => value.Begin(It.IsAny<System.Data.IsolationLevel>()), Times.Never);
    }

    [Fact]
    public async Task Reject_An_Unknown_Algorithm_Before_Beginning_A_Transaction() {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var accounting = CreateAccounting(store, new("scope"));

        var error = await Assert.ThrowsAsync<InvalidArgumentException>(() =>
            accounting.ReserveAsync(Request(algorithm: "unknown")).AsTask());

        Assert.Equal("INVALID_ARGUMENT", error.Status);
        store.Verify(value => value.Begin(It.IsAny<System.Data.IsolationLevel>()), Times.Never);
    }

    [Fact]
    public async Task Reject_Conflicting_Policies_For_One_Version_In_A_Single_Request() {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var accounting = CreateAccounting(store, new("scope"));
        var request = Request();
        var charge = Assert.Single(request.Charges);
        request = request with { Charges = [charge, new(charge.Policy with { Limit = 15 }, new("tokens"), 1)] };

        await Assert.ThrowsAsync<InvalidArgumentException>(() =>
            accounting.ReserveAsync(request).AsTask());

        store.Verify(value => value.Begin(It.IsAny<System.Data.IsolationLevel>()), Times.Never);
    }

    [Fact]
    public async Task Require_Concurrency_Expiry_Before_Beginning_A_Transaction() {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var accounting = CreateAccounting(store, new("scope"));
        var request = Request(algorithm: QuotaConstants.Algorithms.Concurrency, expiresAt: null);

        await Assert.ThrowsAsync<InvalidArgumentException>(async () =>
            await accounting.ReserveAsync(request));

        store.Verify(value => value.Begin(It.IsAny<System.Data.IsolationLevel>()), Times.Never);
    }

    [Theory]
    [InlineData("short", "long")]
    [InlineData("first", "second")]
    public async Task Retry_After_The_Slowest_Rejected_Charge(string shortPolicy, string longPolicy) {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>();
        store.Setup(value => value.Begin(System.Data.IsolationLevel.Serializable)).Returns(transaction.Object);
        store.Setup(value => value.ListExpiredPendingAsync(new QuotaScope("scope"), new QuotaSubject("subject"),
            Now, 32, It.IsAny<CancellationToken>(), "operation")).Returns(EmptyRows<SchemataQuotaReservation>);
        store.Setup(value => value.FindReservationAsync(new("scope"), new("subject"), "operation", It.IsAny<CancellationToken>()))
            .ReturnsAsync((SchemataQuotaReservation?)null);
        store.Setup(value => value.FindAccountAsync(new("scope"), new("subject"), new("calls"), shortPolicy, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((SchemataQuotaAccount?)null);
        store.Setup(value => value.FindAccountAsync(new("scope"), new("subject"), new("tokens"), longPolicy, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((SchemataQuotaAccount?)null);
        var accounting = CreateAccounting(store, new("scope"));
        var request = Request() with { Charges = [
            new(new(shortPolicy, 1, QuotaConstants.Algorithms.FixedWindow, 1, TimeSpan.FromSeconds(3), 1), new("calls"), 2),
            new(new(longPolicy, 1, QuotaConstants.Algorithms.FixedWindow, 1, TimeSpan.FromSeconds(19), 1), new("tokens"), 2),
        ] };

        var error = await Assert.ThrowsAsync<QuotaExceededException>(() =>
            accounting.ReserveAsync(request).AsTask());

        Assert.Equal(TimeSpan.FromSeconds(19), Assert.Single(error.Details!.OfType<RetryInfoDetail>()).RetryDelay);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Reject_A_Non_Cas_Store_Before_Any_Reservation_Or_Ledger_Write() {
        var account = Account();
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>();
        transaction.Setup(value => value.DisposeAsync()).Returns(ValueTask.CompletedTask);
        store.Setup(value => value.Begin(System.Data.IsolationLevel.Serializable)).Returns(transaction.Object);
        store.Setup(value => value.FindReservationAsync(new("scope"), new("subject"), "operation", It.IsAny<CancellationToken>()))
             .ReturnsAsync((SchemataQuotaReservation?)null);
        store.Setup(value => value.ListExpiredPendingAsync(new QuotaScope("scope"), new QuotaSubject("subject"), Now, 32, It.IsAny<CancellationToken>(), "operation"))
             .Returns(EmptyRows<SchemataQuotaReservation>);
        store.Setup(value => value.FindAccountAsync(new("scope"), new("subject"), new("calls"), "requests", 1, It.IsAny<CancellationToken>()))
             .ReturnsAsync(account);
        store.Setup(value => value.ListSegmentsAsync(It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { account.Uid })),
            It.IsAny<CancellationToken>())).Returns(EmptyRows<SchemataQuotaSegment>);
        store.Setup(value => value.SaveAccountAsync(account, It.IsAny<CancellationToken>()))
             .ThrowsAsync(new FailedPreconditionException());
        var accounting = CreateAccounting(store, new("scope"));

        await Assert.ThrowsAsync<FailedPreconditionException>(async () =>
            await accounting.ReserveAsync(Request()));

        store.Verify(value => value.AddReservationAsync(It.IsAny<SchemataQuotaReservation>(), It.IsAny<IReadOnlyList<SchemataQuotaReservationItem>>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(value => value.ReplaceSegmentsAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<SchemataQuotaSegment>>(),
            It.IsAny<IReadOnlyList<SchemataQuotaSegment>>(), It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(value => value.AddLedgerEntriesAsync(It.IsAny<IReadOnlyList<SchemataQuotaLedgerEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Enlisted_Reserve_Propagates_Cancellation_Without_Touching_The_Caller_Transaction() {
        var operation = new OperationCanceledException("operation cancelled");
        var store = new Mock<IQuotaStore>();
        var transaction = new Mock<IUnitOfWork>();
        store.Setup(value => value.ListExpiredPendingAsync(new QuotaScope("scope"), new QuotaSubject("subject"), It.IsAny<DateTimeOffset>(), 32, It.IsAny<CancellationToken>(), "operation")).Returns(EmptyRows<SchemataQuotaReservation>);
        store.Setup(value => value.FindReservationAsync(It.IsAny<QuotaScope>(), It.IsAny<QuotaSubject>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(operation);
        var accounting = CreateAccounting(store, new("scope"));

        var error = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await accounting.ReserveAsync(Request(), transaction.Object));

        Assert.Same(operation, error);
        transaction.Verify(value => value.RollbackAsync(It.IsAny<CancellationToken>()), Times.Never);
        transaction.Verify(value => value.DisposeAsync(), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Owned_Reserve_Preserves_Operation_Error_Before_Disposal_Error() {
        var operation = new OperationCanceledException("reserve cancelled");
        var cleanup = new InvalidOperationException("rollback failed");
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>(MockBehavior.Strict);
        store.Setup(value => value.Begin(System.Data.IsolationLevel.Serializable)).Returns(transaction.Object);
        store.Setup(value => value.ListExpiredPendingAsync(new QuotaScope("scope"), new QuotaSubject("subject"), It.IsAny<DateTimeOffset>(), 32, It.IsAny<CancellationToken>(), "operation"))
            .Returns(EmptyRows<SchemataQuotaReservation>);
        store.Setup(value => value.FindReservationAsync(new("scope"), new("subject"), "operation", It.IsAny<CancellationToken>()))
            .ThrowsAsync(operation);
        transaction.Setup(value => value.DisposeAsync()).Returns(() => new ValueTask(Task.FromException(cleanup)));
        var accounting = CreateAccounting(store, new("scope"));

        var error = await Assert.ThrowsAsync<AggregateException>(async () =>
            await accounting.ReserveAsync(Request()));

        Assert.Collection(error.InnerExceptions, first => Assert.Same(operation, first), second => Assert.Same(cleanup, second));
        transaction.Verify(value => value.DisposeAsync(), Times.Once);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(value => value.AddReservationAsync(It.IsAny<SchemataQuotaReservation>(), It.IsAny<IReadOnlyList<SchemataQuotaReservationItem>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Owned_Settlement_Preserves_Aborted_Error_And_Does_Not_Read_Back_After_Disposal_Fails() {
        var operation = new AbortedException();
        var cleanup = new InvalidOperationException("rollback failed");
        var reservation = new SchemataQuotaReservation {
            Uid = ReservationUid, Scope = "scope", Subject = "subject", OperationId = "operation",
            PayloadFingerprint = "fingerprint", State = QuotaReservationState.Pending,
        };
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>(MockBehavior.Strict);
        store.Setup(value => value.Begin(System.Data.IsolationLevel.Serializable)).Returns(transaction.Object);
        transaction.Setup(value => value.AddCommitSink(CommitOrders.Domain, It.IsAny<Func<CancellationToken, Task>>()));
        store.SetupSequence(value => value.GetReservationAsync(reservation.Uid, It.IsAny<CancellationToken>()))
            .ReturnsAsync(reservation)
            .ReturnsAsync(new SchemataQuotaReservation {
                Uid = reservation.Uid, Scope = "scope", Subject = "subject", OperationId = "operation",
                PayloadFingerprint = "fingerprint", State = QuotaReservationState.Committed,
            });
        store.Setup(value => value.SaveReservationAsync(reservation, It.IsAny<CancellationToken>())).ThrowsAsync(operation);
        transaction.Setup(value => value.DisposeAsync()).Returns(() => new ValueTask(Task.FromException(cleanup)));
        var accounting = CreateAccounting(store);

        var error = await Assert.ThrowsAsync<AggregateException>(async () =>
            await accounting.CommitAsync(new(new("scope"), new("subject"), reservation.Uid)));

        Assert.Collection(error.InnerExceptions, first => Assert.Same(operation, first), second => Assert.Same(cleanup, second));
        store.Verify(value => value.GetReservationAsync(reservation.Uid, It.IsAny<CancellationToken>()), Times.Once);
        transaction.Verify(value => value.DisposeAsync(), Times.Once);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        store.Verify(value => value.AddLedgerEntriesAsync(It.IsAny<IReadOnlyList<SchemataQuotaLedgerEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Owned_Settlement_Does_Not_Recover_An_Aborted_Disposal_Error_As_A_Cas_Loss() {
        var cleanup = new AbortedException();
        var reservation = new SchemataQuotaReservation {
            Uid = ReservationUid, Scope = "scope", Subject = "subject", OperationId = "operation",
            PayloadFingerprint = "fingerprint", State = QuotaReservationState.Committed,
        };
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var transaction = new Mock<IUnitOfWork>(MockBehavior.Strict);
        store.Setup(value => value.Begin(System.Data.IsolationLevel.Serializable)).Returns(transaction.Object);
        transaction.Setup(value => value.AddCommitSink(CommitOrders.Domain, It.IsAny<Func<CancellationToken, Task>>()));
        store.Setup(value => value.GetReservationAsync(reservation.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(reservation);
        transaction.Setup(value => value.CommitAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        transaction.Setup(value => value.DisposeAsync()).Returns(() => new ValueTask(Task.FromException(cleanup)));
        var accounting = CreateAccounting(store);

        var error = await Assert.ThrowsAsync<AbortedException>(async () =>
            await accounting.CommitAsync(new(new("scope"), new("subject"), reservation.Uid)));

        Assert.Same(cleanup, error);
        store.Verify(value => value.GetReservationAsync(reservation.Uid, It.IsAny<CancellationToken>()), Times.Once);
        transaction.Verify(value => value.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
        transaction.Verify(value => value.DisposeAsync(), Times.Once);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task Reject_Invalid_Ledger_Page_Sizes(int pageSize) {
        var store = new Mock<IQuotaStore>(MockBehavior.Strict);
        var accounting = CreateAccounting(store);

        await Assert.ThrowsAsync<InvalidArgumentException>(async () =>
            await accounting.ListLedgerAsync(new(new("scope"), new("subject"), null, pageSize)));

        store.Verify(value => value.ListLedgerAsync(It.IsAny<QuotaLedgerQuery>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Resolve_Principal_Subject_From_Sub_Before_Name_Identifier() {
        var resolver = new PrincipalQuotaSubjectResolver();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "name-identifier"), new Claim("sub", "subject"),
        ], "test"));

        var subject = await resolver.ResolveAsync(principal, "subject");

        Assert.Equal(new QuotaSubject("subject"), subject);
    }

    [Fact]
    public async Task Reject_Requested_Subject_That_Differs_From_The_Authenticated_Subject() {
        var resolver = new PrincipalQuotaSubjectResolver();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "subject")], "test"));

        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await resolver.ResolveAsync(principal, "other"));
    }

    [Fact]
    public async Task Reject_Unauthenticated_Principal_Subjects() {
        var resolver = new PrincipalQuotaSubjectResolver();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "subject")]));

        await Assert.ThrowsAsync<UnauthenticatedException>(async () => await resolver.ResolveAsync(principal, null));
    }

    [Fact]
    public async Task Prefer_Sub_Across_All_Authenticated_Identities() {
        var resolver = new PrincipalQuotaSubjectResolver();
        var principal = new ClaimsPrincipal(new[] {
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "name-identifier")], "test"),
            new ClaimsIdentity([new Claim("sub", "subject")], "test"),
        });

        var subject = await resolver.ResolveAsync(principal, null);

        Assert.Equal(new QuotaSubject("subject"), subject);
    }

    [Fact]
    public async Task Reject_An_Explicitly_Blank_Requested_Subject() {
        var resolver = new PrincipalQuotaSubjectResolver();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "subject")], "test"));

        await Assert.ThrowsAsync<PermissionDeniedException>(async () => await resolver.ResolveAsync(principal, " "));
    }

    private static QuotaAccountingService CreateAccounting(Mock<IQuotaStore> store, QuotaScope? scope = null) {
        var services = new Mock<IKeyedServiceProvider>();
        services.Setup(value => value.GetService(typeof(IQuotaStore))).Returns(store.Object);
        services.Setup(value => value.GetKeyedService(typeof(IQuotaAlgorithm), QuotaConstants.Algorithms.FixedWindow))
            .Returns(new FixedWindowQuotaAlgorithm());
        services.Setup(value => value.GetKeyedService(typeof(IQuotaAlgorithm), QuotaConstants.Algorithms.Concurrency))
            .Returns(new ConcurrencyQuotaAlgorithm());
        var time = new Mock<TimeProvider>(MockBehavior.Strict);
        time.Setup(value => value.GetUtcNow()).Returns(Now);
        IQuotaScopeResolver? scopes = null;
        if (scope is { } resolved) {
            var resolver = new Mock<IQuotaScopeResolver>();
            resolver.Setup(value => value.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(resolved);
            scopes = resolver.Object;
        }

        return new(new QuotaReservationSettlement(services.Object, time.Object), services.Object, time.Object, scopes);
    }

    private static QuotaReservationRequest Request(
        string operationId = "operation",
        long amount = 1,
        string algorithm = QuotaConstants.Algorithms.FixedWindow,
        DateTimeOffset? expiresAt = null
    ) {
        return new(null, new("subject"), operationId, [
            new(new("requests", 1, algorithm, 10, TimeSpan.FromMinutes(1), 10), new("calls"), amount),
        ], expiresAt);
    }

    private static SchemataQuotaAccount Account() {
        return new() {
            Uid = new("33b549db-dd21-4fa2-9c77-bc75cbb10485"), Scope = "scope", Subject = "subject", Metric = "calls",
            PolicyName = "requests", PolicyVersion = 1,
            PolicyFingerprint = QuotaRequestFingerprint.ComputePolicy(Request().Charges[0].Policy),
            Available = 10, WindowStart = Now,
            Timestamp = new("38da9e56-eb2f-492c-b43b-54c098ea3d15"), CreateTime = Now.UtcDateTime, UpdateTime = Now.UtcDateTime,
        };
    }

    private static async IAsyncEnumerable<TResult> EmptyRows<TResult>() {
        await Task.CompletedTask;
        yield break;
    }
}
