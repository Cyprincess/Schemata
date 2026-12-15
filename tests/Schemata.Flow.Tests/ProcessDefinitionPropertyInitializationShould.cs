using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;
using Xunit;

namespace Schemata.Flow.Tests;

public class ProcessDefinitionPropertyInitializationShould
{
    [Fact]
    public void Initialize_Name_And_Register_Writable_Auto_Properties_Without_Backing_Field_Reflection() {
        var definition = new MixedSetterProcess();

        Assert.NotNull(definition.ProtectedTask);
        Assert.NotNull(definition.InitTask);
        Assert.NotNull(definition.PrivateTask);
        Assert.NotNull(definition.Done);
        Assert.NotNull(definition.Approved);
        Assert.NotNull(definition.Alert);
        Assert.Null(definition.ReadOnlyComputed);

        Assert.Equal(nameof(MixedSetterProcess.ProtectedTask), definition.ProtectedTask.Name);
        Assert.Equal(nameof(MixedSetterProcess.InitTask), definition.InitTask.Name);
        Assert.Equal(nameof(MixedSetterProcess.PrivateTask), definition.PrivateTask.Name);
        Assert.Equal(nameof(MixedSetterProcess.Done), definition.Done.Name);
        Assert.Equal(nameof(MixedSetterProcess.Approved), definition.Approved.Name);
        Assert.Equal(nameof(MixedSetterProcess.Alert), definition.Alert.Name);

        Assert.Contains(definition.ProtectedTask, definition.AllElements);
        Assert.Contains(definition.InitTask, definition.AllElements);
        Assert.Contains(definition.PrivateTask, definition.AllElements);
        Assert.Contains(definition.Done, definition.AllElements);
        Assert.Contains(definition.Approved, definition.Messages);
        Assert.Contains(definition.Alert, definition.Signals);
    }

    private class MixedSetterProcess : ProcessDefinition
    {
        public MixedSetterProcess() {
            this.Start().Go(ProtectedTask);
            this.During(ProtectedTask).Go(InitTask);
            this.During(InitTask).Go(PrivateTask);
            this.During(PrivateTask).Go(Done);
        }

        public UserTask  ProtectedTask    { get; protected set; } = null!;
        public UserTask  InitTask         { get; init; } = null!;
        public NoneTask  PrivateTask      { get; private set; } = null!;
        public EndEvent  Done             { get; init; } = null!;
        public Message   Approved         { get; protected set; } = null!;
        public Signal    Alert            { get; init; } = null!;
        public UserTask? ReadOnlyComputed => null;
    }
}
