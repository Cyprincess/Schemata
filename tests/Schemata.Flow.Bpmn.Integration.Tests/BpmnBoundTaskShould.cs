using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Expressions.Cel;
using Schemata.Expressions.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Xunit;

namespace Schemata.Flow.Bpmn.Integration.Tests;

[Trait("Category", "Integration")]
[Trait("Layer", "Integration")]
public class BpmnBoundTaskShould
{
    [Fact]
    public async Task Real_Cel_Result_Is_Applied_Before_Following_Condition() {
        var task = Script();
        var definition = Definition(task, true);
        using var services = Services();
        var snapshot = await RunAsync(definition, services);

        var token = Assert.Single(snapshot.Tokens);
        Assert.Equal("approved", token.StateName);
        Assert.Equal("42", token.Annotations["score"]);
    }

    [Fact]
    public async Task Real_Cel_Result_Is_Applied_To_Typed_List_Output() {
        var task = new ScriptTask<ScoreInput, List<long>> {
            Name = "score", Language = "cel", Script = "[factor * 2, factor].filter(score, score > 25)",
            Input = (_, _) => ValueTask.FromResult(new ScoreInput { Factor = 21 }),
            Output = (context, result, _) => {
                context.Token.Annotations["score"] = string.Join(",", result);
                return ValueTask.CompletedTask;
            },
        };
        using var services = Services();
        var snapshot = await RunAsync(Definition(task, true), services);

        var token = Assert.Single(snapshot.Tokens);
        Assert.Equal("42", token.Annotations["score"]);
        Assert.Equal("approved", token.StateName);
    }

    [Theory]
    [InlineData("[factor * 2, null]", "42,missing", "next")]
    [InlineData("[]", "", "next")]
    public async Task Real_Cel_Literal_Is_Applied_To_A_Typed_Sequence_Output(string script, string annotation, string branch) {
        var task = new ScriptTask<ScoreInput, IEnumerable<long?>> {
            Name = "score", Language = "cel", Script = script,
            Input = (_, _) => ValueTask.FromResult(new ScoreInput { Factor = 21 }),
            Output = (context, result, _) => {
                context.Token.Annotations["score"] = string.Join(",", result.Select(value =>
                    value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "missing"));
                return ValueTask.CompletedTask;
            },
        };
        using var services = Services();
        var snapshot = await RunAsync(Definition(task, true), services);

        var token = Assert.Single(snapshot.Tokens);
        Assert.Equal(annotation, token.Annotations["score"]);
        Assert.Equal(branch, token.StateName);
    }

    [Theory]
    [InlineData(21L)]
    [InlineData(-21L)]
    public async Task Real_Cel_Result_Is_Applied_Only_When_Nested_List_Is_Not_Null(long factor) {
        FlowTaskContext? reached = null;
        var task = new ScriptTask<ScoreInput, List<List<object?>>?> {
            Name = "score", Language = "cel",
            Script = "factor > 0 ? [factor * 2, factor].filter(s, s > 25).map(s, [s]) : null",
            Input = (context, _) => {
                reached = context;
                return ValueTask.FromResult(new ScoreInput { Factor = factor });
            },
            Output = (context, result, _) => {
                context.Token.Annotations["score"] = string.Join(",", result!.SelectMany(scores => scores));
                return ValueTask.CompletedTask;
            },
        };
        using var services = Services();
        var definition = Definition(task, true);
        if (factor < 0) {
            var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => RunAsync(definition, services));

            AssertReason("FLOW_TASK_OUTPUT_INVALID", error);
            Assert.Null(error.InnerException);
            Assert.NotNull(reached);
            Assert.False(reached.Token.Annotations.ContainsKey("score"));
            Assert.NotEqual("approved", reached.Token.StateName);
        } else {
            var snapshot = await RunAsync(definition, services);

            var token = Assert.Single(snapshot.Tokens);
            Assert.Equal("42", token.Annotations["score"]);
            Assert.Equal("approved", token.StateName);
        }
    }

    [Fact]
    public async Task Frozen_Function_And_Field_Tables_Keep_Original_Execution() {
        var options = new ExpressionCompileOptions();
        options.Functions["doubleScore"] = new(args => Expression.Multiply(args[0], Expression.Constant(2L)));
        var mapping = new Dictionary<string, string> { ["level"] = "risk_level" };
        var task = Script();
        task.Script = "doubleScore(factor)";
        task.Options = options;
        var rule = Rule();
        rule.Outputs = mapping;
        var definition = Definition(task);
        var next = definition.Elements.Single(element => element.Name == "next");
        definition.Elements.Add(rule);
        definition.Flows.Single(flow => flow.Source == task).Target = rule;
        definition.Flows.Add(new() { Source = rule, Target = next });
        definition.Freeze();
        options.Functions["doubleScore"] = new(args => Expression.Multiply(args[0], Expression.Constant(3L)));
        mapping["level"] = "changed";
        Assert.Throws<NotSupportedException>(() => task.Options!.Functions.Clear());
        Assert.Throws<InvalidOperationException>(() => task.Script = "factor * 3");
        Assert.Throws<InvalidOperationException>(() => rule.Key = "replacement");
        Assert.Throws<InvalidOperationException>(() => rule.Version = "two");
        Assert.Throws<InvalidOperationException>(() => task.Output = (_, _, _) => ValueTask.CompletedTask);
        Assert.Throws<InvalidOperationException>(() => task.Language = "other");
        Assert.Throws<InvalidOperationException>(() => task.Input = (_, _) => ValueTask.FromResult(new ScoreInput()));
        Assert.Throws<InvalidOperationException>(() => rule.Outputs = new Dictionary<string, string>());
        using var services = Services();
        var snapshot = await RunAsync(definition, services);

        var token = Assert.Single(snapshot.Tokens);
        Assert.Equal("42", token.Annotations["score"]);
        Assert.Equal("high", token.Annotations["risk_level"]);
        Assert.False(token.Annotations.ContainsKey("changed"));
    }

    [Theory]
    [InlineData("missing", "undeclared reference to 'missing' (in container '')")]
    [InlineData("numerator / denominator", "divide by zero")]
    public async Task Cel_Error_Value_Stops_Output_Guard_And_Progression(string script, string message) {
        FlowTaskContext? reached = null;
        var output = false;
        var guard = false;
        var task = new ScriptTask<IReadOnlyDictionary<string, object?>, object> {
            Name = "dynamic", Language = "cel", Script = script,
            Input = (context, _) => {
                reached = context;
                return ValueTask.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["numerator"] = 42L, ["denominator"] = 0L });
            },
            Output = (context, _, _) => { output = true; context.Token.Annotations["result"] = "applied"; return ValueTask.CompletedTask; },
        };
        var definition = Definition(task, true);
        definition.Flows.Single(flow => flow.Condition is not null).Condition = new LambdaConditionExpression {
            Lambda = _ => { guard = true; return ValueTask.FromResult(true); },
        };
        using var services = Services();
        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => RunAsync(definition, services));

        Assert.NotNull(error.Details);
        var info = Assert.Single(error.Details.OfType<ErrorInfoDetail>());
        Assert.Equal("FLOW_TASK_EXPRESSION_INVALID", info.Reason);
        Assert.Equal("dynamic", info.Metadata!["name"]);
        Assert.Equal("cel", info.Metadata["language"]);
        Assert.Equal("CEL_EVALUATION_ERROR", info.Metadata["expression_reason"]);
        Assert.Equal(message, info.Metadata["expression_message"]);
        var violation = Assert.Single(Assert.Single(error.Details.OfType<PreconditionFailureDetail>()).Violations!);
        Assert.Equal("dynamic", violation.Subject);
        Assert.Equal("script", violation.Type);
        Assert.Equal("Script", violation.Description);
        Assert.False(output);
        Assert.False(guard);
        Assert.NotNull(reached);
        Assert.False(reached.Token.Annotations.ContainsKey("result"));
        Assert.NotEqual("next", reached.Token.StateName);
        Assert.NotEqual("approved", reached.Token.StateName);
    }

    [Fact]
    public async Task Dynamic_Script_Accepts_Application_Object_Without_Error_Marker() {
        var value = new ScoreInput { Factor = 42 };
        object? applied = null;
        var task = new ScriptTask<IReadOnlyDictionary<string, object?>, object> {
            Name = "dynamic", Language = "cel", Script = "value",
            Input = (_, _) => ValueTask.FromResult<IReadOnlyDictionary<string, object?>>(new Dictionary<string, object?> { ["value"] = value }),
            Output = (_, result, _) => { applied = result; return ValueTask.CompletedTask; },
        };
        using var services = Services();
        var snapshot = await RunAsync(Definition(task), services);

        Assert.Same(value, applied);
        Assert.Equal(42, Assert.IsType<ScoreInput>(applied).Factor);
        Assert.Equal("next", Assert.Single(snapshot.Tokens).StateName);
    }

    [Fact]
    public async Task Keyed_Application_Rule_Maps_Actual_Business_Result() {
        using var services = Services();
        var snapshot = await RunAsync(Definition(Rule()), services);
        var token = Assert.Single(snapshot.Tokens);
        Assert.Equal("next", token.StateName);
        Assert.Equal("high", token.Annotations["risk_level"]);
        Assert.Equal("42", token.Annotations["evaluated_score"]);
    }

    [Theory]
    [InlineData(RuleNoMatchPolicy.Fail)]
    [InlineData(RuleNoMatchPolicy.Continue)]
    public async Task NoMatch_Policy_Controls_Progression_Without_Applying_Output(RuleNoMatchPolicy policy) {
        var rule = Rule();
        FlowTaskContext? reached = null;
        rule.Input = (context, ct) => { reached = context; ct.ThrowIfCancellationRequested(); return ValueTask.FromResult(new ScoreInput { Factor = -1 }); };
        rule.NoMatch = policy;
        using var services = Services();
        if (policy == RuleNoMatchPolicy.Fail) {
            var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => RunAsync(Definition(rule), services));
            AssertReason("FLOW_RULE_NO_MATCH", error);
            Assert.NotNull(reached);
            Assert.False(reached.Token.Annotations.ContainsKey("risk_level"));
            Assert.False(reached.Token.Annotations.ContainsKey("evaluated_score"));
            Assert.NotEqual("next", reached.Token.StateName);
        } else {
            var snapshot = await RunAsync(Definition(rule), services);
            var token = Assert.Single(snapshot.Tokens);
            Assert.Equal("next", token.StateName);
            Assert.False(token.Annotations.ContainsKey("risk_level"));
            Assert.False(token.Annotations.ContainsKey("evaluated_score"));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("scalar")]
    [InlineData("conversion")]
    [InlineData("null")]
    public async Task Invalid_Field_Table_Does_Not_Write_Any_Annotation(string failure) {
        var invalid = new Mock<IConvertible>();
        invalid.Setup(value => value.ToString(It.IsAny<IFormatProvider>())).Throws<FormatException>();
        object? output = failure switch {
            "scalar" => 42L,
            "conversion" => new Dictionary<string, object?> { ["first"] = "valid", ["second"] = invalid.Object },
            "null" => null,
            _ => new Dictionary<string, object?> { ["first"] = "valid" },
        };
        FlowTaskContext? reached = null;
        var rule = new BusinessRuleTask<ScoreInput, object> {
            Name = "invalid", Key = "fields", Version = "one",
            Input = (context, ct) => { reached = context; ct.ThrowIfCancellationRequested(); return ValueTask.FromResult(new ScoreInput { Factor = 21 }); },
            Output = (context, _, _) => { context.Token.Annotations["applied"] = "yes"; return ValueTask.CompletedTask; },
            Outputs = new Dictionary<string, string> { ["first"] = "first", ["second"] = "second" },
        };
        using var services = new ServiceCollection().AddKeyedSingleton<IFlowRuleHandler<ScoreInput, object>>(("fields", "one"), new FieldRule(output)).BuildServiceProvider();
        var error = await Assert.ThrowsAsync<FailedPreconditionException>(() => RunAsync(Definition(rule), services));
        AssertReason("FLOW_TASK_OUTPUT_INVALID", error);
        Assert.NotNull(reached);
        Assert.False(reached.Token.Annotations.ContainsKey("first"));
        Assert.False(reached.Token.Annotations.ContainsKey("second"));
        Assert.False(reached.Token.Annotations.ContainsKey("applied"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_During_Binding_Stops_Auto_Progression(bool output) {
        using var cancellation = new CancellationTokenSource();
        var task = Script();
        FlowTaskContext? reached = null;
        task.Input = (context, ct) => {
            reached = context;
            if (!output) cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new ScoreInput { Factor = 21 });
        };
        task.Output = (context, _, ct) => { cancellation.Cancel(); ct.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; };
        using var services = Services();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(Definition(task), services, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.NotNull(reached);
        Assert.False(reached.Token.Annotations.ContainsKey("score"));
        Assert.NotEqual("next", reached.Token.StateName);
    }

    [Fact]
    public async Task Application_Rule_Cancellation_Does_Not_Apply_Result_Or_Advance() {
        using var cancellation = new CancellationTokenSource();
        var boundary = new Mock<IRiskAssessment>();
        boundary.Setup(value => value.Classify(42L)).Callback(() => cancellation.Cancel()).Returns("high");
        using var services = new ServiceCollection().AddSingleton(boundary.Object)
            .AddKeyedSingleton<IFlowRuleHandler<ScoreInput, IReadOnlyDictionary<string, object?>>, RiskRule>(("risk", "one"))
            .BuildServiceProvider();
        FlowTaskContext? reached = null;
        var rule = Rule();
        rule.Input = (context, ct) => { reached = context; ct.ThrowIfCancellationRequested(); return ValueTask.FromResult(new ScoreInput { Factor = 21 }); };
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(Definition(rule), services, cancellation.Token));
        Assert.Equal(cancellation.Token, error.CancellationToken);
        Assert.NotNull(reached);
        Assert.False(reached.Token.Annotations.ContainsKey("risk_level"));
        Assert.False(reached.Token.Annotations.ContainsKey("evaluated_score"));
        Assert.NotEqual("next", reached.Token.StateName);
    }

    [Fact]
    public async Task Refused_Trigger_Does_Not_Run_Cel_And_Cel_Error_After_Acceptance_Is_A_Failure() {
        using var services = Services();
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1", DefinitionName = "guarded-script" };
        var context = Schemata.Tests.Shared.FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var engine = new BpmnEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        var start = new StartEvent { Name = "start" };
        var message = new Message<ScriptInput> { Name = "evaluate" };
        var wait = new FlowEvent { Name = "wait", Position = EventPosition.IntermediateCatch, Definition = message };
        var decision = new ExclusiveGateway { Name = "decide" };
        var script = new ScriptTask<ScoreInput, long> {
            Name = "score", Language = "cel", Script = "42 / factor",
            Input = (task, _) => new(new ScoreInput { Factor = Assert.IsType<ScriptInput>(task.Payload).Divisor }),
            Output = (task, score, _) => {
                task.Token.Annotations["score"] = score.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return ValueTask.CompletedTask;
            },
        };
        var end = new EndEvent { Name = "end" };
        var graph = new ProcessDefinition {
            Name = process.DefinitionName, Elements = { start, wait, decision, script, end },
            Flows = {
                new() { Source = start, Target = wait },
                new() { Source = wait, Target = decision },
                new() { Source = decision, Target = script, Condition = new LambdaConditionExpression {
                    Lambda = condition => new(Assert.IsType<ScriptInput>(condition.Payload).Accept),
                } },
                new() { Source = script, Target = end },
            },
        };
        var waiting = await engine.StartAsync(graph, process, context);
        var token = Assert.Single(waiting.Tokens);
        var matches = await engine.FindTriggerTargetsAsync(graph, process, waiting.Tokens, context, message);
        var match = Assert.Single(matches);

        await Assert.ThrowsAsync<FlowTriggerConditionNotMetException>(() =>
            engine.TriggerAsync(graph, process, waiting.Tokens, context, message, [(match, new ScriptInput(false, 0))]).AsTask());
        Assert.Equal(("wait", "wait", "Waiting"), (token.StateName, token.WaitingAtName, token.State));
        Assert.Empty(token.Bookkeeping);
        Assert.Empty(token.Annotations);

        await Assert.ThrowsAsync<DivideByZeroException>(() =>
            engine.TriggerAsync(graph, process, waiting.Tokens, context, message, [(match, new ScriptInput(true, 0))]).AsTask());
        Assert.Equal("wait", token.WaitingAtName);
        Assert.Empty(token.Annotations);
    }

    private sealed record ScriptInput(bool Accept, long Divisor);

    private static ScriptTask<ScoreInput, long> Script() => new() {
        Name = "score", Language = "cel", Script = "factor * 2",
        Input = (_, ct) => { ct.ThrowIfCancellationRequested(); return ValueTask.FromResult(new ScoreInput { Factor = 21 }); },
        Output = (context, result, ct) => { ct.ThrowIfCancellationRequested(); context.Token.Annotations["score"] = result.ToString(System.Globalization.CultureInfo.InvariantCulture); return ValueTask.CompletedTask; },
    };

    private static BusinessRuleTask<ScoreInput, IReadOnlyDictionary<string, object?>> Rule() => new() {
        Name = "risk", Key = "risk", Version = "one",
        Input = (_, ct) => { ct.ThrowIfCancellationRequested(); return ValueTask.FromResult(new ScoreInput { Factor = 21 }); },
        Output = (context, result, ct) => { ct.ThrowIfCancellationRequested(); context.Token.Annotations["evaluated_score"] = Convert.ToString(result["score"], System.Globalization.CultureInfo.InvariantCulture); return ValueTask.CompletedTask; },
        Outputs = new Dictionary<string, string> { ["level"] = "risk_level" },
    };

    private static ServiceProvider Services() {
        var boundary = new Mock<IRiskAssessment>();
        boundary.Setup(value => value.Classify(42L)).Returns("high");
        return new ServiceCollection().AddCelExpressions().AddSingleton(boundary.Object)
            .AddKeyedSingleton<IFlowRuleHandler<ScoreInput, IReadOnlyDictionary<string, object?>>, RiskRule>(("risk", "one"))
            .BuildServiceProvider();
    }

    private static async Task<ProcessSnapshot> RunAsync(ProcessDefinition definition, IServiceProvider services, CancellationToken ct = default) {
        var process = new SchemataProcess { Name = "p1", CanonicalName = "processes/p1", DefinitionName = definition.Name };
        var context = Schemata.Tests.Shared.FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
        var engine = new BpmnEngine<SchemataProcess, SchemataProcessToken, SchemataProcessTransition>();
        return await engine.StartAsync(definition, process, context, ct);
    }

    private static ProcessDefinition Definition(Activity task, bool condition = false) {
        var start = new FlowEvent { Name = "start", Position = EventPosition.Start };
        var next = new UserTask { Name = "next" };
        var approved = new UserTask { Name = "approved" };
        var decision = new ExclusiveGateway { Name = "decision" };
        var end = new FlowEvent { Name = "end", Position = EventPosition.End };
        var definition = new ProcessDefinition { Name = "bound-task", Elements = { start, task, next, end }, Flows = { new() { Source = start, Target = task }, new() { Source = task, Target = condition ? decision : next }, new() { Source = next, Target = end } } };
        if (condition) {
            definition.Elements.AddRange([decision, approved]);
            definition.Flows.AddRange([
                new() { Source = decision, Target = approved, Condition = new LambdaConditionExpression { Lambda = context => ValueTask.FromResult(context.TokenEntity!.Annotations.TryGetValue("score", out var score) && score == "42") } },
                new() { Source = decision, Target = next, IsDefault = true },
                new() { Source = approved, Target = end },
            ]);
        }
        return definition;
    }

    private static void AssertReason(string reason, FailedPreconditionException error) => Assert.Equal(reason, Assert.Single(error.Details!.OfType<ErrorInfoDetail>()).Reason);

    public sealed class ScoreInput { public long Factor { get; set; } }
    public interface IRiskAssessment { string Classify(long score); }
    public sealed class RiskRule(IRiskAssessment assessment) : IFlowRuleHandler<ScoreInput, IReadOnlyDictionary<string, object?>>
    {
        public ValueTask<BusinessRuleResult<IReadOnlyDictionary<string, object?>>> EvaluateAsync(ScoreInput input, FlowTaskContext context, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            if (input.Factor < 0) return ValueTask.FromResult(new BusinessRuleResult<IReadOnlyDictionary<string, object?>>(false));
            var score = input.Factor * 2;
            IReadOnlyDictionary<string, object?> result = new Dictionary<string, object?> { ["score"] = score, ["level"] = assessment.Classify(score) };
            return ValueTask.FromResult(new BusinessRuleResult<IReadOnlyDictionary<string, object?>>(true, result));
        }
    }

    private sealed class FieldRule(object? invalidOutput) : IFlowRuleHandler<ScoreInput, object>
    {
        public ValueTask<BusinessRuleResult<object>> EvaluateAsync(ScoreInput input, FlowTaskContext context, CancellationToken ct) {
            ct.ThrowIfCancellationRequested();
            if (invalidOutput is Dictionary<string, object?> fields) fields["first"] = input.Factor * 2;
            return ValueTask.FromResult(new BusinessRuleResult<object>(true, invalidOutput));
        }
    }
}
