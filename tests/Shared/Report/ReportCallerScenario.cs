using System;
using System.IO;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Schemata.Report.Testing;

internal static class ReportCallerScenario
{
    internal static SnapshotRelationFixture Fixture(DirectoryInfo keys) => new(services => {
        services.AddDataProtection().PersistKeysToFileSystem(keys).SetApplicationName("ReportCallerContinuations");
        services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter>(new CallerFilter()));
    });

    internal static ClaimsPrincipal Principal(string caller) {
        if (caller == "canonical-alice") return new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "Alice")], "test"));
        if (caller == "other-name-claim") return new(new ClaimsIdentity([new Claim("custom-name", "Alice")], "test", "custom-name", ClaimTypes.Role));
        var identity = new ClaimsIdentity(caller is "unidentified" or "anonymous" ? [] : [new Claim(ClaimTypes.Name, caller == "bob" ? "Bob" : "Alice")],
            caller is "anonymous" or "anonymous-name" or "default-anonymous" ? null : caller == "other-scheme" ? "other" : "test");
        var principal = new ClaimsPrincipal(identity);
        if (caller is "alice-shadow" or "default-anonymous") {
            principal.AddIdentity(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "Bob")], caller == "default-anonymous" ? "test" : null));
        }
        return principal;
    }

    private sealed class CallerFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app => {
            app.Use(async (context, continuation) => {
                context.User = Principal(context.Request.Headers["X-Test-Caller"].ToString());
                await continuation();
            });
            next(app);
        };
    }
}
