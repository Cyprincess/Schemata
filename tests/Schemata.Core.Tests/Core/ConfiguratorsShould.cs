using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using Moq;
using Schemata.Core.Features;
using Xunit;

namespace Schemata.Core.Tests.Core;

public sealed class ConfiguratorsShould
{
    [Fact]
    public void Get_AfterSet_InvokesStoredAction() {
        var configurators = new Configurators();
        var called        = false;

        configurators.Set<string>(_ => called = true);
        var action = configurators.Get<string>();
        action("test");

        Assert.True(called);
    }

    [Fact]
    public void Set_Chain_MultipleActions() {
        var configurators = new Configurators();
        var calls         = new List<int>();

        configurators.Set<string>(_ => calls.Add(1));
        configurators.Set<string>(_ => calls.Add(2));

        var action = configurators.Get<string>();
        action("test");

        Assert.Equal([1, 2], calls);
    }

    [Fact]
    public void Get_AfterSet_TwoArgAction_PassesBothArguments() {
        var configurators = new Configurators();
        var captured      = "";

        configurators.Set<string, int>((s, i) => captured = $"{s}-{i}");
        var action = configurators.Get<string, int>();
        action("hello", 42);

        Assert.Equal("hello-42", captured);
    }

    [Fact]
    public void TryGet_Missing_ReturnFalse() {
        var configurators = new Configurators();

        var found = configurators.TryGet<string>(out var action);

        Assert.False(found);
        Assert.Null(action);
    }

    [Fact]
    public void Get_Missing_ThrowKeyNotFoundException() {
        var configurators = new Configurators();

        Assert.Throws<KeyNotFoundException>(() => configurators.Get<string>());
    }

    [Fact]
    public void Pop_RemoveAndReturn() {
        var configurators = new Configurators();
        var calls = new List<string>();
        configurators.Set<string>(calls.Add);

        var action = configurators.Pop<string>();
        action("popped");

        Assert.Equal(["popped"], calls);
        Assert.False(configurators.TryGet<string>(out var _));
    }

    [Fact]
    public void PopOrDefault_Missing_ReturnNoOp() {
        var configurators = new Configurators();
        var calls = new List<string>();
        configurators.Set<string, int>((value, count) => calls.Add(value + count));

        configurators.PopOrDefault<string>()("ignored");
        configurators.PopOrDefault<string, int>()("actual", 2);

        Assert.Equal(["actual2"], calls);
    }

    [Fact]
    public void PopOrDefault_TwoType_Missing_ReturnNoOp() {
        var configurators = new Configurators();
        var calls = new List<string>();
        configurators.Set<string>(calls.Add);

        configurators.PopOrDefault<string, int>()("ignored", 1);
        configurators.PopOrDefault<string>()("actual");

        Assert.Equal(["actual"], calls);
    }

    [Fact]
    public void AddFeature_Registers_A_Generic_Dependency_On_First_Registration() {
        var schemata = new SchemataOptions();

        schemata.AddFeature<DependentFeature>();

        Assert.True(schemata.HasFeature<DependentFeature>());
        Assert.True(schemata.HasFeature<DependencyFeature>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddFeature_Checks_Registered_Dependency_By_Assembly_Qualified_Name(bool registered) {
        var logger = new Mock<ILogger>();
        var logging = new Mock<ILoggerFactory>();
        logging.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(logger.Object);
        var schemata = new SchemataOptions();
        schemata.ReplaceLoggerFactory(logging.Object);
        if (registered) {
            schemata.AddFeature<DependencyFeature>();
        }

        schemata.AddFeature<NamedDependentFeature>();

        logger.Verify(log => log.Log(LogLevel.Error, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            registered ? Times.Never() : Times.Once());
    }

    [Fact]
    public void ReplaceLoggerFactory_Retargets_The_Cached_Builder_Logger() {
        var options = new SchemataOptions();
        var factory = new Mock<ILoggerFactory>();
        factory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(Mock.Of<ILogger>());
        _ = options.Logger;

        options.ReplaceLoggerFactory(factory.Object);
        options.Logger.LogInformation("swapped");

        factory.Verify(f => f.CreateLogger(It.IsAny<string>()), Times.Once);
    }

    public sealed class DependencyFeature : FeatureBase { }

    [DependsOn<DependencyFeature>]
    public sealed class DependentFeature : FeatureBase { }

    [DependsOn("Schemata.Core.Tests.Core.ConfiguratorsShould+" + nameof(DependencyFeature) + ", Schemata.Core.Tests")]
    public sealed class NamedDependentFeature : FeatureBase { }
}
