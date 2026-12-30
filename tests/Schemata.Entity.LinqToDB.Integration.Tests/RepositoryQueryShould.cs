using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Entity.LinqToDB.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Entity.LinqToDB.Integration.Tests;

[Trait("Category", "Integration")]
public class RepositoryQueryShould : IAsyncLifetime
{
    private readonly IntegrationFixture _fixture = new();

    #region IAsyncLifetime Members

    public async Task InitializeAsync() {
        await _fixture.InitializeAsync();

        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            await repository.AddAsync(new() {
                                          Uid      = Guid.NewGuid(),
                                          FullName = "Alice",
                                          Age      = 18,
                                          Grade    = 1,
                                          Name     = "q-alice",
                                      });
            await repository.CommitAsync();
        }

        {
            var (repo2, scope2) = _fixture.CreateScopeWithRepository();
            using (scope2) {
                await repo2.AddAsync(new() {
                                         Uid      = Guid.NewGuid(),
                                         FullName = "Bob",
                                         Age      = 19,
                                         Grade    = 2,
                                         Name     = "q-bob",
                                     });
                await repo2.CommitAsync();
            }
        }

        {
            var (repo3, scope3) = _fixture.CreateScopeWithRepository();
            using (scope3) {
                await repo3.AddAsync(new() {
                                         Uid      = Guid.NewGuid(),
                                         FullName = "Charlie",
                                         Age      = 20,
                                         Grade    = 2,
                                         Name     = "q-charlie",
                                     });
                await repo3.CommitAsync();
            }
        }
    }

    public Task DisposeAsync() { return _fixture.DisposeAsync(); }

    #endregion

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Filter_Exact_Json_String_Members_Before_Paging() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var backend = Assert.IsAssignableFrom<IExpressionPredicateProvider<Student>>(repository);
            const string escaped = "Tiếng\"%_\\";
            (string Name, string[]? Members)[] examples = [
                ("member-00", []), ("member-01", ["ops-2"]), ("member-02", ["OPS"]),
                ("member-03", null), ("member-04", ["ops", escaped]),
                ("member-05", ["ops ", "Tiếng\"XY\\"]), ("member-06", ["ops"]),
                ("member-07", ["ops\0x"]), ("member-08", ["ops\0y"]),
            ];
            foreach (var (name, members) in examples) {
                await repository.AddAsync(new() { Uid = Guid.NewGuid(), Name = name, Members = members });
            }
            await repository.CommitAsync();

            Assert.Equal("member-04", Assert.Single(await Page("ops", 0)));
            Assert.Equal("member-06", Assert.Single(await Page("ops", 1)));
            Assert.Empty(await Page("ops", 2));
            Assert.Equal("member-04", Assert.Single(await Page(escaped, 0)));
            Assert.Equal("member-07", Assert.Single(await Page("ops\0x", 0)));
            Assert.Empty(await Page("ops-not-present", 0));
            Assert.Null(backend.PrepareCollectionMember(row => row.Name, "member-04"));

            async Task<string?[]> Page(string value, int skip) {
                var predicate = backend.PrepareCollectionMember(row => row.Members, value);
                Assert.NotNull(predicate);
                var names = new List<string?>();
                await foreach (var name in repository.ListAsync(q => q.Where(predicate)
                                   .OrderBy(row => row.Name).Skip(skip).Take(1).Select(row => row.Name))) {
                    names.Add(name);
                }
                return names.ToArray();
            }
        }
    }
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Prepared_Predicates_Preserve_Mapped_Selection() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var backend = Assert.IsAssignableFrom<IExpressionPredicateProvider<Student>>(repository);
            string?[] names = ["Ada", "ada", "Ada ", null, "%", "_", "\\", "é", "e\u0301", "Ada\0x", "Ada\0y", "A%_\\'x", "AxxY\\'x"];
            for (var i = 0; i < names.Length; i++) {
                await repository.AddAsync(new() {
                    Uid = new Guid(i + 1, 0, 0, new byte[8]),
                    Name = $"prepared-{i}", FullName = names[i], BinaryName = names[i],
                    Age = i, Score = i == 3 ? null : i, ConvertedScore = i,
                });
            }
            await repository.CommitAsync();

            var reference = await repository.ListAsync<Student>(null).ToListAsync();
            Assert.Equal(names, reference.Where(row => row.Name!.StartsWith("prepared-", StringComparison.Ordinal))
                .OrderBy(row => row.Age).Select(row => row.FullName));
            await Equivalent<Student>(row => row.Age >= 1 && row.Age < 6);
            await Equivalent<Student>(row => row.FullName == null);
            await Equivalent<Student>(row => row.BinaryName != null);
            await Equivalent<Student>(row => row.FullName == "Ada");
            await Equivalent<Student>(row => row.BinaryName == "Ada ");
            await Equivalent<Student>(row => row.FullName != "Ada");
            await Equivalent<Student>(row => !(row.FullName == "Ada") && row.Age >= 1);
            await Equivalent<Student>(row => row.FullName == "%");
            await Equivalent<Student>(row => row.FullName == "A%_\\'x");
            await Equivalent<Student>(row => row.FullName == "é");
            await Equivalent<Student>(row => "Ada\0x" == row.FullName);
            await Equivalent<Student>(row => row.FullName == row.BinaryName);
            await Equivalent<Selection>(row => row.Label == "Ada", source => new() { Id = source.Uid, Label = source.FullName });
            await Equivalent<Student>(row => row.Score == null || row.Score == 2);
            await Equivalent<Student>(row => !(row.Score > 2) && row.Score != 1);
            await Equivalent<Selection>(row => row.Score != 4, source => new() { Id = source.Uid, Score = source.Score });

            Expression<Func<Student, bool>>[] uncertain = [
                row => row.FullName == "\ud800",
                row => row.LocalName == "Ada",
                row => row.FullName!.Contains("%"),
                row => row.FullName!.StartsWith("_"),
                row => row.BinaryName!.EndsWith("\\"),
                row => row.ConvertedScore > 2,
                row => row.Age >= 1 || row.FullName!.Contains("%"),
                row => !(row.Age >= 1 && row.FullName!.StartsWith("_")),
            ];
            foreach (var predicate in uncertain) Assert.Null(backend.Prepare(predicate));

            var entity = Expression.Parameter(typeof(Student), "row");
            var custom = Expression.Equal(Expression.Property(entity, nameof(Student.Age)), Expression.Constant(2),
                liftToNull: false, method: ((Func<int, int, bool>)NotEqual).Method);
            Assert.Null(backend.Prepare(Expression.Lambda<Func<Student, bool>>(custom, entity)));

            async Task Equivalent<T>(Expression<Func<T, bool>> predicate, Expression<Func<Student, T>>? projection = null) {
                var prepared = backend.Prepare(predicate, projection);
                Assert.NotNull(prepared);
                var expected = projection is null
                    ? reference.Cast<T>().Where(predicate.Compile()).Cast<Student>().Select(row => row.Uid).Order()
                    : reference.Select(projection.Compile()).Where(predicate.Compile()).Cast<Selection>().Select(row => row.Id).Order();
                var actual = await repository.ListAsync<T>(source =>
                    (projection is null ? (IQueryable<T>)source : source.Select(projection)).Where(prepared)).ToListAsync();
                var ids = projection is null
                    ? actual.Cast<Student>().Select(row => row.Uid)
                    : actual.Cast<Selection>().Select(row => row.Id);
                Assert.Equal(expected, ids.Order());
            }
        }
    }

    private static bool NotEqual(int left, int right) => left != right;

    private sealed class Selection
    {
        public Guid Id { get; init; }
        public int? Score { get; init; }
        public string? Label { get; init; }
    }

    [Fact]
    public async Task EstimateCountAsync_FilteredSqliteQuery_ReturnsNull() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var count = await repository.EstimateCountAsync(q => q.Where(student => student.Grade == 2));

            Assert.Null(count);
        }
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Guid_Keyset_Uses_The_Same_Order_As_The_Database() {
        var ids = new[] {
            Guid.Parse("00000001-0000-0000-0000-000000000000"),
            Guid.Parse("00000100-0000-0000-0000-000000000000"),
            Guid.Parse("00010000-0000-0000-0000-000000000000"),
            Guid.Parse("01000000-0000-0000-0000-000000000000"),
            Guid.Parse("00000000-0000-0000-0000-000000000001"),
        };
        var (writer, writeScope) = _fixture.CreateScopeWithRepository();
        using (writeScope) {
            foreach (var uid in ids) {
                await writer.AddAsync(new() { Uid = uid, Name = $"guid-{uid:N}" });
            }
            await writer.CommitAsync();
        }

        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var ordered = await repository.ListAsync(q => q.Where(row => ids.Contains(row.Uid))
                                                          .OrderBy(row => row.Uid).Select(row => row.Uid)).ToListAsync();
            var cursor = ordered[1];
            var remaining = await repository.ListAsync(q => q.Where(row => ids.Contains(row.Uid) && row.Uid.CompareTo(cursor) > 0)
                                                            .OrderBy(row => row.Uid).Select(row => row.Uid)).ToListAsync();
            Assert.Equal(ordered.Skip(2), remaining);
        }
    }
}
