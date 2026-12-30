using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Moq.Protected;
using Schemata.Abstractions.Advisors;
using Schemata.Entity.Repository.Estimation;
using Schemata.Entity.Repository.Tests.Fixtures;
using Xunit;

namespace Schemata.Entity.Repository.Tests;

[Trait("Category", "Unit")]
public class QueryPlanEstimateShould
{
    private static Func<string, int, CancellationToken, Task> ExecuteMode(DbCommand command) => async (sql, timeout, ct) => {
        command.CommandText = sql;
        command.CommandTimeout = timeout;
        await command.ExecuteNonQueryAsync(ct);
    };

    [Theory]
    [InlineData(QueryEstimateProvider.PostgreSql, "[{\"Plan\":{\"Plan Rows\":7,\"Plans\":[{\"Plan Rows\":900}]}}]", 7)]
    [InlineData(QueryEstimateProvider.MySql, "{\"query_block\":{\"table\":{\"rows_examined_per_scan\":900,\"rows_produced_per_join\":7}}}", 7)]
    [InlineData(QueryEstimateProvider.MySql, "{\"query_block\":{\"nested_loop\":[{\"table\":{\"rows_produced_per_join\":900}},{\"table\":{\"rows_produced_per_join\":7}}]}}", 7)]
    [InlineData(QueryEstimateProvider.MySql, "{\"query_block\":{\"ordering_operation\":{\"table\":{\"rows_produced_per_join\":7}}}}", 7)]
    public void Parse_ResultCardinality_IgnoresChildScans(QueryEstimateProvider provider, string plan, long expected) {
        Assert.Equal(expected, QueryPlanEstimate.Parse(plan, provider));
    }

    [Theory]
    [InlineData("{\"query_block\":{\"table\":{\"rows_examined_per_scan\":900}}}")]
    [InlineData("{\"query_block\":{\"grouping_operation\":{\"table\":{\"rows_produced_per_join\":900}}}}")]
    [InlineData("{\"query_block\":{\"nested_loop\":[{\"table\":{\"rows_produced_per_join\":900}},{\"table\":{\"rows_produced_per_join\":7,\"first_match\":\"a\"}}]}}")]
    public void Parse_UnsupportedMySqlOutput_ReturnsNull(string plan) {
        Assert.Null(QueryPlanEstimate.Parse(plan, QueryEstimateProvider.MySql));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("0.25", 1)]
    [InlineData("9.223372036854775807e18", long.MaxValue)]
    public void Parse_NonnegativeRows_RoundsUpWithinInt64(string value, long expected) {
        Assert.Equal(expected, QueryPlanEstimate.Parse("[{\"Plan\":{\"Plan Rows\":" + value + "}}]", QueryEstimateProvider.PostgreSql));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("9223372036854775808")]
    [InlineData("1e100")]
    [InlineData("\"not-a-number\"")]
    public void Parse_InvalidCardinality_Throws(string value) {
        Assert.Throws<FormatException>(() => QueryPlanEstimate.Parse("[{\"Plan\":{\"Plan Rows\":" + value + "}}]", QueryEstimateProvider.PostgreSql));
    }

    [Fact]
    public void Parse_InvalidJson_PropagatesParsingFailure() {
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => QueryPlanEstimate.Parse("not-json", QueryEstimateProvider.MySql));
    }

    [Fact]
    public void Parse_SqlServer_UsesResultOperator() {
        Assert.Equal(4, QueryPlanEstimate.Parse(SqlServerPlan, QueryEstimateProvider.SqlServer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Estimate_CancelledDuringShowplan_RestoresSession(bool duringEnable) {
        using var cancellation = new CancellationTokenSource();
        var connection = new Mock<DbConnection>();
        var command = CreateModeCommand();
        var steps = new List<string>();
        command.Setup(item => item.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken token) => {
                steps.Add(command.Object.CommandText);
                if (command.Object.CommandText == "SET SHOWPLAN_XML ON") {
                    Assert.Equal(cancellation.Token, token);
                    if (duringEnable) {
                        cancellation.Cancel();
                        token.ThrowIfCancellationRequested();
                    }
                } else {
                    Assert.False(token.CanBeCanceled);
                    Assert.InRange(command.Object.CommandTimeout, 1, 30);
                }
                return Task.FromResult(0);
            });

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QueryPlanEstimate.EstimateSqlServerAsync(
            connection.Object, 0, token => {
                steps.Add("read plan");
                cancellation.Cancel();
                return Task.FromCanceled<string>(token);
            }, ExecuteMode(command.Object), cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.Equal(duringEnable
            ? ["SET SHOWPLAN_XML ON", "SET SHOWPLAN_XML OFF"]
            : new[] { "SET SHOWPLAN_XML ON", "read plan", "SET SHOWPLAN_XML OFF" }, steps);
        connection.Verify(item => item.CloseAsync(), Times.Never);
    }

    [Fact]
    public async Task Estimate_RestorationFails_ClosesConnectionAndPreservesBothFailures() {
        var connection = new Mock<DbConnection>();
        var command = CreateModeCommand();
        var original = new InvalidOperationException("plan failed");
        var restoration = new InvalidOperationException("restore failed");
        command.Setup(item => item.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()))
            .Returns(() => command.Object.CommandText == "SET SHOWPLAN_XML ON"
                ? Task.FromResult(0) : Task.FromException<int>(restoration));
        connection.Setup(item => item.CloseAsync()).Returns(Task.CompletedTask);

        var error = await Assert.ThrowsAsync<AggregateException>(() => QueryPlanEstimate.EstimateSqlServerAsync(
            connection.Object, 12, _ => Task.FromException<string>(original), ExecuteMode(command.Object)));

        Assert.Collection(error.InnerExceptions, item => Assert.Same(original, item), item => Assert.Same(restoration, item));
        connection.Verify(item => item.CloseAsync(), Times.Once);
    }

    [Theory]
    [InlineData(12, 12)]
    [InlineData(48, 30)]
    public async Task Estimate_SqlServerSuccess_RestoresModeAndRetainsTransaction(int commandTimeout, int restoreTimeout) {
        const string sql = "SELECT value FROM records WHERE value = @value";
        var connection = new Mock<DbConnection>();
        var enable = CreateModeCommand();
        var restore = CreateModeCommand();
        var commands = new Queue<DbCommand>([enable.Object, restore.Object]);
        connection.Protected().Setup<DbCommand>("CreateDbCommand").Returns(commands.Dequeue);
        var select = new Mock<DbCommand>();
        select.SetupAllProperties();
        select.Protected().SetupGet<DbConnection>("DbConnection").Returns(connection.Object);
        var transaction = Mock.Of<DbTransaction>();
        select.Object.Transaction = transaction;
        select.Object.CommandTimeout = commandTimeout;
        select.Object.CommandText = sql;
        var steps = new List<string>();
        foreach (var (mode, timeout) in new[] { (enable, commandTimeout), (restore, restoreTimeout) }) {
            mode.Setup(item => item.ExecuteNonQueryAsync(It.IsAny<CancellationToken>()))
                .Returns(() => {
                    Assert.Same(transaction, mode.Object.Transaction);
                    Assert.Equal(timeout, mode.Object.CommandTimeout);
                    steps.Add(mode.Object.CommandText);
                    return Task.FromResult(0);
                });
        }
        select.Setup(item => item.ExecuteScalarAsync(It.IsAny<CancellationToken>()))
            .Returns(() => {
                steps.Add(select.Object.CommandText);
                return Task.FromResult<object?>(SqlServerPlan);
            });

        var rows = await QueryPlanEstimate.EstimateAsync(select.Object, QueryEstimateProvider.SqlServer);

        Assert.Equal(4, rows);
        Assert.Equal(["SET SHOWPLAN_XML ON", sql, "SET SHOWPLAN_XML OFF"], steps);
        Assert.Equal(sql, select.Object.CommandText);
        connection.Verify(item => item.CloseAsync(), Times.Never);
    }

    [Fact]
    public async Task Estimate_PlanFailure_RestoresCallerCommandText() {
        var command = new Mock<DbCommand>();
        command.SetupProperty(item => item.CommandText, "SELECT value FROM records WHERE value = @value");
        var original = new InvalidOperationException("database unavailable");
        command.Setup(item => item.ExecuteScalarAsync(It.IsAny<CancellationToken>()))
            .Returns(() => {
                Assert.Equal("EXPLAIN (FORMAT JSON) SELECT value FROM records WHERE value = @value", command.Object.CommandText);
                return Task.FromException<object?>(original);
            });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => QueryPlanEstimate.EstimateAsync(command.Object, QueryEstimateProvider.PostgreSql));

        Assert.Same(original, error);
        Assert.Equal("SELECT value FROM records WHERE value = @value", command.Object.CommandText);
    }

    [Fact]
    public async Task Estimate_AlreadyCancelled_DoesNotExecuteCommand() {
        var command = new Mock<DbCommand>(MockBehavior.Strict);
        command.Protected().Setup("Dispose", ItExpr.Is<bool>(disposing => disposing)).CallBase();
        using var ownedCommand = command.Object;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => QueryPlanEstimate.EstimateAsync(
            ownedCommand, QueryEstimateProvider.PostgreSql, new(true)));
        command.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Estimate_Without_Provider_Support_Does_Not_Execute_A_Query_And_Honors_Cancellation(bool useBase) {
        await using IRepository<PlainEntity> repository = useBase
            ? new RepositoryWithoutEstimate(Mock.Of<IServiceProvider>(MockBehavior.Strict))
            : new InterfaceOnlyRepository();

        static IQueryable<PlainEntity> Query(IQueryable<PlainEntity> rows) =>
            throw new InvalidOperationException("The unsupported estimate must not apply the query.");

        Assert.Null(await repository.EstimateCountAsync(Query));

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            repository.EstimateCountAsync(Query, cancellation.Token).AsTask());
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Estimate_InvalidProvider_ThrowsWithoutExecution() {
        var command = new Mock<DbCommand>();
        command.SetupProperty(item => item.CommandText, "SELECT value FROM records");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => QueryPlanEstimate.EstimateAsync(command.Object, (QueryEstimateProvider)999));

        command.Verify(item => item.ExecuteScalarAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private static Mock<DbCommand> CreateModeCommand() {
        var command = new Mock<DbCommand>();
        command.SetupAllProperties();
        return command;
    }

    private sealed class RepositoryWithoutEstimate(IServiceProvider services) : RepositoryBase<PlainEntity>(services)
    {
        public override Task<MutationResult> AddAsync(PlainEntity entity, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();
        public override Task<MutationResult> UpdateAsync(PlainEntity entity, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();
        public override Task<MutationResult> RemoveAsync(PlainEntity entity, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();

        protected override IQueryable<PlainEntity> AsQueryable() => throw new NotSupportedException();
        protected override ConfiguredCancelableAsyncEnumerable<TResult> AsAsyncEnumerable<TResult>(IQueryable<TResult> query, CancellationToken ct) => throw new NotSupportedException();
        protected override Task<TResult?> FirstOrDefaultAsync<TResult>(IQueryable<TResult> query, CancellationToken ct)
            where TResult : default => throw new NotSupportedException();
        protected override Task<TResult?> SingleOrDefaultAsync<TResult>(IQueryable<TResult> query, CancellationToken ct)
            where TResult : default => throw new NotSupportedException();
        protected override Task<bool> AnyAsync<TResult>(IQueryable<TResult> query, CancellationToken ct) => throw new NotSupportedException();
        protected override Task<int> CountAsync<TResult>(IQueryable<TResult> query, CancellationToken ct) => throw new NotSupportedException();
        protected override Task<long> LongCountAsync<TResult>(IQueryable<TResult> query, CancellationToken ct) => throw new NotSupportedException();
        protected override IUnitOfWork CreateUnitOfWork(IsolationLevel? isolationLevel) => throw new NotSupportedException();
        protected override void AttachContext(IUnitOfWork uow) => throw new NotSupportedException();
        protected override void DisposeContext() { }
    }

    private sealed class InterfaceOnlyRepository : IRepository<PlainEntity>
    {
        public AdviceContext AdviceContext => throw new NotSupportedException();
        public IUnitOfWork Begin(IsolationLevel? isolationLevel) => throw new NotSupportedException();
        public void Join(IUnitOfWork uow) => throw new NotSupportedException();
        public Task CommitAsync(CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<TResult> ListAsync<TResult>(Func<IQueryable<PlainEntity>, IQueryable<TResult>>? predicate, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<PlainEntity?> GetAsync(PlainEntity? entity, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<TResult?> GetAsync<TResult>(PlainEntity? entity, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<PlainEntity?> FindAsync(object[] keys, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<TResult?> FindAsync<TResult>(object[] keys, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<TResult?> FirstOrDefaultAsync<TResult>(Func<IQueryable<PlainEntity>, IQueryable<TResult>>? predicate, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<TResult?> SingleOrDefaultAsync<TResult>(Func<IQueryable<PlainEntity>, IQueryable<TResult>>? predicate, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<bool> AnyAsync<TResult>(Func<IQueryable<PlainEntity>, IQueryable<TResult>>? predicate, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<int> CountAsync<TResult>(Func<IQueryable<PlainEntity>, IQueryable<TResult>>? predicate, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();
        public ValueTask<long> LongCountAsync<TResult>(Func<IQueryable<PlainEntity>, IQueryable<TResult>>? predicate, CancellationToken ct, QueryOptions options) => throw new NotSupportedException();

        public Task<MutationResult> AddAsync(PlainEntity entity, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();
        public Task AddRangeAsync(IEnumerable<PlainEntity> entities, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();
        public Task<MutationResult> UpdateAsync(PlainEntity entity, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();
        public Task<MutationResult> RemoveAsync(PlainEntity entity, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();
        public Task RemoveRangeAsync(IEnumerable<PlainEntity> entities, CancellationToken ct, MutationOptions options) => throw new NotSupportedException();

        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private const string SqlServerPlan = """
        <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
          <BatchSequence><Batch><Statements><StmtSimple><QueryPlan>
            <RelOp EstimateRows="4"><Filter><RelOp EstimateRows="900" /></Filter></RelOp>
          </QueryPlan></StmtSimple></Statements></Batch></BatchSequence>
        </ShowPlanXML>
        """;
}
