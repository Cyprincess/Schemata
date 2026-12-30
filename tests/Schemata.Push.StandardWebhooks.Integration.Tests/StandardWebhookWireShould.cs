using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Push.Skeleton;
using Schemata.Push.StandardWebhooks.Tests;
using Xunit;

namespace Schemata.Push.StandardWebhooks.Integration.Tests;

public sealed partial class StandardWebhookWireShould
{
    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Feature_Registration_Requires_UseRotation_Before_Accepting_Overlap_Keys() {
        var body = "{}"u8.ToArray();
        using var k1 = StandardWebhookHmacKey.FromEncodedSecret("k1", WebhookVectors.Secret);
        using var k2 = StandardWebhookHmacKey.FromEncodedSecret("k2", WebhookVectors.SecretTwo);

        // Host without UseRotation(): single key succeeds, overlap rejects instead of silently downgrading.
        var noRotBuilder = WebApplication.CreateBuilder();
        noRotBuilder.UseSchemata(schema => {
            schema.UsePush()
                  .AddStandardWebhooks()
                  .UseSymmetricSigning();
        });
        await using (var app = noRotBuilder.Build())
        using (var scope = app.Services.CreateScope()) {
            var req = scope.ServiceProvider.GetRequiredService<StandardWebhookRequest>();
            using var single = await req.CreateAsync(
                WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When,
                PushConstants.MediaTypes.Json, body, new StandardWebhookKeySet(Guid.NewGuid(), k1, []), null);
            Assert.StartsWith("v1,", Assert.Single(single.Headers.GetValues("webhook-signature")));

            var err = await Assert.ThrowsAsync<StandardWebhookProtocolException>(() =>
                req.CreateAsync(
                    WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When,
                    PushConstants.MediaTypes.Json, body, new StandardWebhookKeySet(Guid.NewGuid(), k1, [k2]), null).AsTask());
            Assert.Equal("rotation-not-enabled", err.Reason);
        }

        // Host with UseRotation(): emits both signatures in order.
        var rotBuilder = WebApplication.CreateBuilder();
        rotBuilder.UseSchemata(schema => {
            schema.UsePush()
                  .AddStandardWebhooks()
                  .UseSymmetricSigning()
                  .UseRotation();
        });
        await using (var app = rotBuilder.Build())
        using (var scope = app.Services.CreateScope()) {
            var req = scope.ServiceProvider.GetRequiredService<StandardWebhookRequest>();
            using var dual = await req.CreateAsync(
                WebhookVectors.Address, WebhookVectors.EndpointId, WebhookVectors.MessageId, WebhookVectors.When,
                PushConstants.MediaTypes.Json, body, new StandardWebhookKeySet(Guid.NewGuid(), k1, [k2]), null);
            var parts = Assert.Single(dual.Headers.GetValues("webhook-signature")).Split(' ');
            Assert.Equal(2, parts.Length);
            Assert.All(parts, p => Assert.StartsWith("v1,", p));
        }
    }

}
