using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Resource.Foundation;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.Shared.Resources;
using Schemata.Entity.Repository;
using Schemata.Expressions.Skeleton;
using Schemata.Mapping.Skeleton;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;


public class ResourceListScanLimitShould
{
    [Fact]
    public async Task List_ResidualScanLimitExceeded_Maps_To_FailedPreconditionException() {
        var repository = new Mock<IRepository<Student>>();
        repository.Setup(r => r.ListAsync(
                              It.IsAny<Func<IQueryable<Student>, IQueryable<Student>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns(Stream(new Student { FullName = "a" }, new Student { FullName = "b" }, new Student { FullName = "c" }));

        var compiler = new Mock<IExpressionCompiler>();
        var tree     = Mock.Of<IExpressionTree>();
        compiler.Setup(c => c.Parse("full_name = 'c'")).Returns(tree);
        compiler.Setup(c => c.Compile<Student, bool>(tree, null)).Returns(s => s.FullName == "c");

        var planner = new Mock<IExpressionPushdownPlanner>();
        planner.Setup(p => p.Plan(tree, It.IsAny<ExpressionCapabilities>(), typeof(Student)))
               .Returns(new ExpressionPushdownPlan(null, tree));

        var services = new ServiceCollection();
        services.AddDataProtection();
        services.Configure<SchemataResourceOptions>(o => o.Expressions.Enable("aip"));
        services.AddKeyedSingleton("aip", new ExpressionLanguageDescriptor("aip", FilteringMode.Residual, 2));
        services.AddKeyedSingleton("aip", compiler.Object);
        services.AddKeyedSingleton("aip", planner.Object);
        await using var provider = services.BuildServiceProvider();

        var handler = new ResourceOperationHandler<Student, Student, Student, Student>(
            provider, repository.Object, Mock.Of<ISimpleMapper>());

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(
            () => handler.ListAsync(new() { Filter = "full_name = 'c'", Language = "aip" }, null, new(provider), CancellationToken.None));

        Assert.Equal(412, error.Code);
    }

    private static async IAsyncEnumerable<T> Stream<T>(params T[] items) {
        await Task.Yield();
        foreach (var item in items) {
            yield return item;
        }
    }
}
