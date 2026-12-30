using System;
using System.Security.Cryptography;
using System.Text;
using Schemata.Authorization.Foundation.Services;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public sealed class SessionStateFormulatorShould
{
    [Fact]
    public void Build_The_Exact_Sha256_Base64Url_Session_State_Without_Spaces() {
        const string client  = "client-1";
        const string origin  = "https://client.example";
        const string opstate = "opstate-1";
        const string salt    = "0011223344556677";
        var digest = SHA256.HashData(Encoding.ASCII.GetBytes(
                                         "client-1 https://client.example opstate-1 0011223344556677"));
        var expected = $"{Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.{salt}";
        var subject  = new SessionStateFormulator();

        var first  = subject.Build(client, origin, opstate, salt);
        var second = subject.Build(client, origin, opstate, "8899AABBCCDDEEFF");

        Assert.Equal(expected, first);
        Assert.DoesNotContain(" ", first);
        Assert.NotEqual(first, second);
    }
}
