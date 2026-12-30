using System;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Schemata.Dispatch.Tests;

[Trait("Layer", "Unit")]
public sealed class RequestContractRegistrationShould
{
    [Fact]
    public void Reject_Runtime_Registration_With_An_Incompatible_Response_Type() {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() =>
            services.AddRequestContract(typeof(CountWidgets), typeof(string), "widgets.count"));
    }

    private sealed record CountWidgets : IQuery<int>;
}
