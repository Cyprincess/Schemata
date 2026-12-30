using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ProtoBuf;
using ProtoBuf.Meta;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Linking;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Resource.Grpc;
using Schemata.Resource.Grpc.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Schemata.Tests;
using Schemata.Tests.SchedulingTransport;
using Schemata.Transport.Grpc;
using Schemata.Transport.Grpc.Proto;
using Schemata.Transport.Http.Linking;
using Xunit;

namespace Schemata.Scheduling.Grpc.Integration.Tests;

public sealed class LinkHeaderShould
{
    [Fact]
    public async Task Derived_Resources_Expose_Replayable_Relations_On_Get_List_And_Run() {
        using var baseline = new SchedulingLinkFactory();
        using var factory = baseline.WithWebHostBuilder(builder => builder.UseSetting("PackagedResources", "true"));
        await SchedulingLinkSeed.SeedPackagedAsync(factory.Services);
        using var client = factory.CreateClient();
        using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
        var invoker = channel.CreateCallInvoker();
        var model = factory.Services.GetRequiredService<ResourceGrpcModel>().Model;

        const string jobs = "jobs_api.JobService";
        const string operations = "executions_api.OperationService";
        var getJob = Rpc<GetRequest, PackagedJob>(jobs, "GetJob");
        var listOperations = Rpc<ListRequest, ListResultBase<PackagedExecution, Operation>>(operations, "ListOperations");
        var getOperation = Rpc<GetRequest, Operation>(operations, "GetOperation");
        var runJob = Rpc<RunJobRequest, Operation>(jobs, "RunJob");

        using var read = invoker.AsyncUnaryCall(getJob, null, new(), new GetRequest { CanonicalName = "jobs/owner" });
        Assert.Equal("jobs/owner", (await read.ResponseAsync).CanonicalName);
        var jobLinks = Links(read.GetTrailers());
        AssertJobLink(jobLinks, "subject", "jobs/subject");
        var executions = Assert.Single(jobLinks, link => link.Title == "executions");
        Assert.Equal(listOperations.FullName, executions.Target);
        Assert.Equal("job=\"jobs/owner\"", executions.Extensions?["filter"]);

        using var list = invoker.AsyncUnaryCall(listOperations, null, new(), new ListRequest { Filter = executions.Extensions!["filter"] });
        var related = Assert.Single((await list.ResponseAsync).Entities!);
        Assert.Equal("operations/linked", related.CanonicalName);
        using var execution = invoker.AsyncUnaryCall(getOperation, null, new(), new GetRequest { CanonicalName = related.CanonicalName });
        Assert.Equal("operations/linked", (await execution.ResponseAsync).CanonicalName);
        var executionLinks = Links(execution.GetTrailers());
        AssertJobLink(executionLinks, "job", "jobs/owner");
        AssertJobLink(executionLinks, "subject", "jobs/subject");

        using var run = invoker.AsyncUnaryCall(runJob, null, new(), new RunJobRequest { CanonicalName = "jobs/owner" });
        Assert.Equal("jobs/owner", (await run.ResponseAsync).Metadata?.Job);
        var runLinks = Links(run.GetTrailers());
        var owner = AssertJobLink(runLinks, "job", "jobs/owner");
        var subject = AssertJobLink(runLinks, "subject", "jobs/subject");

        using var readOwner = invoker.AsyncUnaryCall(getJob, null, new(), new GetRequest { CanonicalName = owner });
        using var readSubject = invoker.AsyncUnaryCall(getJob, null, new(), new GetRequest { CanonicalName = subject });
        Assert.Equal("jobs/owner", (await readOwner.ResponseAsync).CanonicalName);
        Assert.Equal("jobs/subject", (await readSubject.ResponseAsync).CanonicalName);

        Method<TRequest, TResponse> Rpc<TRequest, TResponse>(string service, string name)
            where TRequest : class where TResponse : class =>
            new(MethodType.Unary, service, name, GrpcMarshallers.Create<TRequest>(model), GrpcMarshallers.Create<TResponse>(model));

        string? AssertJobLink(IReadOnlyList<WebLink> links, string title, string expected) {
            var link = Assert.Single(links, entry => entry.Title == title && entry.Rel == "related");
            Assert.Equal(getJob.FullName, link.Target);
            var name = link.Extensions?["name"];
            Assert.Equal(expected, name);
            return name;
        }

        static IReadOnlyList<WebLink> Links(Metadata trailers) =>
            LinkHeader.Parse(Assert.Single(trailers, entry => entry.Key == "link").Value);
    }


    [Theory]
    [InlineData(null, false)]
    [InlineData("jobs/subject", false)]
    [InlineData(null, true)]
    [InlineData("jobs/subject", true)]
    public async Task Grpc_Job_And_Execution_Trailers_Provide_Replayable_Rpc_Inputs(string? subject, bool linq) {
        using var native = linq ? new LinqToDbSchedulingDatabase() : null;
        using var factory = new SchedulingLinkFactory(native);
        var job = SchedulingLinkSeed.Job();
        job.Subject = subject;
        var execution = SchedulingLinkSeed.Execution(job);
        await SchedulingLinkSeed.SeedRelationAsync(factory.Services, native, job, execution);
        using var client = factory.CreateClient();
        using var channel = GrpcChannel.ForAddress(client.BaseAddress ?? new Uri("http://localhost"), new() { HttpClient = client });
        var invoker = channel.CreateCallInvoker();
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        foreach (var type in new[] { typeof(GetRequest), typeof(ListRequest), typeof(SchemataJob), typeof(Operation), typeof(ListResultBase<SchemataJobExecution, Operation>) })
            SchemataProtoModelConfigurator.ConfigureType(model, type);
        var getJob = new Method<GetRequest, SchemataJob>(MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(SchemataJob)),
            "GetJob", GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<SchemataJob>(model));
        using var readJob = invoker.AsyncUnaryCall(getJob, null, new(), new GetRequest { CanonicalName = job.CanonicalName });
        Assert.Equal(job.Subject, (await readJob.ResponseAsync).Subject);
        var jobLinks = LinkHeader.Parse(readJob.GetTrailers().Single(entry => entry.Key == "link").Value);
        var executions = Assert.Single(jobLinks, link => link.Title == "executions");
        var list = new Method<ListRequest, ListResultBase<SchemataJobExecution, Operation>>(MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(SchemataJobExecution)), "ListOperations",
            GrpcMarshallers.Create<ListRequest>(model), GrpcMarshallers.Create<ListResultBase<SchemataJobExecution, Operation>>(model));
        Assert.Equal(list.FullName, executions.Target);
        Assert.Equal($"job=\"{job.CanonicalName}\"", executions.Extensions?["filter"]);
        using var filtered = invoker.AsyncUnaryCall(list, null, new(), new ListRequest { Filter = executions.Extensions?["filter"] });
        var page = await filtered.ResponseAsync;
        Assert.Equal(execution.CanonicalName, Assert.Single(page.Entities ?? []).CanonicalName);
        var getOperation = new Method<GetRequest, Operation>(MethodType.Unary,
            GrpcResourceNaming.ServiceFullName(typeof(SchemataJobExecution)), "GetOperation",
            GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<Operation>(model));
        using var readExecution = invoker.AsyncUnaryCall(getOperation, null, new(), new GetRequest { CanonicalName = execution.CanonicalName });
        Assert.Equal(job.Subject, (await readExecution.ResponseAsync).Metadata?.Subject);
        var links = LinkHeader.Parse(readExecution.GetTrailers().Single(entry => entry.Key == "link").Value);
        var owner = Assert.Single(links, link => link.Title == "job");
        Assert.Equal(getJob.FullName, owner.Target);
        Assert.Equal(job.CanonicalName, owner.Extensions?["name"]);
        if (subject is null) {
            Assert.DoesNotContain(links, link => link.Title == "subject");
            Assert.DoesNotContain(jobLinks, link => link.Title == "subject");
        } else {
            var subjectLink = Assert.Single(links, link => link.Title == "subject");
            Assert.Equal(getJob.FullName, subjectLink.Target);
            Assert.Equal(subject, subjectLink.Extensions?["name"]);
            Assert.Equal(subject, Assert.Single(jobLinks, link => link.Title == "subject").Extensions?["name"]);
        }
    }


    [Fact]
    public async Task Nested_Executions_And_An_Independent_Subject_Are_Reachable_Through_Grpc() {
        using var baseline = new SchedulingLinkFactory();
        using var factory = baseline.WithWebHostBuilder(builder => builder.UseSetting("NestedExecutions", "true"));
        var (owner, related, subject) = await SchedulingLinkSeed.SeedNestedAsync(factory.Services);

        using var client = factory.CreateClient();
        using var channel = GrpcChannel.ForAddress(client.BaseAddress!, new() { HttpClient = client });
        var invoker = channel.CreateCallInvoker();
        var model = RuntimeTypeModel.Create();
        model.DefaultCompatibilityLevel = CompatibilityLevel.Level300;
        foreach (var type in new[] { typeof(GetRequest), typeof(ListRequest), typeof(SchemataJob), typeof(Operation), typeof(ListResultBase<NestedExecution, Operation>) })
            SchemataProtoModelConfigurator.ConfigureType(model, type);
        var job = new Method<GetRequest, SchemataJob>(MethodType.Unary, GrpcResourceNaming.ServiceFullName(typeof(SchemataJob)),
            "GetJob", GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<SchemataJob>(model));
        var descriptor = ResourceNameDescriptor.ForType<NestedExecution>();
        var service = GrpcResourceNaming.ServiceFullName(typeof(NestedExecution));
        var list = new Method<ListRequest, ListResultBase<NestedExecution, Operation>>(MethodType.Unary, service,
            GrpcResourceNaming.MethodName(descriptor, Operations.List), GrpcMarshallers.Create<ListRequest>(model),
            GrpcMarshallers.Create<ListResultBase<NestedExecution, Operation>>(model));
        var get = new Method<GetRequest, Operation>(MethodType.Unary, service,
            GrpcResourceNaming.MethodName(descriptor, Operations.Get), GrpcMarshallers.Create<GetRequest>(model), GrpcMarshallers.Create<Operation>(model));
        using var read = invoker.AsyncUnaryCall(job, null, new(), new GetRequest { CanonicalName = owner.CanonicalName });
        Assert.Equal(owner.CanonicalName, (await read.ResponseAsync).CanonicalName);
        var grpcLinks = LinkHeader.Parse(Assert.Single(read.GetTrailers(), entry => entry.Key == "link").Value);
        var grpcList = Assert.Single(grpcLinks, link => link.Target == list.FullName);
        Assert.Equal(owner.CanonicalName, grpcList.Extensions?["parent"]);
        using var readList = invoker.AsyncUnaryCall(list, null, new(), new ListRequest { Parent = grpcList.Extensions?["parent"] });
        Assert.Equal(related.CanonicalName, Assert.Single((await readList.ResponseAsync).Entities!).CanonicalName);
        var grpcSubject = Assert.Single(grpcLinks, link => link.Title == "subject");
        Assert.Equal(get.FullName, grpcSubject.Target);
        using var readSubject = invoker.AsyncUnaryCall(get, null, new(), new GetRequest { CanonicalName = grpcSubject.Extensions?["name"] });
        Assert.Equal(subject.CanonicalName, (await readSubject.ResponseAsync).CanonicalName);
    }
}
