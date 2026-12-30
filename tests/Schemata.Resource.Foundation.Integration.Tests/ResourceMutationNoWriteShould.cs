using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Mapster;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Caching.Skeleton;
using Schemata.Core;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Foundation.Integration.Tests.Fixtures;
using Schemata.Resource.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class ResourceMutationNoWriteShould
{
    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("allow_missing")]
    public async Task Selected_Owner_Rejects_The_Same_Candidate_For_Live_And_Preview(string path) {
        await using var database = new FreshnessDatabase(false,
            services => services.AddScoped<IResourceMutation<FreshnessWidget>, RestrictedOwner>());
        await database.SeedAsync();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, "writer")], "test"));
        var name = path == "update" ? FreshnessDatabase.Name : "widgets/blocked";
        var before = await database.ReadAsync();

        foreach (var validateOnly in new[] { false, true }) {
            var request = new FreshnessRequest {
                Label = "blocked", ValidateOnly = validateOnly, AllowMissing = path == "allow_missing", UpdateMask = "label",
            };
            var failure = await Assert.ThrowsAsync<FailedPreconditionException>(() => path == "create"
                ? database.CreateAsync(request, principal)
                : database.UpdateAsync(request, name, principal));
            Assert.Equal(path == "update" ? "UPDATE_BLOCKED" : "CREATE_BLOCKED",
                Assert.Single(failure.Details!.OfType<ErrorInfoDetail>()).Reason);
        }

        var stored = await database.ReadAsync();
        Assert.Equal((before?.Label, before?.Timestamp), (stored?.Label, stored?.Timestamp));
        Assert.Null(await database.ReadAsync("widgets/blocked"));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repository_Handle_Without_A_Write_Returns_No_Detail_In_Both_Modes(bool linq) {
        await using var database = new FreshnessDatabase(linq, services => {
            services.AddScoped<IRepositoryAddAdvisor<FreshnessWidget>, HandleCandidate>();
            services.AddScoped<IRepositoryUpdateAdvisor<FreshnessWidget>, HandleCandidate>();
        });
        await database.SeedAsync();
        var before = await database.ReadAsync();

        foreach (var preview in new[] { false, true }) {
            Assert.Null(await database.CreateAsync(new() { Label = "handled", ValidateOnly = preview }));
            Assert.Null(await database.UpdateAsync(new() { Label = "handled", ValidateOnly = preview, UpdateMask = "label" }));
            Assert.Null(await database.UpdateAsync(new() { Label = "handled", ValidateOnly = preview, AllowMissing = true }, "widgets/handled"));
        }

        Assert.Null(await database.ReadAsync("widgets/handled"));
        var stored = await database.ReadAsync();
        Assert.Equal((before?.Label, before?.Timestamp), (stored?.Label, stored?.Timestamp));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_Uses_Consumer_Naming_And_Rejects_An_Absent_Leaf_In_Both_Modes(bool linq) {
        await using var database = new FreshnessDatabase(linq);
        foreach (var preview in new[] { false, true }) {
            var error = await Assert.ThrowsAsync<ValidationException>(() => database.CreateAsync(new() {
                Name = "untrusted", CanonicalName = "widgets/untrusted", ValidateOnly = preview,
            }));
            Assert.Equal("name", Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!).Field);
        }
        var candidate = Assert.IsType<FreshnessDetail>(await database.CreateAsync(new() {
            Label = "supplied-by-app", Name = "untrusted", ValidateOnly = true,
        }));
        Assert.Equal(("widgets/supplied-by-app", "supplied-by-app"), (candidate.CanonicalName, candidate.Label));
        Assert.Null(candidate.CreateTime);
        Assert.Null(await database.ReadAsync("widgets/supplied-by-app"));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_Of_Empty_Mask_Keeps_The_Current_Values_And_Does_Not_Write(bool linq) {
        await using var database = new FreshnessDatabase(linq);
        await database.SeedAsync();
        var initial = Assert.IsType<FreshnessDetail>(await database.GetAsync());
        database.Clock.Now = database.Clock.Now.AddDays(1);

        var preview = Assert.IsType<FreshnessDetail>(await database.UpdateAsync(new() {
            Label = "ignored", ValidateOnly = true, UpdateMask = "uid, update_time", EntityTag = initial.EntityTag,
        }));

        Assert.Equal((initial.Label, initial.Note, initial.CreateTime), (preview.Label, preview.Note, preview.CreateTime));
        Assert.Equal(Guid.Empty, preview.Timestamp);
        Assert.Null(preview.UpdateTime);
        Assert.Null(preview.EntityTag);
        Assert.Equal(initial.Timestamp, (await database.ReadAsync())?.Timestamp);
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_Validates_Request_Id_Without_Reserving_Idempotency_State(bool update) {
        var cache = new Mock<ICacheProvider>(MockBehavior.Strict);
        cache.Setup(provider => provider.GetAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync((byte[]?)null);
        await using var database = new FreshnessDatabase(false, services => services.AddSingleton(cache.Object));
        await database.SeedAsync();
        var invalid = await Assert.ThrowsAsync<ValidationException>(() => Invoke("bad\tid"));
        Assert.Equal(ErrorReasons.InvalidRequestId,
            Assert.Single(Assert.Single(invalid.Details!.OfType<BadRequestDetail>()).FieldViolations!).Reason);
        Assert.Equal("preview", (await Invoke("opaque-id"))?.Label);
        Assert.Equal("initial", (await database.ReadAsync())?.Label);
        Assert.Null(await database.ReadAsync("widgets/preview"));
        Assert.Equal(0, database.Commits.Count);

        Task<FreshnessDetail?> Invoke(string id) {
            var request = new FreshnessRequest { ValidateOnly = true, RequestId = id, Label = "preview" };
            return update ? database.UpdateAsync(request) : database.CreateAsync(request);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Identified_Write_And_Preview_Reject_An_Authenticated_Caller_Without_A_Stable_Id(bool update) {
        await using var database = new FreshnessDatabase(false, services =>
            services.AddSingleton(new Mock<ICacheProvider>(MockBehavior.Strict).Object));
        await database.SeedAsync();
        var caller = new ClaimsPrincipal(new ClaimsIdentity("test"));

        foreach (var preview in new[] { false, true }) {
            var request = new FreshnessRequest { ValidateOnly = preview, RequestId = "identified", Label = "candidate" };
            await Assert.ThrowsAsync<UnauthenticatedException>(() => update
                ? database.UpdateAsync(request, principal: caller)
                : database.CreateAsync(request, caller));
        }

        Assert.Equal("initial", (await database.ReadAsync())?.Label);
        Assert.Null(await database.ReadAsync("widgets/candidate"));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Identified_Preview_Checks_Finalized_And_Pending_Payloads_Without_Replaying(bool update, bool pending) {
        var observer = new CommitFailure();
        await using var database = new FreshnessDatabase(false, services => {
            services.AddMemoryCacheProvider();
            services.Configure<SchemataResourceOptions>(options => options.IdempotencyPendingWait = TimeSpan.Zero);
            services.AddSingleton<IRepositoryCommittedAdvisor<FreshnessWidget>>(observer);
        });
        await database.SeedAsync();
        observer.Fail = pending;
        var caller = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "writer")], "test"));
        var address = update ? FreshnessDatabase.Name : "widgets/candidate";

        if (pending) {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke("candidate"));
        } else {
            var live = Assert.IsType<FreshnessDetail>(await Invoke("candidate"));
            Assert.NotEqual(Guid.Empty, live.Timestamp);
        }

        var stored = Assert.IsType<FreshnessWidget>(await database.ReadAsync(address));
        Assert.Equal("candidate", stored.Label);
        var matching = Assert.IsType<FreshnessDetail>(await Invoke("candidate", preview: true));
        Assert.Equal((address, "candidate", Guid.Empty), (matching.CanonicalName, matching.Label, matching.Timestamp));

        foreach (var preview in new[] { false, true }) {
            var conflict = Violation(await Assert.ThrowsAsync<ValidationException>(() => Invoke("changed", preview)));
            Assert.Equal(("request_id", ErrorReasons.RequestIdPayloadMismatch), (conflict.Field, conflict.Reason));
        }

        if (pending) {
            await Assert.ThrowsAsync<AbortedException>(() => Invoke("candidate"));
        } else {
            Assert.Equal(stored.Timestamp, (await Invoke("candidate"))?.Timestamp);
        }

        var after = Assert.IsType<FreshnessWidget>(await database.ReadAsync(address));
        Assert.Equal((stored.Label, stored.Timestamp), (after.Label, after.Timestamp));
        Assert.Null(await database.ReadAsync("widgets/changed"));
        Assert.Equal(1, database.Commits.Count);

        Task<FreshnessDetail?> Invoke(string label, bool preview = false) {
            var request = new FreshnessRequest { ValidateOnly = preview, RequestId = "identified", Label = label };
            return update ? database.UpdateAsync(request, principal: caller) : database.CreateAsync(request, caller);
        }
    }

    [Theory]
    [InlineData("create", "candidate:request-Create:entity-Create")]
    [InlineData("update", "candidate:request-Update:entity-Update")]
    [InlineData("allow_missing", "candidate:request-Update:entity-Create")]
    public async Task Successful_Preview_Uses_The_Request_And_Entity_Intent_Once(string path, string expected) {
        await using var database = new FreshnessDatabase(false, services => {
            services.AddSingleton<IValidationAdvisor<FreshnessRequest>, DescribeValidatedRequest>();
            services.AddSingleton<IValidationAdvisor<FreshnessWidget>, DescribeValidatedEntity>();
        });
        await database.SeedAsync();
        var address = path switch {
            "update" => FreshnessDatabase.Name,
            "allow_missing" => "widgets/addressed",
            _ => "widgets/admitted",
        };
        var before = await database.ReadAsync();

        var preview = new FreshnessRequest {
            Note = "candidate", Label = "admitted", ValidateOnly = true, AllowMissing = path == "allow_missing", UpdateMask = "note",
        };
        var detail = Assert.IsType<FreshnessDetail>(path == "create"
            ? await database.CreateAsync(preview)
            : await database.UpdateAsync(preview, address));

        Assert.Equal((address, expected), (detail.CanonicalName, detail.Note));
        var stored = await database.ReadAsync();
        Assert.Equal((before?.Label, before?.Note, before?.Timestamp), (stored?.Label, stored?.Note, stored?.Timestamp));
        Assert.Null(await database.ReadAsync("widgets/admitted"));
        Assert.Null(await database.ReadAsync("widgets/addressed"));
        Assert.Equal(0, database.Commits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_And_Live_Keep_Request_Entity_And_Target_Failures_Distinct(bool preview) {
        await using var database = new FreshnessDatabase(false, services => {
            services.AddSingleton<IValidationAdvisor<FreshnessRequest>, RejectRequest>();
            services.AddSingleton<IValidationAdvisor<FreshnessWidget>, RejectEntity>();
            services.AddSingleton<IResourceUpdateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>, AuthorizeUpdate>();
        });
        await database.SeedAsync();
        var current = Assert.IsType<FreshnessDetail>(await database.GetAsync());
        var writer = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name, "writer")], "test"));

        await Assert.ThrowsAsync<NotFoundException>(() => database.UpdateAsync(new() { ValidateOnly = preview },
            "widgets/missing", writer));
        await Assert.ThrowsAsync<PermissionDeniedException>(() => database.UpdateAsync(new() {
            ValidateOnly = preview, EntityTag = "stale", Label = "new",
        }));
        await Assert.ThrowsAsync<AbortedException>(() => database.UpdateAsync(new() {
            ValidateOnly = preview, EntityTag = "stale", Label = "new",
        }, principal: writer));
        var invalidMask = await Assert.ThrowsAsync<ValidationException>(() => database.UpdateAsync(new() {
            ValidateOnly = preview, UpdateMask = "unknown_field", Label = "new", EntityTag = current.EntityTag,
        }, principal: writer));
        Assert.Equal("update_mask", Violation(invalidMask).Field);

        var request = await Assert.ThrowsAsync<ValidationException>(() => database.CreateAsync(new() {
            ValidateOnly = preview, Label = "new", Note = "invalid-request",
        }, writer));
        var entity = await Assert.ThrowsAsync<ValidationException>(() => database.CreateAsync(new() {
            ValidateOnly = preview, Label = "new", Note = "invalid-entity",
        }, writer));
        Assert.Equal("REQUEST_RULE", Violation(request).Reason);
        Assert.Equal("ENTITY_RULE", Violation(entity).Reason);

        var upsertRequest = await Assert.ThrowsAsync<ValidationException>(() => database.UpdateAsync(new() {
            ValidateOnly = preview, AllowMissing = true, Label = "new", Note = "invalid-upsert-request",
        }, "widgets/new", writer));
        var upsertEntity = await Assert.ThrowsAsync<ValidationException>(() => database.UpdateAsync(new() {
            ValidateOnly = preview, AllowMissing = true, Label = "new", Note = "invalid-upsert-entity",
        }, "widgets/new", writer));
        Assert.Equal("REQUEST_RULE", Violation(upsertRequest).Reason);
        Assert.Equal("ENTITY_RULE", Violation(upsertEntity).Reason);

        Assert.Null(await database.ReadAsync("widgets/new"));
        Assert.Equal("initial", (await database.ReadAsync())?.Label);
        Assert.Equal(0, database.Commits.Count);
    }

    [Fact]
    public async Task Create_With_Separate_Dto_Authorizes_The_Dispatched_Parent_In_Both_Modes() {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSchemataJsonSerializer(_ => { });
        services.AddDbContextFactory<ParentDatabase>(options =>
            options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
        services.AddRepository<ParentedRecord, EfCoreRepository<ParentDatabase, ParentedRecord>>();
        services.AddSingleton<IRepositoryAddAdvisor<ParentedRecord>, AssignParentedRecordName>();
        services.AddSingleton<ISimpleMapper>(new Schemata.Mapping.Mapster.SimpleMapper(new TypeAdapterConfig()));
        services.AddParentedRecordCreateAccess();
        var options = new SchemataOptions();
        ResourceRegistry.GetOrAdd(options, services).Add(
            new ResourceAttribute<ParentedRecord, ParentedRecordRequest, ParentedRecord, ParentedRecord>(), []);
        services.AddSchemataResources(options);
        await using var provider = services.BuildServiceProvider();
        await using var db = await provider.GetRequiredService<IDbContextFactory<ParentDatabase>>().CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();

        foreach (var preview in new[] { false, true }) {
            await Assert.ThrowsAsync<PermissionDeniedException>(() => Create("parents/denied", preview));
        }

        var candidate = Assert.IsType<ParentedRecord>((await Create("parents/allowed", true, "preview")).Detail);
        Assert.Equal(("allowed", "preview", "parents/allowed/records/consumer"), (candidate.ParentId, candidate.Note, candidate.CanonicalName));
        Assert.Empty(await db.Records.ToListAsync());

        var created = Assert.IsType<ParentedRecord>((await Create("parents/allowed", false)).Detail);
        Assert.Equal("allowed", created.ParentId);
        var persisted = Assert.Single(await db.Records.ToListAsync());
        Assert.Equal(("allowed", created.CanonicalName), (persisted.ParentId, persisted.CanonicalName));
        Assert.Equal("parents/allowed/records/consumer", persisted.CanonicalName);

        async Task<CreateResultBase<ParentedRecord>> Create(string parent, bool preview, string? note = null) {
            await using var scope = provider.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<IRequestDispatcher>()
                .SendAsync<CreateResourceRequest<ParentedRecord, ParentedRecordRequest, ParentedRecord>, CreateResultBase<ParentedRecord>>(
                    new(new() { Parent = parent, ValidateOnly = preview, Note = note }, null));
        }
    }

    private sealed class ParentDatabase(DbContextOptions<ParentDatabase> options) : DbContext(options)
    {
        public DbSet<ParentedRecord> Records => Set<ParentedRecord>();
    }

    private sealed class AssignParentedRecordName : IRepositoryAddAdvisor<ParentedRecord>
    {
        public int Order => AdviceAddCanonicalName.DefaultOrder - 1;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<ParentedRecord> repository,
            ParentedRecord entity, MutationOptions options, CancellationToken ct = default) {
            entity.Name = "consumer";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private static ErrorFieldViolation Violation(ValidationException error) =>
        Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!);

    private sealed class CommitFailure : IRepositoryCommittedAdvisor<FreshnessWidget>
    {
        public int Order => 1;
        public bool Fail { get; set; }
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<FreshnessWidget> repository,
            MutationOptions options, CancellationToken ct = default) =>
            Fail ? throw new InvalidOperationException("Commit observer failed.") : Task.FromResult(AdviseResult.Continue);
    }

    private sealed class DescribeValidatedRequest : IValidationAdvisor<FreshnessRequest>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, FreshnessRequest request,
            IList<ErrorFieldViolation> errors, CancellationToken ct = default) {
            request.Note += $":request-{operation}";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class DescribeValidatedEntity : IValidationAdvisor<FreshnessWidget>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, FreshnessWidget entity,
            IList<ErrorFieldViolation> errors, CancellationToken ct = default) {
            if (entity.Note?.StartsWith("candidate", StringComparison.Ordinal) == true) {
                entity.Note += $":entity-{operation}";
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class RejectRequest : IValidationAdvisor<FreshnessRequest>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, FreshnessRequest request,
            IList<ErrorFieldViolation> errors, CancellationToken ct = default) {
            if (request.Note == "invalid-request"
             || (operation == Operations.Update && request.Note == "invalid-upsert-request")) {
                errors.Add(new() { Field = "note", Reason = "REQUEST_RULE" });
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class RejectEntity : IValidationAdvisor<FreshnessWidget>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, FreshnessWidget entity,
            IList<ErrorFieldViolation> errors, CancellationToken ct = default) {
            if (entity.Note == "invalid-entity"
             || (operation == Operations.Create && entity.Note == "invalid-upsert-entity")) {
                errors.Add(new() { Field = "note", Reason = "ENTITY_RULE" });
            }
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class AuthorizeUpdate : IResourceUpdateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, FreshnessRequest request, FreshnessWidget entity,
            ClaimsPrincipal? principal, HandledResponse<Schemata.Abstractions.Resource.UpdateResultBase<FreshnessDetail>> handled,
            CancellationToken ct = default) =>
            principal?.Identity?.Name == "writer" ? Task.FromResult(AdviseResult.Continue) : throw new PermissionDeniedException();
    }

    private sealed class RestrictedOwner(IServiceProvider services) : ResourceMutation<FreshnessWidget>(services)
    {
        public override Task<AdviseResult> ValidateAsync(FreshnessWidget entity, Operations operation, CancellationToken ct = default) {
            Check(entity, operation);
            return base.ValidateAsync(entity, operation, ct);
        }

        protected override Task<MutationResult> StageCreateAsync(IRepository<FreshnessWidget> repository,
            FreshnessWidget entity, IUnitOfWork transaction, CancellationToken ct) {
            Check(entity, Operations.Create);
            return base.StageCreateAsync(repository, entity, transaction, ct);
        }

        protected override Task<MutationResult> StageUpdateAsync(IRepository<FreshnessWidget> repository,
            FreshnessWidget entity, IUnitOfWork transaction, Operations operation, CancellationToken ct) {
            Check(entity, operation);
            return base.StageUpdateAsync(repository, entity, transaction, operation, ct);
        }

        private static void Check(FreshnessWidget entity, Operations operation) {
            if (entity.Label == "blocked") {
                throw new FailedPreconditionException(operation == Operations.Update ? "UPDATE_BLOCKED" : "CREATE_BLOCKED");
            }
        }
    }

    private sealed class HandleCandidate : IRepositoryAddAdvisor<FreshnessWidget>, IRepositoryUpdateAdvisor<FreshnessWidget>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, IRepository<FreshnessWidget> repository,
            FreshnessWidget entity, MutationOptions options, CancellationToken ct = default) =>
            Task.FromResult(entity.Label == "handled" ? AdviseResult.Handle : AdviseResult.Continue);
    }
}
