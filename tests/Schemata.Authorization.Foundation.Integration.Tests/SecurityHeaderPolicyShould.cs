using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Filters;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public class SecurityHeaderPolicyShould
{
    [Theory]
    [InlineData("frame-ancestors https://portal.example", "frame-ancestors https://portal.example")]
    [InlineData(null, "frame-ancestors 'none'")]
    public void Check_Session_Overrides_Frame_Guards_Only_When_Configured(string? directive, string expected) {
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
    public void Apply_Custom_Header_Overrides_And_Omit_Null_Headers() {
        var services = new ServiceCollection();
        services.Configure<SchemataAuthorizationOptions>(options => {
            options.ResponseHeaders.CacheControl          = "private, no-store";
            options.ResponseHeaders.Pragma                = null;
            options.ResponseHeaders.XFrameOptions         = "SAMEORIGIN";
            options.ResponseHeaders.ContentSecurityPolicy = null;
        });
        using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = provider };
        var context = new ResultExecutingContext(new(http, new(), new()), [], new EmptyResult(), new());

        new NoCacheResponseAttribute().OnResultExecuting(context);

        Assert.Equal("private, no-store", http.Response.Headers.CacheControl);
        Assert.False(http.Response.Headers.ContainsKey(HeaderNames.Pragma));
        Assert.Equal("SAMEORIGIN", http.Response.Headers.XFrameOptions);
        Assert.False(http.Response.Headers.ContainsKey(HeaderNames.ContentSecurityPolicy));
    }
}
