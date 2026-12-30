using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository.Advisors;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;

namespace Schemata.Entity.Repository.Integration.Tests;

public sealed class MutationAdviceShould
{
    [Theory]
    [InlineData(Operations.Create)]
    [InlineData(Operations.Update)]
    public async Task Mutations_Persist_Without_Validators(Operations operation) {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var host = await CreateHostAsync(connection);
        await using var scope = host.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();
        var candidate = CreateCandidate(operation);

        Assert.Equal(MutationResult.Applied, await MutateAsync(repository, operation, candidate));
        await repository.CommitAsync();

        Assert.Equal("submitted", await ReadValueAsync(host, candidate.Uid));
        if (operation == Operations.Create) {
            await using var db = await host.GetRequiredService<IDbContextFactory<MutationContext>>().CreateDbContextAsync();
            var saved = await db.Set<Entry>().SingleAsync(row => row.Uid == candidate.Uid);
            Assert.NotNull(saved.CreateTime);
            Assert.Equal(saved.CreateTime, saved.UpdateTime);
        }
    }

    [Theory]
    [InlineData(Operations.Create, true)]
    [InlineData(Operations.Update, true)]
    [InlineData(Operations.Create, false)]
    [InlineData(Operations.Update, false)]
    public async Task Explicit_Bypass_Or_Handled_Validation_Allows_The_Write(Operations operation, bool ignoreValidation) {
        var validator = new RejectingValidator(AdviseResult.Handle);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var host = await CreateHostAsync(connection, services => {
            services.AddSingleton<IValidationAdvisor<Entry>>(validator);
            services.AddSingleton<IValidationAdvisor<Entry>>(new ValidationProbe((_, _) => throw new InvalidOperationException("Validation should have stopped."), 1));
        });
        await using var scope = host.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();
        var candidate = CreateCandidate(operation);

        Assert.Equal(MutationResult.Applied, await MutateAsync(repository, operation, candidate, new(IgnoreValidation: ignoreValidation)));
        await repository.CommitAsync();

        Assert.Equal("submitted", await ReadValueAsync(host, candidate.Uid));
        if (ignoreValidation) {
            Assert.Empty(validator.Operations);
        } else {
            Assert.Equal([operation], validator.Operations);
        }
    }

    [Theory]
    [InlineData(Operations.Create, AdviseResult.Block)]
    [InlineData(Operations.Create, AdviseResult.Continue)]
    [InlineData(Operations.Update, AdviseResult.Block)]
    [InlineData(Operations.Update, AdviseResult.Continue)]
    public async Task Violations_Reject_The_Write_Without_A_Final_Validator(Operations operation, AdviseResult result) {
        var validator = new RejectingValidator(result);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var host = await CreateHostAsync(connection, services => services.AddSingleton<IValidationAdvisor<Entry>>(validator));
        await using var scope = host.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();
        var candidate = CreateCandidate(operation);

        var error = await Assert.ThrowsAsync<ValidationException>(() => MutateAsync(repository, operation, candidate));
        await repository.CommitAsync();

        Assert.Equal([operation], validator.Operations);
        var violation = Assert.Single(error.Details!.OfType<BadRequestDetail>().SelectMany(detail => detail.FieldViolations!));
        Assert.Equal(("Value", "REQUIRED"), (violation.Field, violation.Reason));
        Assert.Equal(operation == Operations.Create ? null : "original", await ReadValueAsync(host, candidate.Uid));
    }

    [Fact]
    public async Task Add_Stamps_And_Assigns_Owner_Before_Validation_Then_Clears_Soft_Delete() {
        var now = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
        var deleted = now.UtcDateTime.AddDays(-1);
        var assignments = new List<string>();
        var entry = new Entry { Name = "new", Value = "submitted", DeleteTime = deleted, RecordAssignment = assignments.Add };
        var validated = false;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var host = await CreateHostAsync(connection, services => {
            services.AddSingleton<TimeProvider>(new FakeTimeProvider(now));
            services.AddSingleton<IOwnerResolver<Entry>>(new ResolveOwner(() => {
                Assert.Collection(assignments,
                    name => Assert.Equal(nameof(Entry.Uid), name),
                    name => Assert.Contains(name, new[] { nameof(Entry.CreateTime), nameof(Entry.UpdateTime) }),
                    name => Assert.Contains(name, new[] { nameof(Entry.CreateTime), nameof(Entry.UpdateTime) }),
                    name => Assert.Equal(nameof(Entry.Timestamp), name),
                    name => Assert.Equal(nameof(Entry.CanonicalName), name));
                Assert.NotEqual(assignments[1], assignments[2]);
                Assert.NotEqual(Guid.Empty, entry.Uid);
                Assert.NotEqual(Guid.Empty, entry.Timestamp);
                Assert.Equal((now.UtcDateTime, now.UtcDateTime), (entry.CreateTime, entry.UpdateTime));
                Assert.Equal("entries/new", entry.CanonicalName);
                return "principals/staff";
            }));
            services.AddSingleton<IValidationAdvisor<Entry>>(new ValidationProbe((operation, candidate) => {
                Assert.Equal(Operations.Create, operation);
                Assert.Equal(("entries/new", "principals/staff"), (candidate.CanonicalName, candidate.Owner));
                Assert.Equal(deleted, candidate.DeleteTime);
                validated = true;
            }));
        }, useOwner: true);
        await using var scope = host.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<Entry>>();

        Assert.Equal(MutationResult.Applied, await repository.AddAsync(entry));
        await repository.CommitAsync();

        await using var db = await host.GetRequiredService<IDbContextFactory<MutationContext>>().CreateDbContextAsync();
        var saved = await db.Set<Entry>().SingleAsync(row => row.Uid == entry.Uid);
        Assert.Equal(("entries/new", "principals/staff", "submitted"), (saved.CanonicalName, saved.Owner, saved.Value));
        Assert.True(validated);
        Assert.Null(saved.DeleteTime);
        Assert.Equal((entry.Uid, entry.Timestamp), (saved.Uid, saved.Timestamp));
        Assert.Equal((now.UtcDateTime, now.UtcDateTime), (saved.CreateTime, saved.UpdateTime));
    }

    private static readonly Guid ExistingUid = new("2bb59692-c049-4541-bcdd-305362e1cbfb");

    private static Entry CreateCandidate(Operations operation) => new() {
        Uid = operation == Operations.Create ? Guid.Empty : ExistingUid,
        Name = operation == Operations.Create ? "new" : "existing",
        Value = "submitted",
    };

    private static Task<MutationResult> MutateAsync(IRepository<Entry> repository, Operations operation, Entry entry, MutationOptions options = default) =>
        operation == Operations.Create ? repository.AddAsync(entry, options: options) : repository.UpdateAsync(entry, options: options);

    private static async Task<ServiceProvider> CreateHostAsync(SqliteConnection connection,
        Action<IServiceCollection>? configure = null, bool useOwner = false) {
        var services = new ServiceCollection();
        services.AddDbContextFactory<MutationContext>(options => options.UseSqlite(connection));
        var repository = services.AddRepository<Entry, EfCoreRepository<MutationContext, Entry>>();
        if (useOwner) {
            repository.UseOwner();
        }
        configure?.Invoke(services);
        var host = services.BuildServiceProvider();
        try {
            await using var db = await host.GetRequiredService<IDbContextFactory<MutationContext>>().CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.Add(new Entry { Uid = ExistingUid, Name = "existing", Value = "original" });
            await db.SaveChangesAsync();
            return host;
        } catch {
            await host.DisposeAsync();
            throw;
        }
    }

    private static async Task<string?> ReadValueAsync(IServiceProvider host, Guid uid) {
        await using var db = await host.GetRequiredService<IDbContextFactory<MutationContext>>().CreateDbContextAsync();
        return await db.Set<Entry>().Where(row => row.Uid == uid).Select(row => row.Value).SingleOrDefaultAsync();
    }

    private sealed class RejectingValidator(AdviseResult result) : IValidationAdvisor<Entry>
    {
        public List<Operations> Operations { get; } = [];

        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, Entry entity, IList<ErrorFieldViolation> errors, CancellationToken ct) {
            Operations.Add(operation);
            errors.Add(new() { Field = "Value", Reason = "REQUIRED" });
            return Task.FromResult(result);
        }
    }

    private sealed class ValidationProbe(Action<Operations, Entry> validate, int order = 0) : IValidationAdvisor<Entry>
    {
        public int Order => order;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, Entry entity, IList<ErrorFieldViolation> errors, CancellationToken ct) {
            validate(operation, entity);
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class ResolveOwner(Func<string> resolve) : IOwnerResolver<Entry>
    {
        public ValueTask<string?> ResolveAsync(CancellationToken ct) => ValueTask.FromResult<string?>(resolve());
    }

    private sealed class MutationContext(DbContextOptions<MutationContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Entry>().HasKey(row => row.Uid);
    }

    [CanonicalName("entries/{entry}")]
    private sealed class Entry : IIdentifier, ICanonicalName, IOwnable, IConcurrency, ITimestamp, ISoftDelete
    {
        internal Action<string>? RecordAssignment { get; init; }

        public Guid Uid {
            get;
            set {
                field = value;
                RecordAssignment?.Invoke(nameof(Uid));
            }
        }

        public Guid Timestamp {
            get;
            set {
                field = value;
                RecordAssignment?.Invoke(nameof(Timestamp));
            }
        }

        public string? Name { get; set; }

        public string? CanonicalName {
            get;
            set {
                field = value;
                RecordAssignment?.Invoke(nameof(CanonicalName));
            }
        }

        public string? Owner { get; set; }
        public string Value { get; set; } = string.Empty;

        public DateTime? CreateTime {
            get;
            set {
                field = value;
                RecordAssignment?.Invoke(nameof(CreateTime));
            }
        }

        public DateTime? UpdateTime {
            get;
            set {
                field = value;
                RecordAssignment?.Invoke(nameof(UpdateTime));
            }
        }

        public DateTime? DeleteTime { get; set; }
        public DateTime? PurgeTime { get; set; }
    }
}
