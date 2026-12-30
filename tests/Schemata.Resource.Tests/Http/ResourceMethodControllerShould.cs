using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Http;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Resource.Tests.Fixtures;
using Xunit;

namespace Schemata.Resource.Tests.Http;

public class ResourceMethodControllerShould
{
    [Trait("Layer", "Unit")]
    [Fact]
    public async Task InvokeAsync_RoutesThroughRequestDispatcher_AndExecutesWrapAdvisors() {
        var wrap = new RecordingWrapAdvisor();
        var expected = new MethodResponse { Name = "done", CanonicalName = "students/s1" };
        var handler = new StubDispatchHandler(_ => expected);

        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSingleton<IRequestPipelineAdvisor<ResourceMethodRequest<Student, MethodRequest, MethodResponse>, MethodResponse>>(wrap);
        services.AddSingleton<IRequestHandler<ResourceMethodRequest<Student, MethodRequest, MethodResponse>, MethodResponse>>(handler);
        await using var provider = services.BuildServiceProvider();

        var controller = Controller(provider, "archive");
        var request = new MethodRequest { CanonicalName = "students/s1" };

        var result = await controller.InvokeAsync("s1", request);

        var json = Assert.IsType<JsonResult>(result);
        Assert.Same(expected, json.Value);
        var observed = Assert.Single(wrap.Observed);
        Assert.Equal("archive", observed.Verb);
        Assert.Equal("students/s1", observed.Name);
        Assert.Same(request, observed.Request);
    }

    [Trait("Layer", "Unit")]
    [Fact]
    public async Task InvokeAsync_ReturnsNoContent_WhenDispatcherReturnsNull() {
        var handler = new StubDispatchHandler(_ => null);

        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSingleton<IRequestHandler<ResourceMethodRequest<Student, MethodRequest, MethodResponse>, MethodResponse>>(handler);
        await using var provider = services.BuildServiceProvider();

        var controller = Controller(provider, "archive");

        var result = await controller.InvokeAsync("s1", new MethodRequest());

        Assert.IsType<NoContentResult>(result);
    }

    private static ResourceMethodController<Student, MethodRequest, MethodResponse> Controller(
        IServiceProvider provider,
        string           verb
    ) {
        var registry = new ResourceRegistry();
        registry.Add(new(typeof(Student)), [new ResourceMethodAttribute(verb, typeof(InnerMethodHandler))]);
        var convention = new ResourceMethodControllerConvention(registry);

        var controllerType = typeof(ResourceMethodController<Student, MethodRequest, MethodResponse>).GetTypeInfo();
        var model = new ControllerModel(controllerType, []);
        model.Selectors.Add(new() { AttributeRouteModel = new() { Template = "~/Resource" } });
        var actionMethod = controllerType.GetMethod(nameof(ResourceMethodController<Student, MethodRequest, MethodResponse>.InvokeAsync))!;
        var action = new ActionModel(actionMethod, []) { Controller = model, ActionName = "InvokeAsync" };
        action.Selectors.Add(new() { AttributeRouteModel = new() });
        model.Actions.Add(action);
        convention.Apply(model);

        var http = new DefaultHttpContext();
        http.SetEndpoint(new(_ => Task.CompletedTask, new EndpointMetadataCollection(model.Actions[0].Selectors[0].EndpointMetadata), verb));

        var dispatcher = provider.GetRequiredService<IRequestDispatcher>();
        return new(dispatcher, Options.Create(new JsonSerializerOptions())) {
            ControllerContext = new() { HttpContext = http },
        };
    }

    public sealed class MethodRequest : IRequest<MethodResponse>, IRequestPrincipal, ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
        public ClaimsPrincipal? Principal { get; set; }
    }

    public sealed class MethodResponse : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed class InnerMethodHandler : IRequestHandler<MethodRequest, MethodResponse>
    {
        public Task<MethodResponse> HandleAsync(MethodRequest request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult(new MethodResponse());
    }

    private sealed class RecordingWrapAdvisor : IRequestPipelineAdvisor<ResourceMethodRequest<Student, MethodRequest, MethodResponse>, MethodResponse>
    {
        public List<ResourceMethodRequest<Student, MethodRequest, MethodResponse>> Observed { get; } = [];

        public int Order => 0;

        public Task<MethodResponse> AdviseAsync(
            AdviceContext                                                 ctx,
            ResourceMethodRequest<Student, MethodRequest, MethodResponse> request,
            RequestHandlerContinuation<MethodResponse>                    next,
            CancellationToken                                             ct
        ) {
            Observed.Add(request);
            return next(ct);
        }
    }

    private sealed class StubDispatchHandler(
        Func<ResourceMethodRequest<Student, MethodRequest, MethodResponse>, MethodResponse?> respond
    ) : IRequestHandler<ResourceMethodRequest<Student, MethodRequest, MethodResponse>, MethodResponse>
    {
        public Task<MethodResponse> HandleAsync(
            ResourceMethodRequest<Student, MethodRequest, MethodResponse> request,
            AdviceContext                                                 context,
            CancellationToken                                             ct = default
        ) => Task.FromResult(respond(request)!);
    }
}
