using System.Collections.Generic;
using Microsoft.IdentityModel.Tokens;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton.Models;
using Xunit;

namespace Schemata.Push.WebPush.Tests;

public sealed class WebPushRegistrationValidatorShould
{
    private const string PublicKey = "BGsX0fLhLEJH-Lzm5WOkQPJ3A32BLeszoPShOUXYmMKWT-NC4v4af5uO5-tKfA-eFivOM1drMV7Oy7ZAaDe_UfU";

    [Theory]
    [InlineData("/sub/relative")]
    [InlineData("http://push.example.test/sub/plaintext")]
    public void Reject_Relative_And_Plaintext_Endpoints(string address) {
        var validator = new WebPushRegistrationValidator();
        Assert.Throws<InvalidArgumentException>(() => validator.Validate("browser-one", Binding(address), null));
    }

    [Theory]
    [InlineData("webpush.browser", " ")]
    [InlineData("webpush.channel", "ops")]
    public void Reject_Invalid_Or_Unsupported_Browser_Metadata(string key, string value) {
        var validator = new WebPushRegistrationValidator();
        Assert.Throws<InvalidArgumentException>(() => validator.Validate("browser-one", Binding("https://push.example.test/sub"),
            new Dictionary<string, string?> { [key] = value }));
    }

    [Fact]
    public void Allow_Any_NonEmpty_Browser_Name_Metadata() {
        var validator = new WebPushRegistrationValidator();
        validator.Validate("browser-one", Binding("https://push.example.test/sub"),
            new Dictionary<string, string?> { ["webpush.browser"] = "Firefox/120.0" });
    }

    private static PushBindingMaterial Binding(string address) => new(address, new() {
        [WebPushConstants.PublicKey] = PublicKey,
        [WebPushConstants.AuthSecret] = Base64UrlEncoder.Encode(new byte[16]),
    });
}
