using System;
using System.Threading.Tasks;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Resource;
using Xunit;

namespace Schemata.Abstractions.Tests;

public class HandledResponseRunnerShould
{
    [Fact]
    public async Task Stage_Continue_Returns_No_Handled_Response() {
        var carrier = new HandledResponse<DeleteResultBase<string>>();

        var result = await HandledResponseRunner.RunAsync(
            carrier, () => Task.FromResult(AdviseResult.Continue), Blocked);

        Assert.Null(result);
    }

    [Fact]
    public async Task Stage_Handle_Without_A_Response_Raises_The_Blocked_Exception() {
        var carrier = new HandledResponse<DeleteResultBase<string>>();

        await Assert.ThrowsAsync<NotSupportedException>(() => HandledResponseRunner.RunAsync(
            carrier, () => Task.FromResult(AdviseResult.Handle), Blocked));
    }

    [Fact]
    public async Task Stage_Handle_Without_A_Response_Returns_The_Delete_Fallback() {
        var carrier  = new HandledResponse<DeleteResultBase<string>>();
        var fallback = new DeleteResultBase<string>();

        var result = await HandledResponseRunner.RunAsync(
            carrier, () => Task.FromResult(AdviseResult.Handle), Blocked, () => fallback);

        Assert.Same(fallback, result);
    }

    private static Exception Blocked() => new NotSupportedException("blocked");
}
