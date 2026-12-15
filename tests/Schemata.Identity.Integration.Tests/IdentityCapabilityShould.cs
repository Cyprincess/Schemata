using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Schemata.Identity.Integration.Tests.Fixtures;
using Xunit;

namespace Schemata.Identity.Integration.Tests;

public class IdentityCapabilityShould
{
    [Fact]
    public async Task Omit_Registration_When_Its_Implementation_Is_Not_Installed() {
        using var baseline = new WebAppFactory();
        using var factory  = baseline.WithWebHostBuilder(builder => builder.UseSetting("Identity:Registration", "false"));
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/Authenticate/Register", new { email = "new@example.com", password = "Password123!" });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using var login = await client.PostAsJsonAsync("/Authenticate/Login", new { username = "missing@example.com", password = "Password123!" });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
    }
}
