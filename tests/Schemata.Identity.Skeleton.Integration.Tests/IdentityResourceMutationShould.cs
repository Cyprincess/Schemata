using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Integration.Tests.Fixtures;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;

namespace Schemata.Identity.Skeleton.Integration.Tests;

[Trait("Layer", "Integration")]
public class IdentityResourceMutationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task User_Owner_Validates_Create_And_Update_Without_Writing_The_Candidate(bool linq) {
        await AssertParityAsync(linq, new SchemataUser { Name = "selected", UserName = "selected" }, "users/selected");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Role_Owner_Validates_Create_And_Update_Without_Writing_The_Candidate(bool linq) {
        await AssertParityAsync(linq, new SchemataRole { Name = "selected", DisplayName = "selected" }, "roles/selected");
    }

    private static async Task AssertParityAsync<TEntity>(bool linq, TEntity candidate, string name)
        where TEntity : class, ICanonicalName, IDescriptive, IConcurrency {
        await using var database = new IdentityDatabase(linq, configure: services =>
            services.AddSingleton<IValidationAdvisor<TEntity>, RejectDescription<TEntity>>());
        await using var scope = database.Services.CreateAsyncScope();
        var owner = scope.ServiceProvider.GetRequiredService<IResourceMutation<TEntity>>();
        candidate.Description = "invalid";
        await AssertRejectedAsync(Operations.Create, () => owner.CreateAsync(candidate));
        Assert.Null(await ReadAsync());

        candidate.Description = "stored";
        Assert.Equal(AdviseResult.Continue, await owner.ValidateAsync(candidate, Operations.Create));
        Assert.Null(await ReadAsync());
        Assert.Equal(MutationResult.Applied, await owner.CreateAsync(candidate));
        var stamp = candidate.Timestamp;

        candidate.Description = "invalid";
        await AssertRejectedAsync(Operations.Update, () => owner.UpdateAsync(candidate));
        candidate.Description = "accepted";
        Assert.Equal(AdviseResult.Continue, await owner.ValidateAsync(candidate, Operations.Update));
        var stored = Assert.IsType<TEntity>(await ReadAsync());
        Assert.Equal(("stored", stamp), (stored.Description, stored.Timestamp));
        Assert.Equal(MutationResult.Applied, await owner.UpdateAsync(candidate));
        Assert.Equal("accepted", (await ReadAsync())?.Description);

        async Task<TEntity?> ReadAsync() {
            await using var reader = database.Services.CreateAsyncScope();
            var repository = reader.ServiceProvider.GetRequiredService<IRepository<TEntity>>();
            return await repository.SingleOrDefaultAsync(query => query.Where(row => row.CanonicalName == name));
        }

        async Task AssertRejectedAsync(Operations operation, System.Func<Task> live) {
            var previewError = await Assert.ThrowsAsync<ValidationException>(() => owner.ValidateAsync(candidate, operation));
            var liveError = await Assert.ThrowsAsync<ValidationException>(live);
            Assert.Equal(("description", $"REJECTED_{operation}"), Violation(previewError));
            Assert.Equal(Violation(liveError), Violation(previewError));
        }
    }

    private static (string?, string?) Violation(ValidationException error) {
        var violation = Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!);
        return (violation.Field, violation.Reason);
    }

    private sealed class RejectDescription<TEntity> : IValidationAdvisor<TEntity> where TEntity : IDescriptive
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext context, Operations operation, TEntity row,
            IList<ErrorFieldViolation> violations, CancellationToken ct = default) {
            if (row.Description == "invalid") {
                violations.Add(new() { Field = "description", Reason = $"REJECTED_{operation}" });
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
