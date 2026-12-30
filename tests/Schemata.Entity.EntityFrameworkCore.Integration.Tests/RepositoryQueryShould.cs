using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Schemata.Entity.EntityFrameworkCore.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Xunit;

namespace Schemata.Entity.EntityFrameworkCore.Integration.Tests;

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
                                          FullName = "Alice",
                                          Age      = 18,
                                          Grade    = 1,
                                          Name     = "alice",
                                      });
            await repository.AddAsync(new() {
                                          FullName = "Bob",
                                          Age      = 19,
                                          Grade    = 2,
                                          Name     = "bob",
                                      });
            await repository.AddAsync(new() {
                                          FullName = "Charlie",
                                          Age      = 20,
                                          Grade    = 2,
                                          Name     = "charlie",
                                      });
            await repository.CommitAsync();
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
            string?[] names = ["Ada", "ada", "Ada ", null, "%", "_", "\\", "é", "e\u0301", "Ada\0x"];
            for (var i = 0; i < names.Length; i++) {
                await repository.AddAsync(new() {
                    Name = $"prepared-{i}", FullName = names[i], BinaryName = names[i],
                    SecondBinaryName = i is 0 or 3 ? names[i] : "Ada",
                    TrimmedName = names[i], ConvertedName = names[i],
                    Age = i, Score = i == 3 ? null : i, ConvertedScore = i,
                });
            }
            await repository.CommitAsync();

            List<Student> reference = [];
            await foreach (var row in repository.ListAsync<Student>(null)) reference.Add(row);

            await Equivalent<Student>(row => row.Age >= 1 && row.Age < 6);
            await Equivalent<Student>(row => row.FullName == null);
            await Equivalent<Student>(row => row.BinaryName != null);
            await Equivalent<Student>(row => row.BinaryName == "Ada");
            await Equivalent<Student>(row => row.BinaryName == "Ada ");
            await Equivalent<Student>(row => row.BinaryName != "Ada");
            await Equivalent<Student>(row => !(row.BinaryName == "Ada") && row.Age >= 1);
            await Equivalent<Student>(row => row.BinaryName == "%");
            await Equivalent<Student>(row => row.BinaryName == "é");
            await Equivalent<Student>(row => row.BinaryName == "Ada\0x");
            await Equivalent<Student>(row => row.BinaryName == row.SecondBinaryName);
            await Equivalent<Student>(row => row.Score == null || row.Score == 2);
            await Equivalent<Student>(row => !(row.Score > 2) && row.Score != 1);
            await Equivalent<Selection>(row => row.Score != 4, source => new() { Id = source.Uid, Score = source.Score });

            Expression<Func<Student, bool>>[] uncertain = [
                row => row.FullName == "Ada",
                row => row.TrimmedName == "Ada",
                row => row.ConvertedName == "Ada",
                row => row.BinaryName == "\ud800",
                row => row.FullName != "Ada",
                row => row.FullName!.Contains("%"),
                row => row.FullName!.StartsWith("_"),
                row => row.BinaryName!.EndsWith("\\"),
                row => row.ConvertedScore > 2,
                row => row.Age >= 1 || row.FullName == "Ada",
                row => !(row.Age >= 1 && row.FullName == "Ada"),
            ];
            foreach (var predicate in uncertain) Assert.Null(backend.Prepare(predicate));

            var entity = Expression.Parameter(typeof(Student), "row");
            var literal = Expression.Equal(Expression.Constant(""), Expression.Constant(" "));
            Assert.Null(backend.Prepare(Expression.Lambda<Func<Student, bool>>(literal, entity)));
            var custom = Expression.Equal(Expression.Property(entity, nameof(Student.Age)), Expression.Constant(2),
                liftToNull: false, method: ((Func<int, int, bool>)NotEqual).Method);
            Assert.Null(backend.Prepare(Expression.Lambda<Func<Student, bool>>(custom, entity)));

            async Task Equivalent<T>(Expression<Func<T, bool>> predicate, Expression<Func<Student, T>>? projection = null) {
                var prepared = backend.Prepare(predicate, projection);
                Assert.NotNull(prepared);
                var expected = projection is null
                    ? reference.Cast<T>().Where(predicate.Compile()).Cast<Student>().Select(row => row.Uid).Order()
                    : reference.Select(projection.Compile()).Where(predicate.Compile()).Cast<Selection>().Select(row => row.Id).Order();

                List<T> actual = [];
                await foreach (var row in repository.ListAsync<T>(source =>
                    (projection is null ? (IQueryable<T>)source : source.Select(projection)).Where(prepared))) actual.Add(row);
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
    }

    [Fact]
    public async Task ListAsync_WithPredicate_ReturnsMatchingEntities() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var results = new List<Student>();
            await foreach (var student in repository.ListAsync(q => q.Where(s => s.Grade == 2))) {
                results.Add(student);
            }

            Assert.Equal(2, results.Count);
            Assert.All(results, s => Assert.Equal(2, s.Grade));
        }
    }

    [Fact]
    public async Task FirstOrDefaultAsync_Found_ReturnsEntity() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var found = await repository.FirstOrDefaultAsync(q => q.Where(s => s.FullName == "Alice"));

            Assert.NotNull(found);
            Assert.Equal("Alice", found.FullName);
        }
    }

    [Fact]
    public async Task FirstOrDefaultAsync_NotFound_ReturnsNull() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var found = await repository.FirstOrDefaultAsync(q => q.Where(s => s.FullName == "Nonexistent"));

            Assert.Null(found);
        }
    }

    [Fact]
    public async Task SingleOrDefaultAsync_Found_ReturnsEntity() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var found = await repository.SingleOrDefaultAsync(q => q.Where(s => s.FullName == "Bob"));

            Assert.NotNull(found);
            Assert.Equal("Bob", found.FullName);
        }
    }

    [Fact]
    public async Task AnyAsync_WithMatch_ReturnsTrue() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var exists = await repository.AnyAsync(q => q.Where(s => s.Age >= 18));

            Assert.True(exists);
        }
    }

    [Fact]
    public async Task AnyAsync_WithNoMatch_ReturnsFalse() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var exists = await repository.AnyAsync(q => q.Where(s => s.Age > 100));

            Assert.False(exists);
        }
    }

    [Fact]
    public async Task CountAsync_ReturnsCorrectCount() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var count = await repository.CountAsync(q => q.Where(s => s.Grade == 2));

            Assert.Equal(2, count);
        }
    }

    [Fact]
    public async Task LongCountAsync_ReturnsCorrectCount() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var count = await repository.LongCountAsync<Student>(null);

            Assert.Equal(3L, count);
        }
    }

    [Fact]
    public async Task EstimateCountAsync_WithoutOptIn_ReturnsNull() {
        var (repository, scope) = _fixture.CreateScopeWithRepository();
        using (scope) {
            var count = await repository.EstimateCountAsync(q => q.Where(student => student.Grade == 2));

            Assert.Null(count);
        }
    }
}
