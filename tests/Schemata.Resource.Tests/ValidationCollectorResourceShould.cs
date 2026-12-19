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
using Schemata.Abstractions.Resource;
using Schemata.Messaging.Skeleton;
using Schemata.Messaging.Skeleton.Runtime;
using Schemata.Resource.Foundation.Advisors;
using Schemata.Validation.Skeleton.Advisors;
using Xunit;

namespace Schemata.Resource.Tests;

[Trait("Layer", "Integration")]
public sealed class ValidationCollectorResourceShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Standalone_Resource_Collectors_Prevent_Create_And_Update(bool unrelatedValidation) {
        var services = new ServiceCollection();
        services.AddSingleton<IValidationAdvisor<Payload>>(new Collector<Payload>(Operations.Create, "create"));
        services.AddSingleton<IValidationAdvisor<Payload>>(new Collector<Payload>(Operations.Update, "update"));
        if (unrelatedValidation) services.AddRequestValidation<OtherRequest, string>(Operations.Create);
        using var provider = services.BuildServiceProvider();
        var context = new AdviceContext(provider);
        var payload = new Payload();
        var writes = 0;

        var create = await Assert.ThrowsAsync<ValidationException>(() =>
            new ResourceCreateValidationPipelineAdvisor<Payload, Payload, Payload>().AdviseAsync(context, new(payload, null), _ => {
                writes++;
                return Task.FromResult(new CreateResultBase<Payload>());
            }, default));
        var update = await Assert.ThrowsAsync<ValidationException>(() =>
            new ResourceUpdateValidationPipelineAdvisor<Payload, Payload, Payload>().AdviseAsync(context, new("widgets/one", payload, null), _ => {
                writes++;
                return Task.FromResult(new UpdateResultBase<Payload>());
            }, default));

        Assert.Equal(["create"], Fields(create));
        Assert.Equal(["update"], Fields(update));
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selected_Request_And_Stream_Report_Ordered_Violations_Without_Resolving_Handlers(bool unrelatedValidation) {
        var services = new ServiceCollection();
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
            new InProcessRequestDispatcher(scope.ServiceProvider).SendAsync<Message, string>(new()));
        var stream = provider.GetRequiredService<IStreamDispatcher>().Stream<Message, string>(new());
        await using var iterator = stream.GetAsyncEnumerator();
        var streamed = await Assert.ThrowsAsync<ValidationException>(() => iterator.MoveNextAsync().AsTask());

        Assert.Equal(["first", "second"], Fields(unary));
        Assert.Equal(Fields(unary), Fields(streamed));
    }

    [Fact]
    public async Task Selecting_A_Different_Request_Does_Not_Activate_A_Collector() {
        var services = new ServiceCollection();
        services.AddRequestValidation<OtherRequest, string>(Operations.Create);
        services.AddSingleton<IValidationAdvisor<Message>>(new Collector<Message>(null, "unselected"));
        services.AddSingleton<IRequestHandler<Message, string>, Handler>();
        using var provider = services.BuildServiceProvider();

        Assert.Equal("accepted", await new InProcessRequestDispatcher(provider).SendAsync<Message, string>(new()));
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

    private sealed class Payload : ICanonicalName
    {
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }

    private sealed record OtherRequest : IRequest<string>;
    private sealed record Message : IRequest<string>, IStreamRequest<string>;

    private sealed class Handler : IRequestHandler<Message, string>
    {
        public Task<string> HandleAsync(Message request, AdviceContext context, CancellationToken ct = default) =>
            Task.FromResult("accepted");
    }
}
