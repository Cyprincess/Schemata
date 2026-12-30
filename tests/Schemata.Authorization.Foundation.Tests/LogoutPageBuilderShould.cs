using System;
using System.Text.Encodings.Web;
using Schemata.Authorization.Foundation.Handlers;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public class LogoutPageBuilderShould
{
    [Fact]
    public void Render_Only_Notifications_Without_A_Registered_Redirect() {
        var page = LogoutPageBuilder.Build(["https://rp.example/logout"], null);
        Assert.Contains("<iframe src=\"https://rp.example/logout\"", page);
        Assert.DoesNotContain("http-equiv=\"refresh\"", page);
        Assert.DoesNotContain("window.location", page);
    }

    [Fact]
    public void Encode_Script_Breakout_And_Unicode_Line_Separators_In_Logout_Redirect() {
        const string redirect = "https://rp.example/cb?</script><script>alert(1)</script>\u2028\u2029";

        var page = LogoutPageBuilder.Build([], redirect);
        var start = page.IndexOf("<script>", StringComparison.Ordinal);
        var end = page.IndexOf("</script>", start, StringComparison.Ordinal);
        var script = page[start..end];

        Assert.Contains(JavaScriptEncoder.Default.Encode(redirect), script);
        Assert.DoesNotContain("<script>alert(1)</script>", script);
        Assert.DoesNotContain("\u2028", script);
        Assert.DoesNotContain("\u2029", script);
    }
}
