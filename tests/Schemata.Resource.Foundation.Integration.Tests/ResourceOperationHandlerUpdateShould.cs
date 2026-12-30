using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Resource.Foundation.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ResourceOperationHandlerUpdateShould
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "uid, update_time")]
    [InlineData(true, "uid, update_time")]
    public async Task Empty_Effective_Mask_Returns_Current_Detail_Without_A_Commit(bool linq, string mask) {
        await using var database = new FreshnessDatabase(linq);
        await database.SeedAsync();
        var before = Assert.IsType<FreshnessWidget>(await database.ReadAsync());
        var initial = Assert.IsType<FreshnessDetail>(await database.GetAsync());
        Assert.NotNull(initial.EntityTag);
        database.Clock.Now = database.Clock.Now.AddDays(1);

        var result = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            Label = "ignored", Note = "ignored", UpdateMask = mask, EntityTag = initial.EntityTag,
        }));
        var after = Assert.IsType<FreshnessWidget>(await database.ReadAsync());

        Assert.Equal((before.Label, before.Note, before.Timestamp, before.UpdateTime),
            (after.Label, after.Note, after.Timestamp, after.UpdateTime));
        Assert.Equal((before.CanonicalName, before.Label, before.Note, before.Timestamp, before.UpdateTime, initial.EntityTag),
            (result.CanonicalName, result.Label, result.Note, result.Timestamp, result.UpdateTime, result.EntityTag));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "uid, update_time")]
    [InlineData(true, "uid, update_time")]
    public async Task Empty_Effective_Mask_Preserves_A_Usable_Tag_When_The_Projection_Omits_The_Stamp(bool linq, string mask) {
        await using var database = new FreshnessDatabase(linq, omitProjectedStamp: true);
        await database.SeedAsync();
        var initial = Assert.IsType<FreshnessDetail>(await database.GetAsync());
        Assert.NotNull(initial.EntityTag);

        var unchanged = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            Label = "ignored", UpdateMask = mask, EntityTag = initial.EntityTag,
        }));
        Assert.Equal((initial.Label, initial.Timestamp, initial.EntityTag),
            (unchanged.Label, unchanged.Timestamp, unchanged.EntityTag));
        Assert.Equal(0, database.Commits.Count);

        var written = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            Label = "confirmed", UpdateMask = "label", EntityTag = unchanged.EntityTag,
        }));
        Assert.Equal("confirmed", written.Label);
        await Assert.ThrowsAsync<AbortedException>(() => database.UpdateAsync(new() {
            Label = "stale", UpdateMask = "label", EntityTag = unchanged.EntityTag,
        }));
        Assert.Equal("confirmed", (await database.ReadAsync())?.Label);
        Assert.Equal(1, database.Commits.Count);
    }

    [Theory]
    [InlineData(false, null, "   ", "retained")]
    [InlineData(true, null, "   ", "retained")]
    [InlineData(false, "*", null, null)]
    [InlineData(true, "*", null, null)]
    [InlineData(false, "label", "ignored", "retained")]
    [InlineData(true, "label", "ignored", "retained")]
    public async Task Nonempty_Or_Omitted_Masks_Write_With_Distinct_Mapping_Rules(bool linq, string? mask, string? note, string? expected) {
        await using var database = new FreshnessDatabase(linq);
        await database.SeedAsync();
        var before = Assert.IsType<FreshnessWidget>(await database.ReadAsync());
        database.Clock.Now = database.Clock.Now.AddDays(1);

        var result = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            Label = "changed", Note = note, UpdateMask = mask,
        }));
        var after = Assert.IsType<FreshnessWidget>(await database.ReadAsync());

        Assert.Equal(("changed", expected, database.Clock.Now.UtcDateTime), (after.Label, after.Note, after.UpdateTime));
        Assert.NotEqual(before.Timestamp, after.Timestamp);
        Assert.Equal((after.Label, after.Note, after.Timestamp, after.UpdateTime),
            (result.Label, result.Note, result.Timestamp, result.UpdateTime));
        Assert.Equal(1, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_Mask_Does_Not_Bypass_Exists_Or_Freshness_Checks(bool linq) {
        const string missing = "widgets/missing";
        await using var database = new FreshnessDatabase(linq);
        await database.SeedAsync();
        var before = Assert.IsType<FreshnessWidget>(await database.ReadAsync());
        database.Clock.Now = database.Clock.Now.AddDays(1);

        await Assert.ThrowsAsync<NotFoundException>(() => database.UpdateAsync(new() { UpdateMask = "" }, missing));
        var stale = await Assert.ThrowsAsync<AbortedException>(() => database.UpdateAsync(new() {
            Label = "ignored", UpdateMask = "", EntityTag = "W/\"stale\"",
        }));
        Assert.Equal(ErrorReasons.ConcurrencyMismatch, Assert.Single(stale.Details!.OfType<ErrorInfoDetail>()).Reason);
        var after = Assert.IsType<FreshnessWidget>(await database.ReadAsync());
        Assert.Equal((before.Label, before.Timestamp, before.UpdateTime), (after.Label, after.Timestamp, after.UpdateTime));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_Mask_Preserves_Request_Validation_And_Entity_Access_Checks(bool linq) {
        await using var database = new FreshnessDatabase(linq, services => {
            services.AddSingleton<IValidationAdvisor<FreshnessRequest>, RejectInvalidLabel>();
            services.AddSingleton<IResourceUpdateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>, RequireWriteAccess>();
        });
        await database.SeedAsync();
        var before = Assert.IsType<FreshnessWidget>(await database.ReadAsync());

        var allowed = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, "writer")], "test"));
        var invalid = await Assert.ThrowsAsync<ValidationException>(() =>
            database.UpdateAsync(new() { Label = "invalid", UpdateMask = "" }, principal: allowed));
        var violation = Assert.Single(Assert.Single(invalid.Details!.OfType<BadRequestDetail>()).FieldViolations!);
        Assert.Equal(("label", "INVALID_LABEL"), (violation.Field, violation.Reason));
        await Assert.ThrowsAsync<PermissionDeniedException>(() => database.UpdateAsync(new() { Label = "valid", UpdateMask = "" }));

        var after = Assert.IsType<FreshnessWidget>(await database.ReadAsync());
        Assert.Equal((before.Label, before.Timestamp, before.UpdateTime), (after.Label, after.Timestamp, after.UpdateTime));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, "uid")]
    [InlineData(true, "uid")]
    public async Task Allow_Missing_Creates_The_Addressed_Resource_From_The_Full_Request(bool linq, string mask) {
        const string name = "widgets/created";
        await using var database = new FreshnessDatabase(linq);
        var result = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            AllowMissing = true, UpdateMask = mask, Label = "created", Note = "applied",
        }, name));
        var created = Assert.IsType<FreshnessWidget>(await database.ReadAsync(name));
        Assert.Equal((name, "created", "applied", database.Clock.Now.UtcDateTime),
            (created.CanonicalName, created.Label, created.Note, created.CreateTime));
        Assert.Equal((name, created.Label, created.Note, created.Timestamp),
            (result.CanonicalName, result.Label, result.Note, result.Timestamp));
        Assert.NotNull(result.EntityTag);
        Assert.Equal(1, database.Commits.Count);
    }

    private sealed class RejectInvalidLabel : IValidationAdvisor<FreshnessRequest>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, FreshnessRequest request,
            IList<ErrorFieldViolation> errors, CancellationToken ct = default) {
            if (request.Label == "invalid") {
                errors.Add(new() { Field = "label", Reason = "INVALID_LABEL" });
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class RequireWriteAccess : IResourceUpdateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, FreshnessRequest request, FreshnessWidget entity,
            ClaimsPrincipal? principal, HandledResponse<UpdateResultBase<FreshnessDetail>> handled, CancellationToken ct = default) =>
            principal?.Identity?.Name == "writer"
                ? Task.FromResult(AdviseResult.Continue)
                : throw new PermissionDeniedException();
    }
}
