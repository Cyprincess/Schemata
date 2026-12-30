#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;

namespace Schemata.Validation.Skeleton.Integration.Tests;

public sealed class ValidationCollectorShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selected_Request_And_Stream_Report_Ordered_Violations_Without_Resolving_Handlers(bool unrelatedValidation) {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddSchemataStreams();
        services.AddRequestValidation<Message, string>(Operations.Create);
        services.AddStreamValidation<Message, string>(Operations.List);
        if (unrelatedValidation) services.AddRequestValidation<OtherRequest, string>(Operations.Create);
        services.AddSingleton<IValidationAdvisor<Message>>(new Collector<Message>(null, "second", order: 2));
        services.AddSingleton<IValidationAdvisor<Message>>(new Collector<Message>(null, "first", order: 1));
        services.AddScoped<IRequestHandler<Message, string>>(_ => throw new InvalidOperationException("Rejected request reached the handler."));
        services.AddScoped<IStreamRequestHandler<Message, string>>(_ => throw new InvalidOperationException("Rejected stream reached the handler."));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var unary = await Assert.ThrowsAsync<ValidationException>(() =>
            scope.ServiceProvider.GetRequiredService<IRequestDispatcher>().SendAsync<Message, string>(new()));
        var stream = provider.GetRequiredService<IStreamDispatcher>().Stream<Message, string>(new());
        await using var iterator = stream.GetAsyncEnumerator();
        var streamed = await Assert.ThrowsAsync<ValidationException>(() => iterator.MoveNextAsync().AsTask());

        Assert.Equal(["first", "second"], Fields(unary));
        Assert.Equal(Fields(unary), Fields(streamed));
    }

    [Fact]
    public async Task Selecting_A_Different_Request_Does_Not_Activate_A_Collector() {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddRequestValidation<OtherRequest, string>(Operations.Create);
        services.AddSingleton<IValidationAdvisor<Message>>(new Collector<Message>(null, "unselected"));
        services.AddSingleton<IRequestHandler<Message, string>, Handler>();
        using var provider = services.BuildServiceProvider();

        Assert.Equal("accepted", await provider.GetRequiredService<IRequestDispatcher>().SendAsync<Message, string>(new()));
    }

    private static IReadOnlyList<string?> Fields(ValidationException error) =>
        Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!.Select(violation => violation.Field).ToArray();

    private sealed class Collector<T>(Operations? expectedOperation, string field, int order = 0) : IValidationAdvisor<T>
    {
        public int Order => order;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, Operations operation, T request,
            IList<ErrorFieldViolation> errors, CancellationToken ct = default) {
            if (expectedOperation is null || expectedOperation == operation) errors.Add(new() { Field = field, Reason = "REJECTED" });
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed record OtherRequest : IRequest<string>;
    private sealed record Message : IRequest<string>, IStreamRequest<string>;

    private sealed class Handler : IRequestHandler<Message, string>
    {
        public Task<string> HandleAsync(Message request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult("accepted");
    }
}
