using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Entity.Repository;
using Schemata.Resource.Foundation.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class AdviceFreshnessShould
{
    [Theory]
    [InlineData("default", false)]
    [InlineData("default", true)]
    [InlineData("replacement", false)]
    [InlineData("tagged replacement", false)]
    [InlineData("handled", false)]
    [InlineData("tagged handled", false)]
    [InlineData("handled", true)]
    public async Task Get_Tag_Agrees_With_Conditional_Writes_And_Is_Computed_At_Most_Once(string path, bool direct) {
        var tags = new CountingTags();
        await using var database = new FreshnessDatabase(false, services => {
            services.AddSingleton<IEntityTagProvider>(tags);
            if (path is "replacement" or "tagged replacement") {
                services.Replace(ServiceDescriptor.Transient<IRequestHandler<GetResourceQueryRequest<FreshnessWidget, FreshnessDetail>, GetResultBase<FreshnessDetail>>>(
                    sp => new ReplacementGet(sp.GetRequiredService<IRepository<FreshnessWidget>>(), path == "tagged replacement")));
            } else if (path is "handled" or "tagged handled") {
                services.AddSingleton<IResourceGetAdvisor<FreshnessWidget, FreshnessDetail>>(new HandledGet(path == "tagged handled"));
            }
        }, omitProjectedStamp: path == "default");
        await database.SeedAsync();
        var original = Assert.IsType<FreshnessWidget>(await database.ReadAsync());

        var initial = Assert.IsType<FreshnessDetail>(await database.GetAsync(direct));
        Assert.Equal(CountingTags.Format(original.Timestamp), initial.EntityTag);
        Assert.Equal(path.StartsWith("tagged", StringComparison.Ordinal) ? 0 : 1, tags.Calls);
        Assert.Equal(path == "default" ? typeof(FreshnessWidget) : path.StartsWith("tagged", StringComparison.Ordinal)
            ? null : typeof(FreshnessDetail), tags.LastSource);

        var written = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            Label = "confirmed", UpdateMask = "label", EntityTag = initial.EntityTag,
        }));
        Assert.Equal("confirmed", written.Label);
        await Assert.ThrowsAsync<AbortedException>(() => database.UpdateAsync(new() {
            Label = "stale", UpdateMask = "label", EntityTag = initial.EntityTag,
        }));
        var persisted = Assert.IsType<FreshnessWidget>(await database.ReadAsync());
        Assert.Equal("confirmed", persisted.Label);
        Assert.NotEqual(original.Timestamp, persisted.Timestamp);
        Assert.Equal(1, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authoritative_Null_Tag_Does_Not_Use_The_Detail_As_A_Second_Source(bool direct) {
        var tags = new CountingTags { SuppressEntityTag = true };
        await using var database = new FreshnessDatabase(false, services => services.AddSingleton<IEntityTagProvider>(tags));
        await database.SeedAsync();

        var result = Assert.IsType<FreshnessDetail>(await database.GetAsync(direct));
        Assert.Null(result.EntityTag);
        Assert.Equal(1, tags.Calls);
        Assert.Equal(typeof(FreshnessWidget), tags.LastSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_Mask_Preserves_An_Authoritative_Null_Tag(bool linq) {
        var tags = new CountingTags { SuppressEntityTag = true };
        await using var database = new FreshnessDatabase(linq, services => services.AddSingleton<IEntityTagProvider>(tags));
        await database.SeedAsync();

        var result = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            Label = "ignored", UpdateMask = "", AllowMissing = true,
        }));
        Assert.Null(result.EntityTag);
        Assert.Equal("initial", result.Label);
        Assert.Equal(1, tags.Calls);
        Assert.Equal(typeof(FreshnessWidget), tags.LastSource);
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"custom\"")]
    public async Task Update_Replacement_Fills_Only_A_Missing_Tag(string? supplied) {
        var tags = new CountingTags();
        await using var database = new FreshnessDatabase(false, services => {
            services.AddSingleton<IEntityTagProvider>(tags);
            services.Replace(ServiceDescriptor.Scoped<
                IRequestHandler<UpdateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail>, UpdateResultBase<FreshnessDetail>>>(
                    sp => new ReplacementUpdate(sp.GetRequiredService<IRepository<FreshnessWidget>>(), supplied)));
        });
        await database.SeedAsync();
        var original = Assert.IsType<FreshnessWidget>(await database.ReadAsync());

        var result = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() { UpdateMask = "" }));
        Assert.Equal((original.Label, supplied ?? CountingTags.Format(original.Timestamp)), (result.Label, result.EntityTag));
        Assert.Equal(supplied is null ? 1 : 0, tags.Calls);
        Assert.Equal(0, database.Commits.Count);
    }

    private sealed class CountingTags : IEntityTagProvider
    {
        public bool SuppressEntityTag { get; init; }
        public int Calls { get; private set; }
        public Type? LastSource { get; private set; }

        public string? GetEntityTag<TEntity, TDetail>(TDetail? source, AdviceContext ctx)
            where TEntity : class, ICanonicalName
            where TDetail : class, ICanonicalName {
            Calls++;
            LastSource = source?.GetType();
            return source is IConcurrency concurrency && !(SuppressEntityTag && source is FreshnessWidget)
                ? Format(concurrency.Timestamp) : null;
        }

        public static string Format(Guid stamp) => $"\"{stamp:N}\"";
    }

    private static FreshnessDetail Project(FreshnessWidget entity, bool tagged) => new() {
        CanonicalName = entity.CanonicalName,
        Label = entity.Label,
        Timestamp = entity.Timestamp,
        EntityTag = tagged ? CountingTags.Format(entity.Timestamp) : null,
    };

    private sealed class ReplacementGet(IRepository<FreshnessWidget> repository, bool tagged)
        : IRequestHandler<GetResourceQueryRequest<FreshnessWidget, FreshnessDetail>, GetResultBase<FreshnessDetail>>
    {
        public async Task<GetResultBase<FreshnessDetail>> HandleAsync(GetResourceQueryRequest<FreshnessWidget, FreshnessDetail> request,
            AdviceContext context, CancellationToken ct = default) {
            var entity = await repository.SingleOrDefaultAsync(q => q.Where(row => row.CanonicalName == request.Request.CanonicalName), ct);
            return new() { Detail = entity is null ? null : Project(entity, tagged) };
        }
    }

    private sealed class ReplacementUpdate(IRepository<FreshnessWidget> repository, string? tag)
        : IRequestHandler<UpdateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail>, UpdateResultBase<FreshnessDetail>>
    {
        public async Task<UpdateResultBase<FreshnessDetail>> HandleAsync(
            UpdateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail> request, AdviceContext context, CancellationToken ct = default) {
            var entity = await repository.SingleOrDefaultAsync(q => q.Where(row => row.CanonicalName == request.Name), ct);
            if (entity is null) {
                throw new NotFoundException();
            }
            var detail = Project(entity, tagged: false);
            detail.EntityTag = tag;
            return new() { Detail = detail };
        }
    }

    private sealed class HandledGet(bool tagged) : IResourceGetAdvisor<FreshnessWidget, FreshnessDetail>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, GetRequest request, FreshnessWidget entity,
            ClaimsPrincipal? principal, HandledResponse<GetResultBase<FreshnessDetail>> handled, CancellationToken ct = default) {
            handled.SetResponse(new() { Detail = Project(entity, tagged) });
            return Task.FromResult(AdviseResult.Handle);
        }
    }
}
