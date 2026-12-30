using Microsoft.AspNetCore.Hosting;

namespace Schemata.Tests.FlowTransport;

public sealed class ParticipantWebAppFactory : FlowWebAppFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ParticipantSecurity", "true");
    }
}
