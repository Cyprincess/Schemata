using System;
using System.IO;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Authorization.Foundation.Integration.Tests.Fixtures;

internal sealed class WebAppFactory(string environment = "Testing", Action<IServiceCollection>? configure = null)
    : WebApplicationFactory<LogoutTestProgram>
{
    public WebAppFactory WithEnvironment(string name) => new(name, configure);

    public WebAppFactory WithServices(Action<IServiceCollection> action) => new(environment, configure + action);

    protected override void ConfigureWebHost(IWebHostBuilder builder) {
        builder.UseEnvironment(environment);
        builder.UseContentRoot(Path.GetDirectoryName(typeof(WebAppFactory).Assembly.Location)!);
        if (configure is not null) builder.ConfigureServices(configure);
    }
}
