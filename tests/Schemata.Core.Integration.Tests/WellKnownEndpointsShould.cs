using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Schemata.Core.Integration.Tests;

public sealed class WellKnownEndpointsShould
{
    [Theory]
    [InlineData("test", false, "original")]
    [InlineData("/test/", false, "original")]
    [InlineData("Test", true, "replacement")]
    [InlineData(null, false, null)]
    public async Task Serve_Only_Configured_Suffixes_And_Use_The_Last_Handler(string? suffix, bool replace, string? expected) {
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices((context, services) => services.AddSchemata(context.Configuration, context.HostingEnvironment, schema => {
                schema.UseWellKnown(options => {
                    if (suffix is not null) {
                        options.Map(suffix, () => "original");
                    }
                    if (replace) {
                        options.Map("tEsT", () => "replacement");
                    }
                });
            }))
            .Configure(_ => { })).StartAsync();
        using var client = host.GetTestClient();
        using var absent = await client.GetAsync("/.well-known/unmapped");

        using var response = await client.GetAsync("/.well-known/test");
        Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
        if (expected is null) {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        } else {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task Serve_Unprefixed_Entries_Across_Configured_Prefixes_And_Explicit_Prefixed_Routes() {
        using var host = await new HostBuilder().ConfigureWebHost(web => web.UseTestServer()
            .ConfigureServices((context, services) => services.AddSchemata(context.Configuration, context.HostingEnvironment, schema => {
                schema.UseWellKnown(options => {
                    options.AddPrefix("/tenant-a")
                           .AddPrefix("/tenant-b/")
                           .Map("shared", () => "shared")
                           .Map("", "root-only", () => "root")
                           .Map("/tenant-a", "custom", () => "a-only");
                });
            }))
            .Configure(_ => { })).StartAsync();
        using var client = host.GetTestClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/.well-known/shared")).StatusCode);
        Assert.Equal("shared", await client.GetStringAsync("/tenant-a/.well-known/shared"));
        Assert.Equal("shared", await client.GetStringAsync("/tenant-b/.well-known/shared"));
        Assert.Equal("root", await client.GetStringAsync("/.well-known/root-only"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/tenant-a/.well-known/root-only")).StatusCode);
        Assert.Equal("a-only", await client.GetStringAsync("/tenant-a/.well-known/custom"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/tenant-b/.well-known/custom")).StatusCode);
    }
}
