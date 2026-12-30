using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch;
using Schemata.Security.Skeleton.Advisors;
using Xunit;

namespace Schemata.Security.Skeleton.Tests;

public sealed class AnonymousRunShould
{
    [Fact]
    public async Task Anonymous_Custom_Run_On_A_Named_Instance_Passes_Both_Advisors() {
        var services = Mock.Of<IServiceProvider>(MockBehavior.Strict);
        var context = new AdviceContext(services);
        var resolver = new Mock<IPermissionResolver>(MockBehavior.Strict);
        var matcher = new Mock<IPermissionMatcher>(MockBehavior.Strict);
        var authentication = new AuthenticationPipelineAdvisor<RunRequest, string>(Target);
        var authorization = new AuthorizationPipelineAdvisor<RunRequest, string>(Target, resolver.Object, matcher.Object, services);
        var request = new RunRequest(SchemataConstants.Verbs.Run, "jobs/sample");
        var calls = 0;

        var result = await authentication.AdviseAsync(context, request,
            ct => authorization.AdviseAsync(context, request, _ => {
                calls++;
                return Task.FromResult("run completed");
            }, ct));

        Assert.Equal("run completed", result);
        Assert.Equal(1, calls);
        resolver.VerifyNoOtherCalls();
        matcher.VerifyNoOtherCalls();

        static ResourceTarget Target(RunRequest value) => ResourceTarget.Instance(value.Verb, typeof(AnonymousJob), value.Name);
    }

    [Anonymous(SchemataConstants.Verbs.Run)]
    private sealed class AnonymousJob;

    private sealed class RunRequest(string verb, string name) : IRequest<string>, IRequestPrincipal
    {
        public string Verb { get; } = verb;
        public string Name { get; } = name;
        public ClaimsPrincipal? Principal { get; set; }
    }
}
