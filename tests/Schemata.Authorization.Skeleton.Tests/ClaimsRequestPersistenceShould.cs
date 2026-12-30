using System.Collections.Generic;
using Schemata.Authorization.Skeleton.Models;
using Xunit;

namespace Schemata.Authorization.Skeleton.Tests;

public class ClaimsRequestPersistenceShould
{
    [Fact]
    public void Preserve_The_Qualifiers_Through_The_Token_Persistence_Round_Trip() {
        var userinfo = new Dictionary<string, ClaimsRequestSpec?> {
            ["sub"]   = null,
            ["email"] = new() { Essential = true, Value = "a@example.com" },
            ["zone"]  = new() { Values = ["eu", "us"] },
        };

        var restored = ClaimsRequest.FromUserinfoRequest(ClaimsRequest.SerializeUserinfo(userinfo));

        Assert.NotNull(restored?.Userinfo);
        Assert.Null(restored.Userinfo["sub"]);
        Assert.Equal("a@example.com", restored.Userinfo["email"]?.Value);
        Assert.True(restored.Userinfo["email"]?.Essential);
        Assert.Equal(["eu", "us"], restored.Userinfo["zone"]?.Values);
    }
}
