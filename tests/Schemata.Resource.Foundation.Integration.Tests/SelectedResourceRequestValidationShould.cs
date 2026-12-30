using System;
using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Dispatch.Advisors;
using Schemata.Resource.Skeleton.Advisors;
using Schemata.Resource.Foundation.Integration.Tests.Fixtures;
using Schemata.Resource.Skeleton.Commands;
using Schemata.Security.Skeleton;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class SelectedResourceRequestValidationShould
{
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "candidate")]
    [InlineData(true, "candidate")]
    public async Task Run_Each_Payload_Validator_Exactly_Once_In_Either_Registration_Order(bool genericFirst, string? label) {
        var inlineRuns = 0;
        var typedRuns = new ValidationCounter();
        var inlineValidator = new InlineValidator<FreshnessRequest>();
        inlineValidator.RuleFor(request => request.Label).Custom((_, _) => inlineRuns++);
        await using var database = CreateDatabase(genericFirst,
            services => services.AddRequestValidation<CreateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail>,
                CreateResultBase<FreshnessDetail>>(Operations.Create),
            services => {
                services.AddSingleton<IValidator<FreshnessRequest>>(inlineValidator);
                services.AddSingleton(typedRuns);
                services.AddValidator<FreshnessRequest, PayloadValidator>();
            });

        var expected = label is null ? "widgets/resource" : "widgets/candidate";
        var result = Assert.IsType<FreshnessDetail>(await database.CreateAsync(new() { Label = label, ValidateOnly = true }));

        Assert.Equal(expected, result.CanonicalName);
        Assert.Equal(1, inlineRuns);
        Assert.Equal(1, typedRuns.Count);
        Assert.Null(await database.ReadAsync(expected));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "candidate")]
    [InlineData(true, "candidate")]
    public async Task Preserve_Custom_Keyed_Validation_Wrap_In_Either_Registration_Order(bool keyedFirst, string? label) {
        var wrap = new CustomValidationWrap();
        await using var database = CreateDatabase(keyedFirst,
            services => services.AddKeyedScoped<
                IRequestPipelineAdvisor<CreateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail>,
                    CreateResultBase<FreshnessDetail>>>(RequestPipelineStages.Validation, (_, _) => wrap));

        var expected = label is null ? "widgets/resource" : "widgets/candidate";
        var result = Assert.IsType<FreshnessDetail>(await database.CreateAsync(new() { Label = label, ValidateOnly = true }));

        Assert.Equal((expected, "validated"), (result.CanonicalName, result.Note));
        Assert.Equal(1, wrap.Calls);
        Assert.Null(await database.ReadAsync(expected));
    }

    private static FreshnessDatabase CreateDatabase(bool keyedFirst, Action<IServiceCollection> addKeyed,
        Action<IServiceCollection>? configure = null) => new(false, services => {
        services.AddSingleton<IResourceCreateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>, AssignBlankPreviewName>();
        configure?.Invoke(services);
        if (!keyedFirst) addKeyed(services);
    }, beforeResourceRegistration: keyedFirst ? addKeyed : null);

    private sealed class AssignBlankPreviewName : IResourceCreateAdvisor<FreshnessWidget, FreshnessRequest, FreshnessDetail>
    {
        public int Order => 0;

        public Task<AdviseResult> AdviseAsync(AdviceContext ctx, FreshnessRequest request, FreshnessWidget entity,
            System.Security.Claims.ClaimsPrincipal? principal, HandledResponse<CreateResultBase<FreshnessDetail>> handled,
            CancellationToken ct = default) {
            if (request.Label is null) entity.Name = "resource";
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class ValidationCounter
    {
        public int Count { get; set; }
    }

    private sealed class PayloadValidator : AbstractValidator<FreshnessRequest>
    {
        public PayloadValidator(ValidationCounter runs) {
            RuleFor(request => request.Label).Custom((_, _) => runs.Count++);
        }
    }

    private sealed class CustomValidationWrap
        : IRequestPipelineAdvisor<CreateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail>,
            CreateResultBase<FreshnessDetail>>
    {
        public int Order => SecurityOrders.Validation;
        public int Calls { get; private set; }

        public Task<CreateResultBase<FreshnessDetail>> AdviseAsync(AdviceContext ctx,
            CreateResourceRequest<FreshnessWidget, FreshnessRequest, FreshnessDetail> request,
            RequestHandlerContinuation<CreateResultBase<FreshnessDetail>> next, CancellationToken ct = default) {
            Calls++;
            request.Request.Note = "validated";
            return next(ct);
        }
    }
}
