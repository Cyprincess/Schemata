using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using Schemata.Push.Skeleton;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Tests;

public sealed class StandardWebhookWireShould
{
    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Send_The_Primary_V2a_Vector_With_The_Original_Bytes() {
        var key = new Mock<IStandardWebhookV2aKey>(MockBehavior.Strict);
        key.SetupGet(k => k.Id).Returns("current");
        key.SetupGet(k => k.PublicKey).Returns(Convert.FromBase64String(WebhookVectors.PublicKey));
        key.Setup(k => k.SignPureEd25519Async(
                It.Is<ReadOnlyMemory<byte>>(d => Convert.ToBase64String(d.ToArray()) == WebhookVectors.Digest),
                CancellationToken.None))
           .ReturnsAsync((ReadOnlyMemory<byte>)Convert.FromBase64String(WebhookVectors.V2a));

        var body    = WebhookVectors.Body();
        var request = new StandardWebhookRequest(new StandardWebhookSigning(new StandardWebhookSigningOptions { EnableV2a = true }));
        using var post = await request.CreateAsync(
            WebhookVectors.Address,
            WebhookVectors.EndpointId,
            WebhookVectors.MessageId,
            WebhookVectors.When,
            PushConstants.MediaTypes.Json, body,
            new StandardWebhookKeySet(Guid.NewGuid(), key.Object, []),
            null,
            CancellationToken.None);

        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal(WebhookVectors.Address, post.RequestUri);
        Assert.Equal(WebhookVectors.MessageId, Assert.Single(post.Headers.GetValues("webhook-id")));
        Assert.Equal("1674087231", Assert.Single(post.Headers.GetValues("webhook-timestamp")));
        Assert.Equal("v2a," + WebhookVectors.V2a, Assert.Single(post.Headers.GetValues("webhook-signature")));
        Assert.DoesNotContain(post.Headers, h => h.Key != "webhook-signature"
            && string.Join(" ", h.Value).Contains(WebhookVectors.EndpointId, StringComparison.Ordinal));
        Assert.Equal(body, await post.Content!.ReadAsByteArrayAsync());
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Send_The_Upstream_V1_Signature_Including_Json_Whitespace() {
        using var key  = StandardWebhookHmacKey.FromEncodedSecret("current", WebhookVectors.Secret);
        var       body = """{"test": 2432232314}"""u8.ToArray();
        var request = new StandardWebhookRequest(new StandardWebhookSigning(new StandardWebhookSigningOptions { EnableV1 = true }));
        using var post = await request.CreateAsync(
            WebhookVectors.Address,
            WebhookVectors.EndpointId,
            "msg_p5jXN8AQM9LWM0D4loKWxJek",
            DateTimeOffset.FromUnixTimeSeconds(1614265330),
            PushConstants.MediaTypes.Json, body,
            new StandardWebhookKeySet(Guid.NewGuid(), key, []),
            null,
            CancellationToken.None);

        Assert.Equal(
            "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=",
            Assert.Single(post.Headers.GetValues("webhook-signature")));
        Assert.Equal(body, await post.Content!.ReadAsByteArrayAsync());
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Bind_Shared_Signer_To_The_Selected_Endpoint() {
        var capturedDigests = new List<byte[]>();
        var sigOne          = Enumerable.Repeat((byte)0x11, 64).ToArray();
        var sigTwo          = Enumerable.Repeat((byte)0x22, 64).ToArray();
        var key             = new Mock<IStandardWebhookV2aKey>(MockBehavior.Strict);
        key.SetupGet(k => k.Id).Returns("shared-ed25519");
        key.SetupGet(k => k.PublicKey).Returns(Convert.FromBase64String(WebhookVectors.PublicKey));
        key.Setup(k => k.SignPureEd25519Async(It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None))
           .ReturnsAsync((ReadOnlyMemory<byte> digest, CancellationToken _) => {
               capturedDigests.Add(digest.ToArray());
               return capturedDigests.Count == 1 ? sigOne : sigTwo;
           });

        var body    = WebhookVectors.Body();
        var keys    = new StandardWebhookKeySet(Guid.NewGuid(), key.Object, []);
        var request = new StandardWebhookRequest(new StandardWebhookSigning(new StandardWebhookSigningOptions { EnableV2a = true }));

        using var first = await request.CreateAsync(
            WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When,
            PushConstants.MediaTypes.Json, body, keys, null, CancellationToken.None);
        using var second = await request.CreateAsync(
            new Uri("https://second.example.test/hooks"), "ep_second", WebhookVectors.MessageId, WebhookVectors.When,
            PushConstants.MediaTypes.Json, body, keys, null, CancellationToken.None);

        var expectedSecondDigest = SHA256.HashData(
            Encoding.ASCII.GetBytes($"ep_second.{WebhookVectors.MessageId}.1674087231.").Concat(body).ToArray());

        Assert.Equal(2, capturedDigests.Count);
        Assert.Equal(WebhookVectors.Digest, Convert.ToBase64String(capturedDigests[0]));
        Assert.Equal(expectedSecondDigest, capturedDigests[1]);
        Assert.Equal(WebhookVectors.MessageId, Assert.Single(first.Headers.GetValues("webhook-id")));
        Assert.Equal(WebhookVectors.MessageId, Assert.Single(second.Headers.GetValues("webhook-id")));
        Assert.DoesNotContain(second.Headers, h => string.Join(" ", h.Value).Contains("ep_second", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Keep_Body_And_Id_On_Retry_After_Key_Revocation() {
        var body    = new byte[] { 0xE6, 0xB1, 0x89, 0x20, 0x0A, 0x00, 0xFF };
        var secret1 = Convert.FromBase64String(WebhookVectors.Secret[StandardWebhookConstants.Prefixes.Secret.Length..]);
        var secret2 = Convert.FromBase64String(WebhookVectors.SecretTwo[StandardWebhookConstants.Prefixes.Secret.Length..]);

        using var currentKey = StandardWebhookHmacKey.FromEncodedSecret("k-new", WebhookVectors.SecretTwo);
        using var oldKey     = StandardWebhookHmacKey.FromEncodedSecret("k-old", WebhookVectors.Secret);

        var signing = new StandardWebhookSigning(new StandardWebhookSigningOptions { EnableV1 = true, EnableV2a = true, EnableRotation = true });
        var request = new StandardWebhookRequest(signing);

        var t1 = WebhookVectors.When;
        var t2 = WebhookVectors.When.AddSeconds(1);

        using var first = await request.CreateAsync(
            WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, t1,
            PushConstants.MediaTypes.OctetStream, body, new StandardWebhookKeySet(Guid.NewGuid(), currentKey, [oldKey]), null, CancellationToken.None);
        using var second = await request.CreateAsync(
            WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, t2,
            PushConstants.MediaTypes.OctetStream, body, new StandardWebhookKeySet(Guid.NewGuid(), currentKey, []), null, CancellationToken.None);

        var wireBody1 = await first.Content!.ReadAsByteArrayAsync();
        var wireBody2 = await second.Content!.ReadAsByteArrayAsync();
        Assert.Equal(body, wireBody1);
        Assert.Equal(body, wireBody2);
        Assert.Equal(WebhookVectors.MessageId, Assert.Single(first.Headers.GetValues("webhook-id")));
        Assert.Equal(WebhookVectors.MessageId, Assert.Single(second.Headers.GetValues("webhook-id")));
        Assert.Equal("1674087231", Assert.Single(first.Headers.GetValues("webhook-timestamp")));
        Assert.Equal("1674087232", Assert.Single(second.Headers.GetValues("webhook-timestamp")));

        var prefix1 = Encoding.ASCII.GetBytes($"{WebhookVectors.MessageId}.1674087231.");
        var prefix2 = Encoding.ASCII.GetBytes($"{WebhookVectors.MessageId}.1674087232.");
        var expectedNew1 = "v1," + Convert.ToBase64String(HMACSHA256.HashData(secret2, (byte[])[.. prefix1, .. body]));
        var expectedOld1 = "v1," + Convert.ToBase64String(HMACSHA256.HashData(secret1, (byte[])[.. prefix1, .. body]));
        var expectedNew2 = "v1," + Convert.ToBase64String(HMACSHA256.HashData(secret2, (byte[])[.. prefix2, .. body]));

        Assert.Equal($"{expectedNew1} {expectedOld1}", Assert.Single(first.Headers.GetValues("webhook-signature")));
        Assert.Equal(expectedNew2, Assert.Single(second.Headers.GetValues("webhook-signature")));

        // Mixed v1 + v2a rotation emits current first, then overlap in configuration order.
        var v2aSig = Enumerable.Repeat((byte)0x5A, 64).ToArray();
        var v2aKey = new Mock<IStandardWebhookV2aKey>(MockBehavior.Strict);
        v2aKey.SetupGet(k => k.Id).Returns("k-ed");
        v2aKey.SetupGet(k => k.PublicKey).Returns(Convert.FromBase64String(WebhookVectors.PublicKey));
        v2aKey.Setup(k => k.SignPureEd25519Async(It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None))
              .ReturnsAsync((ReadOnlyMemory<byte>)v2aSig);

        using var mixed = await request.CreateAsync(
            WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, t2,
            PushConstants.MediaTypes.OctetStream, body, new StandardWebhookKeySet(Guid.NewGuid(), v2aKey.Object, [currentKey]), null, CancellationToken.None);
        Assert.Equal(
            $"v2a,{Convert.ToBase64String(v2aSig)} {expectedNew2}",
            Assert.Single(mixed.Headers.GetValues("webhook-signature")));
    }

    [Theory]
    [Trait("Layer", "Unit")]
    [InlineData("")]
    [InlineData("msg.with.dot")]
    [InlineData("msg\r\ninjected")]
    [InlineData("msg\ninjected")]
    [InlineData("msg space")]
    [InlineData("msg/slash")]
    public async Task Reject_Invalid_Message_Or_Endpoint_Ids(string invalidId) {
        using var key = StandardWebhookHmacKey.FromEncodedSecret("k1", WebhookVectors.Secret);
        var request   = new StandardWebhookRequest(new StandardWebhookSigning(new StandardWebhookSigningOptions { EnableV1 = true }));
        var body = "{}"u8.ToArray();
        var keys      = new StandardWebhookKeySet(Guid.NewGuid(), key, []);

        var badMsg = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            request.CreateAsync(WebhookVectors.Address, WebhookVectors.EndpointId, invalidId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, keys, null, CancellationToken.None).AsTask());
        Assert.Equal("invalid-message-id", badMsg.Reason);

        var badEndpoint = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            request.CreateAsync(WebhookVectors.Address, invalidId, WebhookVectors.MessageId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, keys, null, CancellationToken.None).AsTask());
        Assert.Equal("invalid-endpoint-id", badEndpoint.Reason);
    }

    [Fact]
    [Trait("Layer", "Unit")]
    public async Task Reject_Unregistered_Schemes_Bad_Signature_Lengths_Ambiguous_Keys_And_Bad_Uris() {
        using var v1Key = StandardWebhookHmacKey.FromEncodedSecret("k1", WebhookVectors.Secret);
        var body = "{}"u8.ToArray();

        // Over-length ID (129 chars).
        var overLengthId = new string('a', 129);
        var v1Request    = new StandardWebhookRequest(new StandardWebhookSigning(new StandardWebhookSigningOptions { EnableV1 = true }));
        var overErr = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            v1Request.CreateAsync(WebhookVectors.Address, WebhookVectors.EndpointId, overLengthId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), v1Key, []), null).AsTask());
        Assert.Equal("invalid-message-id", overErr.Reason);

        // Unregistered scheme (v1 key with only v2a installed).
        var v2aOnly = new StandardWebhookRequest(new StandardWebhookSigning(new StandardWebhookSigningOptions { EnableV2a = true }));
        var schemeErr = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            v2aOnly.CreateAsync(WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), v1Key, []), null).AsTask());
        Assert.Equal("scheme-not-enabled", schemeErr.Reason);

        // Wrong v2a signature length (63 bytes instead of 64).
        var badLenKey = new Mock<IStandardWebhookV2aKey>(MockBehavior.Strict);
        badLenKey.SetupGet(k => k.Id).Returns("bad-len");
        badLenKey.SetupGet(k => k.PublicKey).Returns(Convert.FromBase64String(WebhookVectors.PublicKey));
        badLenKey.Setup(k => k.SignPureEd25519Async(It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None))
                 .ReturnsAsync((ReadOnlyMemory<byte>)new byte[63]);
        var lenErr = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            v2aOnly.CreateAsync(WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), badLenKey.Object, []), null).AsTask());
        Assert.Equal("invalid-signature-length", lenErr.Reason);

        // Key declaring both v1 and v2a schemes.
        var multiSchemeKey = new DualSchemeKey();
        var bothRequest = new StandardWebhookRequest(new StandardWebhookSigning(new StandardWebhookSigningOptions {
            EnableV1 = true, EnableV2a = true, EnableRotation = true,
        }));
        var dualErr = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            bothRequest.CreateAsync(WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), multiSchemeKey, []), null).AsTask());
        Assert.Equal("ambiguous-key-scheme", dualErr.Reason);

        // Duplicate key IDs are rejected, while rotating beyond four distinct keys succeeds.
        using var dupKey = StandardWebhookHmacKey.FromEncodedSecret("k1", WebhookVectors.SecretTwo);
        var dupErr = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            bothRequest.CreateAsync(WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), v1Key, [dupKey]), null).AsTask());
        Assert.Equal("duplicate-key-id", dupErr.Reason);

        using var k2 = StandardWebhookHmacKey.FromEncodedSecret("k2", WebhookVectors.SecretTwo);
        using var k3 = StandardWebhookHmacKey.FromEncodedSecret("k3", WebhookVectors.Secret);
        using var k4 = StandardWebhookHmacKey.FromEncodedSecret("k4", WebhookVectors.SecretTwo);
        using var k5 = StandardWebhookHmacKey.FromEncodedSecret("k5", WebhookVectors.Secret);
        using var many = await bothRequest.CreateAsync(
            WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When,
            PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), v1Key, [k2, k3, k4, k5]), null);
        Assert.Equal(5, Assert.Single(many.Headers.GetValues("webhook-signature")).Split(' ').Length);

        // Signer failure is masked to safe reason without raw exception message.
        var failingKey = new Mock<IStandardWebhookV2aKey>(MockBehavior.Strict);
        failingKey.SetupGet(k => k.Id).Returns("hsm-fail");
        failingKey.SetupGet(k => k.PublicKey).Returns(Convert.FromBase64String(WebhookVectors.PublicKey));
        failingKey.Setup(k => k.SignPureEd25519Async(It.IsAny<ReadOnlyMemory<byte>>(), CancellationToken.None))
                  .ThrowsAsync(new InvalidOperationException("HSM pin=secret-999 failed"));
        var failErr = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
            v2aOnly.CreateAsync(WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), failingKey.Object, []), null).AsTask());
        Assert.Equal("signing-failed", failErr.Reason);
        Assert.DoesNotContain("secret-999", failErr.Message);

        // Invalid addresses (plain HTTP, userinfo, fragment).
        foreach (var badUri in new[] {
            new Uri("http://partner.example.test/hooks"),
            new Uri("https://user:pass@partner.example.test/hooks"),
            new Uri("https://partner.example.test/hooks#frag"),
        }) {
            var uriErr = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
                v1Request.CreateAsync(badUri, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When, PushConstants.MediaTypes.Json, body, new(Guid.NewGuid(), v1Key, []), null).AsTask());
            Assert.Equal("invalid-address", uriErr.Reason);
        }

        // Secret bounds & whsec_ / whpk_ validation.
        Assert.Throws<ArgumentException>(() => StandardWebhookHmacKey.FromEncodedSecret("bad", "plain_secret"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StandardWebhookHmacKey("short", new byte[23]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StandardWebhookHmacKey("long", new byte[65]));
        Assert.Equal(32, StandardWebhookHmacKey.DecodePublicKey("whpk_" + WebhookVectors.PublicKey).Length);
        Assert.Throws<ArgumentException>(() => StandardWebhookHmacKey.DecodePublicKey("whsec_" + WebhookVectors.PublicKey));
    }

    private sealed class DualSchemeKey : IStandardWebhookV1Key, IStandardWebhookV2aKey
    {
        public string Id => "dual";
        public ReadOnlyMemory<byte> PublicKey => Convert.FromBase64String(WebhookVectors.PublicKey);
        public ValueTask<ReadOnlyMemory<byte>> SignHmacAsync(ReadOnlyMemory<byte> prefix, ReadOnlyMemory<byte> body, CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[32]);
        public ValueTask<ReadOnlyMemory<byte>> SignPureEd25519Async(ReadOnlyMemory<byte> digest, CancellationToken ct = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(new byte[64]);
    }
}
