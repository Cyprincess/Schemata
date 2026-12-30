using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Core;
using Schemata.Entity.Repository;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Skeleton;
using Schemata.Insight.Foundation;
using Schemata.Insight.Foundation.Drivers;
using Schemata.Insight.Foundation.Planning;
using Schemata.Insight.Skeleton;
using Schemata.Insight.Skeleton.Drivers;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;
using Xunit;

namespace Schemata.Insight.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ExpressionLanguagePolicyShould
{
    [Fact]
    public async Task Bounds_Repository_Residual_Supersets_By_The_Per_Language_Scan_Cap() {
        await using var services = RepositoryServices(builder => builder.UseCel(cel => {
            cel.Filtering          = FilteringMode.Residual;
            cel.MaxResidualScanRows = 3;
        }));

        var error = await Assert.ThrowsAsync<InsightValidationException>(
            () => QueryAsync(services, "name.matches('.*')"));

        Assert.Equal(InsightConstants.Reasons.InvalidArgument, error.Reason);
        Assert.Equal("3", error.Metadata!["cap"]);
    }

    [Fact]
    public async Task Pushes_The_Whole_Filter_And_Leaves_The_Backend_Read_Uncapped_When_Not_Residual() {
        await using var services = RepositoryServices(builder => {
            builder.UseCel();
            builder.Languages.MaxResidualScanRows = 2;
        });

        var rows = await QueryAsync(services, "age >= 20");

        Assert.Equal(["mature", "senior", "elder"], rows.Select(row => row["name"]));
    }

    private static async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> QueryAsync(
        ServiceProvider services,
        string filter
    ) {
        using var scope = services.CreateScope();
        var insight = scope.ServiceProvider.GetRequiredService<IInsightService>();
        var response = await insight.QueryAsync(new() {
            Sources = [new() { Alias = "s", Name = "people" }],
            Transformations = { new TransformationSpec { Filter = new() { Source = filter } } },
        }, null);
        return response.Rows.ToList();
    }

    private static ServiceProvider RepositoryServices(Action<SchemataInsightBuilder> configure) {
        Person[] people = [
            new() { Name = "junior", Age = 12 },
            new() { Name = "mature", Age = 34 },
            new() { Name = "senior", Age = 56 },
            new() { Name = "elder", Age = 78 },
        ];

        var repository = new Mock<IRepository<Person>>();
        repository.As<IExpressionPredicateProvider<Person>>()
                  .Setup(provider => provider.Prepare(It.IsAny<Expression<Func<Person, bool>>>(),
                      It.IsAny<Expression<Func<Person, Person>>>()))
                  .Returns((Expression<Func<Person, bool>> predicate, Expression<Func<Person, Person>>? _) =>
                      predicate.Body.NodeType == ExpressionType.GreaterThanOrEqual ? predicate : null);
        repository.Setup(r => r.ListAsync<Person>(
                              It.IsAny<Func<IQueryable<Person>, IQueryable<Person>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Person>, IQueryable<Person>> query, CancellationToken ct, QueryOptions _) =>
                           Rows(query(people.AsQueryable()), ct));

        repository.Setup(r => r.CountAsync<Person>(
                              It.IsAny<Func<IQueryable<Person>, IQueryable<Person>>>(),
                              It.IsAny<CancellationToken>(), It.IsAny<QueryOptions>()))
                  .Returns((Func<IQueryable<Person>, IQueryable<Person>> query, CancellationToken _, QueryOptions _) =>
                           ValueTask.FromResult(query(people.AsQueryable()).Count()));

        var services = new ServiceCollection();
        var builder = new SchemataInsightBuilder(new SchemataOptions(), services);
        configure(builder);
        builder.AddRepositorySource<Person, Person>("people", p => p);
        services.AddSchemataInsight();
        services.AddCelExpressions();
        services.AddSingleton(repository.Object);
        services.AddKeyedSingleton<ISourceDriver>(RepositoryDriver.DriverName,
            static (services, _) => new RepositoryDriver(services));

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async IAsyncEnumerable<Person> Rows(
        IEnumerable<Person>                    people,
        [EnumeratorCancellation] CancellationToken ct
    ) {
        foreach (var person in people) {
            ct.ThrowIfCancellationRequested();
            yield return person;
            await Task.Yield();
        }
    }

    public sealed class Person
    {
        public string? Name { get; set; }
        public int     Age  { get; set; }
    }
}
