using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Schemata.Authorization.Foundation.Filters;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public class SecurityHeadersShould
{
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
}