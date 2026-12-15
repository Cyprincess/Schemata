using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Filters;
using Xunit;

namespace Schemata.Authorization.Tests;

public class SecurityHeadersShould
{
    [Theory]
    [InlineData("frame-ancestors https://portal.example", "frame-ancestors https://portal.example")]
    [InlineData(null, "frame-ancestors 'none'")]
    public void CheckSessionOverridesFrameGuardsOnlyWhenConfigured(string? directive, string expected) {
        var services = new ServiceCollection();
        services.Configure<SchemataAuthorizationOptions>(options => options.ResponseHeaders.CheckSessionFrameAncestors = directive);
        using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = provider };
        var context = new ResultExecutingContext(new(http, new(), new()), [], new EmptyResult(), new());
        new NoCacheResponseAttribute().OnResultExecuting(context);
        new CheckSessionFrameAttribute().OnResultExecuting(context);

        Assert.Equal(expected, http.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Equal(directive is null ? "DENY" : string.Empty, http.Response.Headers.XFrameOptions.ToString());
        Assert.Equal("no-store", http.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public void Apply_Frame_Guard_And_Cache_Headers_To_Every_Result() {
        var http    = new DefaultHttpContext();
        var context = new ResultExecutingContext(
            new(http, new(), new()),
            [], new EmptyResult(), new());

        new NoCacheResponseAttribute().OnResultExecuting(context);

        Assert.Equal("no-store",              http.Response.Headers.CacheControl);
        Assert.Equal("no-cache",              http.Response.Headers.Pragma);
        Assert.Equal("DENY",                  http.Response.Headers.XFrameOptions);
        Assert.Equal("frame-ancestors 'none'", http.Response.Headers.ContentSecurityPolicy);
    }

    [Fact]
    public void Preserve_Existing_Host_Content_Security_Policy() {
        var http = new DefaultHttpContext();
        http.Response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors https://portal.example";
        var context = new ResultExecutingContext(
            new(http, new(), new()),
            [], new EmptyResult(), new());

        new NoCacheResponseAttribute().OnResultExecuting(context);

        Assert.Equal("no-store", http.Response.Headers.CacheControl);
        Assert.Equal("no-cache", http.Response.Headers.Pragma);
        Assert.Equal("DENY",     http.Response.Headers.XFrameOptions);
        Assert.Equal("default-src 'self'; frame-ancestors https://portal.example",
            http.Response.Headers.ContentSecurityPolicy);
    }

    [Fact]
    public void Apply_Custom_Header_Overrides_And_Omit_Null_Headers() {
        var services = new ServiceCollection();
        services.Configure<SchemataAuthorizationOptions>(options => {
            options.ResponseHeaders.CacheControl          = "private, no-store";
            options.ResponseHeaders.Pragma                = null;
            options.ResponseHeaders.XFrameOptions         = "SAMEORIGIN";
            options.ResponseHeaders.ContentSecurityPolicy = null;
        });
        using var provider = services.BuildServiceProvider();
        var http    = new DefaultHttpContext { RequestServices = provider };
        var context = new ResultExecutingContext(
            new(http, new(), new()),
            [], new EmptyResult(), new());

        new NoCacheResponseAttribute().OnResultExecuting(context);

        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
        Assert.False(http.Response.Headers.ContainsKey(HeaderNames.Pragma));
        Assert.Equal("SAMEORIGIN", http.Response.Headers.XFrameOptions);
        Assert.False(http.Response.Headers.ContainsKey(HeaderNames.ContentSecurityPolicy));
    }
}