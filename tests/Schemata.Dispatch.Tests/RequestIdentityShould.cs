using System;
using System.IO;
using System.Security.Claims;
using Xunit;

namespace Schemata.Dispatch.Tests;

[Trait("Layer", "Unit")]
public sealed class RequestIdentityShould
{
    [Fact]
    public void Distinguish_Absent_Anonymous_And_Authenticated_Callers_And_Reject_Downgrade() {
        Assert.Null(RequestIdentity.Capture(null));

        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        var anonSnap  = RequestIdentity.Capture(anonymous);
        Assert.NotNull(anonSnap);
        var restoredAnon = anonSnap.Restore();
        Assert.NotNull(restoredAnon.Identity);
        Assert.False(restoredAnon.Identity.IsAuthenticated);

        var authenticated = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u-1")], "Bearer"));
        Assert.Throws<InvalidOperationException>(() =>
            RequestIdentity.Capture(authenticated, allowIdentity: i => i.AuthenticationType == "OtherScheme"));

        var whitespaceAuth = new RequestIdentity([new RequestClaimsIdentity("   ", ClaimTypes.Name, ClaimTypes.Role, [])]);
        Assert.Throws<InvalidDataException>(() => whitespaceAuth.Restore());
    }
}
