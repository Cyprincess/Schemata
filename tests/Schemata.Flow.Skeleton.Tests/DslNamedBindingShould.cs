using System.Linq;
using System.Threading.Tasks;
using Schemata.Flow.Skeleton.Builders;
using Schemata.Flow.Skeleton.Models;
using Xunit;

namespace Schemata.Flow.Skeleton.Tests;

public class DslNamedBindingShould
{
    [Fact]
    public void On_Enter_Without_Name_Generates_Task_Name_From_Activity() {
        var definition = new AnonymousProcedureProcess();

        var names = definition.Elements.OfType<ProcedureTask>().Select(t => t.Name).ToList();

        Assert.Contains("Enter_Current", names);
        Assert.Contains("Leave_Current", names);
    }


    private sealed class AnonymousProcedureProcess : ProcessDefinition
    {
        public AnonymousProcedureProcess() {
            this.Start().Go(Current);
            this.During(Current)
                .OnEnter((_, ct) => { ct.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; })
                .OnLeave((_, ct) => { ct.ThrowIfCancellationRequested(); return ValueTask.CompletedTask; })
                .Go(Next);
            this.During(Next).End();
        }

        public UserTask Current { get; init; } = null!;

        public UserTask Next { get; init; } = null!;
    }
}
