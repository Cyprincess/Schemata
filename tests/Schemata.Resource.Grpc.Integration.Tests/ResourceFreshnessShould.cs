using System;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf.Grpc.Client;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Common;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Resource.Grpc.Integration.Tests.Fixtures;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Tests.ResourceTransport;
using Schemata.Transport.Grpc;
using Xunit;

namespace Schemata.Resource.Grpc.Integration.Tests;

[Trait("Layer", "Integration")]
public class ResourceFreshnessShould
{
    [Fact]
    public async Task Read_Tag_Is_Accepted_By_Writes_And_Method_Then_Stale_Tag_Is_Rejected() {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => {
            builder.UseSetting("FreshnessPreview", "true");
            builder.ConfigureTestServices(services => services.AddSingleton<IEntityTagProvider, StudentTags>());
        });
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(
            ResourceTestClients.Create(host.Services));
        var model = host.Services.GetRequiredService<ResourceGrpcModel>().Model;
        var preview = new Method<PreviewResourceRequest<Student>, Student>(
            MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(Student)),
            GrpcResourceNaming.CustomMethodName(ResourceNameDescriptor.ForType<Student>(), "preview"),
            GrpcMarshallers.Create<PreviewResourceRequest<Student>>(model), GrpcMarshallers.Create<Student>(model));

        var created = Assert.IsType<Student>(await client.CreateAsync(new() { FullName = "first" }));
        var name = created.CanonicalName;
        var initial = await client.GetAsync(new() { CanonicalName = name });
        Assert.Equal("\"first\"", initial.EntityTag);
        Assert.Equal("second", (await client.UpdateAsync(new() {
            CanonicalName = name, FullName = "second", UpdateMask = "full_name", EntityTag = initial.EntityTag,
        }))?.FullName);

        var staleUpdate = await Assert.ThrowsAsync<RpcException>(async () => await client.UpdateAsync(new() {
            CanonicalName = name, FullName = "wrong", UpdateMask = "full_name", EntityTag = initial.EntityTag,
        }));
        Assert.Equal(StatusCode.Aborted, staleUpdate.StatusCode);
        var staleDelete = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.DeleteAsync(new() { CanonicalName = name, Etag = initial.EntityTag }));
        Assert.Equal(StatusCode.Aborted, staleDelete.StatusCode);
        using var staleMethod = channel.CreateCallInvoker().AsyncUnaryCall(preview, null, new(),
            new() { CanonicalName = name, EntityTag = initial.EntityTag });
        Assert.Equal(StatusCode.Aborted, (await Assert.ThrowsAsync<RpcException>(() => staleMethod.ResponseAsync)).StatusCode);

        var current = await client.GetAsync(new() { CanonicalName = name });
        Assert.Equal("second", current.FullName);
        Assert.Equal("\"second\"", current.EntityTag);
        using var method = channel.CreateCallInvoker().AsyncUnaryCall(preview, null, new(),
            new() { CanonicalName = name, EntityTag = current.EntityTag });
        Assert.Equal("second", (await method.ResponseAsync).FullName);
        await client.DeleteAsync(new() { CanonicalName = name, Etag = current.EntityTag });
        var missing = await Assert.ThrowsAsync<RpcException>(async () => await client.GetAsync(new() { CanonicalName = name }));
        Assert.Equal(StatusCode.NotFound, missing.StatusCode);
    }

    private sealed class StudentTags : IEntityTagProvider
    {
        public string? GetEntityTag<TEntity, TDetail>(TDetail? detail, AdviceContext ctx)
            where TEntity : class, ICanonicalName
            where TDetail : class, ICanonicalName =>
            detail is Student student ? $"\"{student.FullName}\"" : null;
    }

    [Theory]
    [InlineData("")]
    [InlineData("uid,update_time")]
    public async Task Update_Empty_Effective_Mask_Returns_Current_Detail_Without_Writing(string mask) {
        using var baseline = new WebAppFactory();
        var time = new ControllableTime(new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var changes = new StudentCommitObserver();
        using var host = baseline.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => {
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<IRepositoryCommittedAdvisor<Student>>(changes);
        }));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var resource = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(ResourceTestClients.Create(host.Services));
        var created = Assert.IsType<Student>(await resource.CreateAsync(new() { FullName = "before", Age = 7 }));
        var name = created.CanonicalName;
        var initial = await resource.GetAsync(new() { CanonicalName = name });
        Assert.NotNull(initial.EntityTag);
        Assert.Equal(1, changes.Count);
        time.Advance(TimeSpan.FromDays(1));

        var unchanged = Assert.IsType<Student>(await resource.UpdateAsync(new() {
            CanonicalName = name, FullName = "ignored", Age = 42, EntityTag = initial.EntityTag, UpdateMask = mask,
        }));
        Assert.Equal((name, "before", 7, initial.EntityTag, initial.Timestamp, initial.UpdateTime),
            (unchanged.CanonicalName, unchanged.FullName, unchanged.Age, unchanged.EntityTag, unchanged.Timestamp, unchanged.UpdateTime));
        Assert.Equal(1, changes.Count);

        var written = Assert.IsType<Student>(await resource.UpdateAsync(new() {
            CanonicalName = name, FullName = "written", EntityTag = initial.EntityTag,
        }));
        Assert.Equal("written", written.FullName);
        Assert.NotEqual(initial.EntityTag, written.EntityTag);
        Assert.Equal(2, changes.Count);

        var stale = await Assert.ThrowsAsync<RpcException>(() => resource.UpdateAsync(new() {
            CanonicalName = name, FullName = "stale", EntityTag = initial.EntityTag, UpdateMask = mask,
        }).AsTask());
        Assert.Equal(StatusCode.Aborted, stale.StatusCode);
        var status = Google.Rpc.Status.Parser.ParseFrom(stale.Trailers.GetValueBytes("grpc-status-details-bin"));
        Assert.Equal((int)StatusCode.Aborted, status.Code);
        var info = Assert.Single(status.Details, detail => detail.Is(Google.Rpc.ErrorInfo.Descriptor));
        Assert.Equal("CONCURRENCY_MISMATCH", info.Unpack<Google.Rpc.ErrorInfo>().Reason);
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
        var persisted = await db.Students.AsNoTracking().SingleAsync(row => row.CanonicalName == name);
        Assert.Equal(("written", time.GetUtcNow().UtcDateTime, written.Timestamp),
            (persisted.FullName, persisted.UpdateTime, persisted.Timestamp));
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public async Task Update_Empty_Mask_Without_Freshness_Still_Does_Not_Write() {
        using var baseline = new WebAppFactory();
        using var host = baseline.WithWebHostBuilder(builder => builder.UseSetting("WithoutFreshness", "true"));
        using var http = host.CreateClient(new() { BaseAddress = new("http://localhost") });
        using var channel = GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http });
        var client = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(ResourceTestClients.Create(host.Services));
        var original = Assert.IsType<Student>(await client.CreateAsync(new() { FullName = "before" }));
        var result = Assert.IsType<Student>(await client.UpdateAsync(new() {
            CanonicalName = original.CanonicalName, FullName = "ignored", UpdateMask = "", EntityTag = "stale",
        }));
        Assert.Equal(("before", original.Timestamp, original.UpdateTime, (string?)null),
            (result.FullName, result.Timestamp, result.UpdateTime, result.EntityTag));
    }

    [Theory]
    [InlineData("")]
    [InlineData("uid")]
    public async Task Update_Allows_Missing_With_An_Empty_Effective_Mask(string mask) {
        using var host = new WebAppFactory();
        var (channel, clients) = host.CreateGrpcChannelWithClient();
        using var ownedChannel = channel;
        var resource = channel.CreateGrpcService<IResourceService<Student, Student, Student, Student>>(clients);
        const string name = "students/created-by-empty-mask";
        var error = await Assert.ThrowsAsync<RpcException>(() => resource.UpdateAsync(new() {
            CanonicalName = name, FullName = "created", UpdateMask = mask,
        }).AsTask());
        Assert.Equal(StatusCode.NotFound, error.StatusCode);

        var result = Assert.IsType<Student>(await resource.UpdateAsync(new() {
            CanonicalName = name, FullName = "created", Age = 7, UpdateMask = mask, AllowMissing = true,
        }));
        var persisted = await resource.GetAsync(new() { CanonicalName = name });
        Assert.Equal((name, "created", 7, result.Timestamp, result.EntityTag),
            (persisted.CanonicalName, persisted.FullName, persisted.Age, persisted.Timestamp, persisted.EntityTag));
        Assert.NotNull(result.EntityTag);
    }

    private sealed class StudentCommitObserver : IRepositoryCommittedAdvisor<Student>
    {
        public int Order => 0;
        public int Count { get; private set; }
        public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<Student> repository,
            MutationOptions options, CancellationToken ct = default) {
            Count++;
            return Task.FromResult(AdviseResult.Continue);
        }
    }
}
