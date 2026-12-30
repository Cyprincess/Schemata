using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using FluentValidation.Results;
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

namespace Schemata.Validation.FluentValidation.Integration.Tests;

public sealed class FluentValidatorRegistrationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Registered_Async_Rule_Rejects_Invalid_Plain_Input_Only_When_Selected(bool selected) {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddValidator<Plain, PlainValidator>();
        if (selected) {
            services.AddRequestValidation<Plain, string>(Operations.Create);
            services.AddScoped<IRequestPipelineAdvisor<Plain, string>>(_ => throw new InvalidOperationException("Unselected wrap constructed"));
        }
        var handler = new Mock<IRequestHandler<Plain, string>>(MockBehavior.Strict);
        handler.Setup(h => h.HandleAsync(It.IsAny<Plain>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync("accepted");
        services.AddSingleton(handler.Object);
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var caller = provider.CreateScope();
        var dispatcher = caller.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var invalid = new Plain("");

        if (!selected) {
            Assert.Equal("accepted", await dispatcher.SendAsync<Plain, string>(invalid));
            handler.Verify(h => h.HandleAsync(invalid, It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        var error = await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.ValidationException>(
            () => dispatcher.SendAsync<Plain, string>(invalid));
        Assert.Equal("name", Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!).Field);
        handler.VerifyNoOtherCalls();

        var valid = new Plain("valid");
        Assert.Equal("accepted", await dispatcher.SendAsync<Plain, string>(valid));
        handler.Verify(h => h.HandleAsync(valid, It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Selected_Stream_Awaits_The_Scoped_Rule_And_Disposes_The_Scope_On_Rejection() {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquired = 0;
        var disposed = 0;
        var services = new ServiceCollection();
        services.AddSchemataStreams();
        services.AddScoped(_ => {
            acquired++;
            return new ValidationLease(entered, release, () => disposed++);
        });
        services.AddValidator<StreamRequest, StreamValidator>();
        services.AddStreamValidation<StreamRequest, string>(Operations.List);
        services.AddScoped<IStreamRequestHandler<StreamRequest, string>>(_ => throw new InvalidOperationException("Handler must stay lazy"));
        using var provider = services.BuildServiceProvider(validateScopes: true);
        using var caller = provider.CreateScope();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sequence = caller.ServiceProvider.GetRequiredService<IStreamDispatcher>().Stream<StreamRequest, string>(new());
        await using (var enumerator = sequence.GetAsyncEnumerator(deadline.Token)) {
            Assert.Equal(0, acquired);
            var pending = enumerator.MoveNextAsync().AsTask();
            try {
                await entered.Task.WaitAsync(deadline.Token);
                Assert.False(pending.IsCompleted);
                Assert.Equal(1, acquired);
                Assert.Equal(0, disposed);
            } finally {
                release.TrySetResult();
            }

            var error = await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.ValidationException>(() => pending);
            Assert.Equal("request", Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!).Field);
            Assert.Equal(1, disposed);
        }

        Assert.Equal(1, disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aggregate_Violations_From_Every_Cooperating_Validator_In_Registration_Order(bool emailFirst) {
        var services = new ServiceCollection();
        services.AddDispatch();
        if (emailFirst) {
            services.AddValidator<Contact, ContactEmailValidator>();
            services.AddValidator<Contact, ContactAgeValidator>();
        } else {
            services.AddValidator<Contact, ContactAgeValidator>();
            services.AddValidator<Contact, ContactEmailValidator>();
        }
        services.AddRequestValidation<Contact, string>(Operations.Create);
        var handler = new Mock<IRequestHandler<Contact, string>>();
        handler.Setup(value => value.HandleAsync(It.IsAny<Contact>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>())).ReturnsAsync("accepted");
        services.AddSingleton(handler.Object);
        using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.ValidationException>(
            () => provider.GetRequiredService<IRequestDispatcher>().SendAsync<Contact, string>(new("", 500)));

        var violations = Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!;
        Assert.Equal(emailFirst ? new[] { "email", "age" } : new[] { "age", "email" },
                     violations.Select(value => value.Field));
        handler.Verify(value => value.HandleAsync(It.IsAny<Contact>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Run_A_Repeatedly_Installed_Validator_Only_Once() {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddValidator<Plain, PlainValidator>();
        services.AddValidator<Plain, PlainValidator>();
        services.AddRequestValidation<Plain, string>(Operations.Create);
        var handler = new Mock<IRequestHandler<Plain, string>>();
        services.AddSingleton(handler.Object);
        using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.ValidationException>(
            () => provider.GetRequiredService<IRequestDispatcher>().SendAsync<Plain, string>(new("")));

        Assert.Single(Assert.Single(error.Details!.OfType<BadRequestDetail>()).FieldViolations!);
    }

    [Fact]
    public async Task Register_Every_Closed_Interface_Of_A_Multi_Validator_Implementation() {
        var services = new ServiceCollection();
        services.AddDispatch();
        services.AddValidator<MultiValidator>();
        services.AddRequestValidation<MultiName, string>(Operations.Create);
        services.AddRequestValidation<MultiCode, string>(Operations.Create);
        var nameHandler = new Mock<IRequestHandler<MultiName, string>>();
        nameHandler.Setup(value => value.HandleAsync(It.IsAny<MultiName>(), It.IsAny<AdviceContext>(), It.IsAny<CancellationToken>())).ReturnsAsync("name-accepted");
        services.AddSingleton(nameHandler.Object);
        var codeHandler = new Mock<IRequestHandler<MultiCode, string>>();
        codeHandler.Setup(value => value.HandleAsync(It.IsAny<MultiCode>(),It.IsAny<AdviceContext>(),  It.IsAny<CancellationToken>())).ReturnsAsync("code-accepted");
        services.AddSingleton(codeHandler.Object);
        using var provider = services.BuildServiceProvider();
        var dispatcher = provider.GetRequiredService<IRequestDispatcher>();

        var nameError = await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.ValidationException>(
            () => dispatcher.SendAsync<MultiName, string>(new("")));
        Assert.Equal("name", Assert.Single(Assert.Single(nameError.Details!.OfType<BadRequestDetail>()).FieldViolations!).Field);

        var codeError = await Assert.ThrowsAsync<Schemata.Abstractions.Exceptions.ValidationException>(
            () => dispatcher.SendAsync<MultiCode, string>(new("")));
        Assert.Equal("code", Assert.Single(Assert.Single(codeError.Details!.OfType<BadRequestDetail>()).FieldViolations!).Field);

        Assert.Equal("name-accepted", await dispatcher.SendAsync<MultiName, string>(new("ok")));
        Assert.Equal("code-accepted", await dispatcher.SendAsync<MultiCode, string>(new("ok")));
    }

    public sealed record Contact(string Email, int Age) : IRequest<string>;

    public sealed class ContactEmailValidator : AbstractValidator<Contact>
    {
        public ContactEmailValidator() { RuleFor(value => value.Email).NotEmpty(); }
    }

    public sealed class ContactAgeValidator : AbstractValidator<Contact>
    {
        public ContactAgeValidator() { RuleFor(value => value.Age).InclusiveBetween(0, 150); }
    }

    public sealed record MultiName(string Name) : IRequest<string>;
    public sealed record MultiCode(string Code) : IRequest<string>;

    public sealed class MultiValidator : IValidator<MultiName>, IValidator<MultiCode>
    {
        public Task<ValidationResult> ValidateAsync(IValidationContext context, CancellationToken cancellation) {
            ValidationFailure? failure = context.InstanceToValidate switch {
                MultiName { Name: "" } => new("name", "required"),
                MultiCode { Code: "" } => new("code", "required"),
                _                      => null,
            };

            return Task.FromResult(failure is null ? new ValidationResult() : new ValidationResult([failure]));
        }

        public ValidationResult Validate(IValidationContext context) {
            return ValidateAsync(context, CancellationToken.None).GetAwaiter().GetResult();
        }

        public IValidatorDescriptor CreateDescriptor() { throw new NotSupportedException(); }

        public bool CanValidateInstancesOfType(Type type) { return type == typeof(MultiName) || type == typeof(MultiCode); }

        public ValidationResult Validate(MultiName instance) { return Validate(new ValidationContext<MultiName>(instance)); }

        public Task<ValidationResult> ValidateAsync(MultiName instance, CancellationToken cancellation) {
            return ValidateAsync(new ValidationContext<MultiName>(instance), cancellation);
        }

        public ValidationResult Validate(MultiCode instance) { return Validate(new ValidationContext<MultiCode>(instance)); }

        public Task<ValidationResult> ValidateAsync(MultiCode instance, CancellationToken cancellation) {
            return ValidateAsync(new ValidationContext<MultiCode>(instance), cancellation);
        }
    }

    public sealed record StreamRequest : IStreamRequest<string>;

    public sealed class ValidationLease(TaskCompletionSource entered, TaskCompletionSource release, Action dispose) : IDisposable
    {
        public async Task WaitAsync(CancellationToken ct) {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
        }

        public void Dispose() => dispose();
    }

    public sealed class StreamValidator : AbstractValidator<StreamRequest>
    {
        public StreamValidator(ValidationLease lease) {
            RuleFor(request => request).CustomAsync(async (_, context, ct) => {
                await lease.WaitAsync(ct);
                context.AddFailure("request", "rejected");
            });
        }
    }

    public sealed record Plain(string Name) : IRequest<string>;

    public sealed class PlainValidator : AbstractValidator<Plain>
    {
        public PlainValidator() { RuleFor(value => value.Name).MustAsync(async (name, ct) => { await Task.Yield(); ct.ThrowIfCancellationRequested(); return !string.IsNullOrEmpty(name); }); }
    }
}
