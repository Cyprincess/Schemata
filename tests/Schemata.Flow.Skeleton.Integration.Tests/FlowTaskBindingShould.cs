using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Expressions.Cel;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Skeleton.Integration.Tests;

public sealed class FlowTaskBindingShould
{
    [Theory]
    [InlineData("language", "FLOW_TASK_LANGUAGE_REQUIRED", "script", "Language")]
    [InlineData("unknown", "FLOW_TASK_COMPILER_NOT_FOUND", "script", "Language")]
    [InlineData("input", "FLOW_TASK_BINDING_REQUIRED", "binding", "Input")]
    [InlineData("output", "FLOW_TASK_BINDING_REQUIRED", "binding", "Output")]
    [InlineData("syntax", "FLOW_TASK_EXPRESSION_INVALID", "script", "Script")]
    [InlineData("type", "FLOW_TASK_EXPRESSION_INVALID", "script", "Script")]
    public async Task Invalid_Script_Binding_Fails_At_Execution(string failure, string reason, string kind, string binding) {
        var task = Script();
        switch (failure) {
            case "language": task.Language = null; break;
            case "unknown": task.Language = "unknown"; break;
            case "input": task.Input = null; break;
            case "output": task.Output = null; break;
            case "syntax": task.Script = "'\\q'"; break;
            case "type": task.Script = "'text'"; break;
        }
        using var services = new ServiceCollection().AddCelExpressions().BuildServiceProvider();

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => InvokeAsync(task, services));

        AssertBindingFailure(error, reason, "score", kind, binding);
    }

    [Theory]
    [InlineData(true, "FLOW_TASK_INPUT_INVALID", "input")]
    [InlineData(false, "FLOW_TASK_OUTPUT_INVALID", "output")]
    public async Task Numeric_Binding_Overflow_Preserves_Cause(bool input, string reason, string kind) {
        var task = Script();
        if (input) {
            task.Input = (_, _) => new(new ScoreInput { Factor = checked(Convert.ToInt32(long.MaxValue)) });
        } else {
            task.Output = (_, result, _) => { _ = checked((byte)(result * 100)); return ValueTask.CompletedTask; };
        }
        using var services = new ServiceCollection().AddCelExpressions().BuildServiceProvider();

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => InvokeAsync(task, services));

        AssertBindingFailure(error, reason, "score", kind, input ? typeof(ScoreInput).FullName : typeof(long).FullName);
        Assert.IsType<OverflowException>(error.InnerException);
    }

    [Theory]
    [InlineData("key", "FLOW_TASK_HANDLER_NOT_FOUND", "rule", "missing")]
    [InlineData("version", "FLOW_TASK_HANDLER_NOT_FOUND", "rule", "risk")]
    [InlineData("input", "FLOW_TASK_BINDING_REQUIRED", "binding", "Input")]
    [InlineData("output", "FLOW_TASK_BINDING_REQUIRED", "binding", "Output")]
    public async Task Unknown_Or_Absent_Rule_Binding_Fails_At_Execution(string failure, string reason, string kind, string binding) {
        var task = new BusinessRuleTask<ScoreInput, long> {
            Name = "risk", Key = "risk", Version = "one",
            Input = (_, _) => new(new ScoreInput { Factor = 21 }),
            Output = (_, _, _) => ValueTask.CompletedTask,
        };
        switch (failure) {
            case "key": task.Key = "missing"; break;
            case "version": task.Version = "missing"; break;
            case "input": task.Input = null; break;
            case "output": task.Output = null; break;
        }
        var handler = new Mock<IFlowRuleHandler<ScoreInput, long>>(MockBehavior.Strict);
        using var services = new ServiceCollection().AddKeyedSingleton(("risk", "one"), handler.Object).BuildServiceProvider();

        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => InvokeAsync(task, services));

        AssertBindingFailure(error, reason, "risk", kind, binding);
    }

    private static ScriptTask<ScoreInput, long> Script() => new() {
        Name = "score", Language = "cel", Script = "factor * 2",
        Input = (_, _) => new(new ScoreInput { Factor = 21 }),
        Output = (_, _, _) => ValueTask.CompletedTask,
    };

    private static Task InvokeAsync(ProcedureTaskBase task, IServiceProvider services) {
        var definition = new ProcessDefinition { Name = "binding", Elements = { task } };
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1", DefinitionName = definition.Name };
        var token = new SchemataProcessToken { Name = "t1", CanonicalName = "processes/p1/tokens/t1", Process = process.CanonicalName };
        var execution = Schemata.Tests.Shared.FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        return FlowTaskInvocation.InvokeAsync(task, definition, process, token, execution, null, CancellationToken.None).AsTask();
    }

    private static void AssertBindingFailure(FailedPreconditionException error, string reason, string subject, string kind, string? binding) {
        Assert.NotNull(error.Details);
        Assert.Equal(reason, Assert.Single(error.Details.OfType<ErrorInfoDetail>()).Reason);
        var violations = Assert.Single(error.Details.OfType<PreconditionFailureDetail>()).Violations;
        Assert.NotNull(violations);
        var violation = Assert.Single(violations);
        Assert.Equal((subject, kind, binding), (violation.Subject, violation.Type, violation.Description));
    }

    public sealed class ScoreInput { public long Factor { get; set; } }
}
