using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Entity.Repository;
using Schemata.Mapping.Skeleton;
using Schemata.Resource.Skeleton.Advisors;
using Xunit;

namespace Schemata.Resource.Foundation.Tests;

[Trait("Layer", "Unit")]
public class ResourceDryRunShould
{
    [Theory]
    [InlineData("create", Operations.Create)]
    [InlineData("update", Operations.Update)]
    [InlineData("allow_missing", Operations.Create)]
    public async Task Preview_Maps_The_Selected_Owners_Candidate_Without_Beginning_A_Write(string path, Operations operation) {
        var preview = Assert.IsType<Widget>(await PreviewAsync(path, operation, AdviseResult.Continue));

        Assert.Equal(("owner-normalized", "widgets/w1"), (preview.Label, preview.CanonicalName));
        Assert.Equal(Guid.Empty, preview.Timestamp);
        Assert.Null(preview.EntityTag);
        Assert.Null(preview.UpdateTime);
        Assert.Equal(operation == Operations.Create ? Guid.Empty : Identity, preview.Uid);
        Assert.Equal(operation == Operations.Create ? null : (DateTime?)Created, preview.CreateTime);
    }

    [Theory]
    [InlineData("create", Operations.Create)]
    [InlineData("update", Operations.Update)]
    [InlineData("allow_missing", Operations.Create)]
    public async Task Handled_Owner_Validation_Does_Not_Invent_A_Detail(string path, Operations operation) {
        Assert.Null(await PreviewAsync(path, operation, AdviseResult.Handle));
    }

    [Fact]
    public async Task Preview_Does_Not_Add_Repository_Rules_To_A_Replacement_Owner() {
        var request = new Widget { ValidateOnly = true, Label = "candidate" };
        var candidate = new Widget { Label = "candidate" };
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Widget, Widget>(request)).Returns(candidate);
        mapper.Setup(m => m.Map<Widget, Widget>(candidate)).Returns(candidate with { });
        var owner = new Mock<IResourceMutation<Widget>>(MockBehavior.Strict);
        owner.Setup(m => m.ValidateAsync(candidate, Operations.Create, CancellationToken.None))
             .ReturnsAsync(AdviseResult.Continue);
        using var services = new ServiceCollection().AddSingleton(owner.Object).BuildServiceProvider();
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(
            services, new Mock<IRepository<Widget>>(MockBehavior.Strict).Object, mapper.Object);

        var detail = Assert.IsType<Widget>((await handler.CreateAsync(request, null, new(services), CancellationToken.None)).Detail);
        Assert.Equal("candidate", detail.Label);
        Assert.Null(detail.CanonicalName);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_Advisor_Handles_Create_With_Its_Own_Detail_In_Both_Modes(bool validateOnly) {
        using var services = new ServiceCollection()
            .AddSingleton<IResourceCreateRequestAdvisor<Widget, Widget, Widget>, HandleCreate>()
            .BuildServiceProvider();
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(services,
            new Mock<IRepository<Widget>>(MockBehavior.Strict).Object, new Mock<ISimpleMapper>(MockBehavior.Strict).Object);

        var result = await handler.CreateAsync(new() { ValidateOnly = validateOnly }, null, new(services), CancellationToken.None);

        Assert.Equal(("widgets/intercepted", "application result"), (result.Detail?.CanonicalName, result.Detail?.Label));
    }

    private sealed class HandleCreate : IResourceCreateRequestAdvisor<Widget, Widget, Widget>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Widget request, ResourceRequestContainer<Widget> container,
            ClaimsPrincipal? principal, HandledResponse<CreateResultBase<Widget>> handled, CancellationToken ct = default) {
            ((IHandledResponse<CreateResultBase<Widget>>)handled).SetResponse(
                new() { Detail = new() { CanonicalName = "widgets/intercepted", Label = "application result" } });
            return Task.FromResult(AdviseResult.Handle);
        }
    }

    private static readonly Guid Identity = new("00000000-0000-0000-0000-000000000001");
    private static readonly DateTime Created = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static async Task<Widget?> PreviewAsync(string path, Operations operation, AdviseResult outcome) {
        const string name = "widgets/w1";
        var entity = new Widget {
            Label = "stored", Name = "w1", CanonicalName = name, Uid = Identity, Timestamp = Identity,
            CreateTime = Created, UpdateTime = Created, EntityTag = "not-a-preview-tag",
        };
        var request = new Widget { Label = "input", ValidateOnly = true, AllowMissing = path == "allow_missing" };
        var repo = new Mock<IRepository<Widget>>(MockBehavior.Strict);
        repo.Setup(x => x.SingleOrDefaultAsync(It.IsAny<Func<IQueryable<Widget>, IQueryable<Widget>>>(),
                CancellationToken.None, It.IsAny<QueryOptions>()))
            .Returns(new ValueTask<Widget?>(path == "update" ? entity : null));
        var mapper = new Mock<ISimpleMapper>(MockBehavior.Strict);
        mapper.Setup(m => m.Map<Widget, Widget>(request)).Returns(() => entity with { Label = request.Label });
        mapper.Setup(m => m.Map<Widget, Widget>(request, entity)).Callback(() => entity.Label = request.Label);
        if (outcome == AdviseResult.Continue) {
            mapper.Setup(m => m.Map<Widget, Widget>(It.Is<Widget>(w => w.Label == "owner-normalized")))
                .Returns((Widget source) => source with { });
        }
        var owner = new Mock<IResourceMutation<Widget>>(MockBehavior.Strict);
        owner.Setup(m => m.ValidateAsync(It.Is<Widget>(w => w.Label == "input"), operation, CancellationToken.None))
             .Callback((Widget value, Operations _, CancellationToken _) => value.Label = "owner-normalized")
             .ReturnsAsync(outcome);
        using var services = new ServiceCollection().AddSingleton(owner.Object).BuildServiceProvider();
        var handler = new ResourceOperationHandler<Widget, Widget, Widget, Widget>(services, repo.Object, mapper.Object);
        var context = new AdviceContext(services);
        var execution = new ResourceDispatchExecution();

        var detail = path == "create"
            ? (await handler.CreateAsync(request, null, context, CancellationToken.None, execution)).Detail
            : (await handler.UpdateAsync(name, request, null, context, CancellationToken.None, execution)).Detail;

        Assert.Equal(ResourceDispatchOutcome.NotWritten, execution.Outcome);
        return detail;
    }

    [CanonicalName("widgets/{widget}")]
    public sealed record Widget : ICanonicalName, IIdentifier, IConcurrency, ITimestamp, IFreshness, IValidation, IAllowMissing
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public string? Label { get; set; }
        public Guid Uid { get; set; }
        public Guid Timestamp { get; set; }
        public DateTime? CreateTime { get; set; }
        public DateTime? UpdateTime { get; set; }
        public string? EntityTag { get; set; }
        public bool ValidateOnly { get; set; }
        public bool AllowMissing { get; set; }
    }
}
