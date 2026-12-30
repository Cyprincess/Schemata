#nullable enable
using System;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Entity.Repository;
using Schemata.Expressions.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Tests.Shared;
using Xunit;

namespace Schemata.Flow.Skeleton.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ScriptCompilerIsolationShould
{
    [Fact]
    public async Task Identical_Scripts_Use_The_Compiler_Selected_By_Each_Host() {
        const string key = "host-score";
        const string source = "score(input)";
        var script = new ScriptTask<int, string> {
            Name = "score", Language = key, Script = source,
            Input = (_, _) => ValueTask.FromResult(7),
            Output = (context, result, _) => {
                context.Token.Annotations["score"] = result;
                return ValueTask.CompletedTask;
            },
        };
        var definition = new ProcessDefinition { Name = "scoring" };
        definition.Elements.Add(script);
        definition.Freeze();

        await using var first = CreateHost(value => "east:" + value);
        await using var second = CreateHost(value => "west:" + (value + 1));

        Assert.Equal("east:7", await RunAsync(first));
        Assert.Equal("west:8", await RunAsync(second));
        Assert.Equal("east:7", await RunAsync(first));

        static ServiceProvider CreateHost(Expression<Func<int, string>> implementation) {
            var tree = Mock.Of<IExpressionTree>(value => value.Language == key);
            var compiler = new Mock<IExpressionCompiler>(MockBehavior.Strict);
            compiler.Setup(value => value.Parse(source)).Returns(tree);
            compiler.Setup(value => value.Compile<int, string>(tree, null)).Returns(implementation);
            return new ServiceCollection().AddKeyedSingleton(key, compiler.Object).BuildServiceProvider();
        }

        async Task<string?> RunAsync(IServiceProvider services) {
            var process = new SchemataProcess { Name = "instance", CanonicalName = "processes/instance" };
            var context = FlowTestCreation.Context(Mock.Of<IUnitOfWork>(), services);
            var token = new SchemataProcessToken { CanonicalName = "processes/instance/tokens/current" };
            await FlowTaskInvocation.InvokeAsync(script, definition, process, token, context, null, default);
            return token.Annotations["score"];
        }
    }
}
