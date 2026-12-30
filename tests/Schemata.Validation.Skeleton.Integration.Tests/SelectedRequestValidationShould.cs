using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Dispatch.Advisors;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;

namespace Schemata.Validation.Skeleton.Integration.Tests;

public sealed class SelectedRequestValidationShould
{
    [Fact]
    public async Task Validate_Selected_Plain_Request_Asynchronously_Without_Constructing_Unrelated_Wraps() {
        var services = new ServiceCollection();
        services.AddDispatch();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validator = new Mock<IValidationAdvisor<Plain>>();
        validator.Setup(a => a.AdviseAsync(It.IsAny<AdviceContext>(), Operations.Create, It.IsAny<Plain>(),
            It.IsAny<IList<ErrorFieldViolation>>(), It.IsAny<CancellationToken>()))
            .Returns(async (AdviceContext _, Operations _, Plain request, IList<ErrorFieldViolation> errors, CancellationToken ct) => {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                if (string.IsNullOrEmpty(request.Name)) errors.Add(new() { Field = "name", Reason = "REQUIRED" });
                return AdviseResult.Continue;
            });
        services.AddSingleton(validator.Object);
        services.AddRequestValidation<Plain, string>(Operations.Create);
        services.AddScoped<IRequestPipelineAdvisor<Plain, string>>(_ => throw new InvalidOperationException("Unselected wrap constructed"));
        var handler = new Mock<IRequestHandler<Plain, string>>();
        handler.Setup(value => value.HandleAsync(It.IsAny<Plain>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>())).ReturnsAsync("accepted");
        services.AddSingleton(handler.Object);
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IRequestDispatcher>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = dispatcher.SendAsync<Plain, string>(new(""), deadline.Token);
        try {
            await entered.Task.WaitAsync(deadline.Token);
            Assert.False(pending.IsCompleted);
            handler.VerifyNoOtherCalls();
        } finally {
            release.TrySetResult();
        }
        var error = await Assert.ThrowsAsync<ValidationException>(() => pending);
        Assert.Equal("name", Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!).Field);
        handler.Verify(value => value.HandleAsync(It.IsAny<Plain>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal("accepted", await dispatcher.SendAsync<Plain, string>(new("valid")));
    }

    [Fact]
    public async Task Accumulate_Multiple_Collectors_Before_Final_Block_For_Selected_Command() {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddRequestValidation<Command, string>(Operations.Create);
        services.AddSingleton<IValidationAdvisor<Command>>(Collector("first", 1));
        services.AddSingleton<IValidationAdvisor<Command>>(Collector("second", 2));
        using var provider = services.BuildServiceProvider();
        var error = await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.ValidationException>(
            () => provider.GetRequiredService<IRequestDispatcher>().SendAsync<Command, string>(new()));
        Assert.Equal(new[] { "first", "second" }, Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!.Select(value => value.Field));
    }

    private static IValidationAdvisor<Command> Collector(string field, int order) {
        var advisor = new Mock<IValidationAdvisor<Command>>();
        advisor.SetupGet(value => value.Order).Returns(order);
        advisor.Setup(value => value.AdviseAsync(It.IsAny<AdviceContext>(), Operations.Create, It.IsAny<Command>(), It.IsAny<IList<ErrorFieldViolation>>(), It.IsAny<CancellationToken>()))
            .Callback<AdviceContext, Operations, Command, IList<ErrorFieldViolation>, CancellationToken>((_, _, _, errors, _) => errors.Add(new() { Field = field, Reason = "REQUIRED" }))
            .ReturnsAsync(AdviseResult.Continue);
        return advisor.Object;
    }

    public sealed record Plain(string Name) : IRequest<string>;
    public sealed record Command : ICommand<string>;
}
