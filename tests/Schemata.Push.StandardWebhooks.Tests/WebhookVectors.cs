using System;

namespace Schemata.Push.StandardWebhooks.Tests;

// Test-only vectors from the Standard Webhooks 1.0.0 specification and WEV extension
// Apache-2.0: https://github.com/standard-webhooks/standard-webhooks/blob/d897a9ffdcbb694d8b7fcfbbe18aba43fe0dbddf/LICENSE. Test keys only.
internal static class WebhookVectors
{
    public const string Secret     = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    public const string SecretTwo  = "whsec_9a8b7c6d5e4f3a2b1c0d9e8f7a6b5c4d";
    public const string EndpointId = "ep_2fVZdC8Kx9TR4ZoCqHWt3NnLgRb";
    public const string PublicKey  = "uWKK13PfwqyOgrqT0OrWKcS2uVD7e89+oUKnkoPjx7w=";
    public const string MessageId  = "msg_2KWPBgLlAfxdpx2AI54pPJ85f4W";
    public const string Digest     = "YXCi5iN+rjB+iEb6bvg1XbWbVBL+r2S+as3k3n1Ih/A=";
    public const string V2a        = "kG9XaxZjAEpKB8KeQQb5G1Xp73YH5Rf5gxoWe7cg1kYMiyspdtZXe9w+dAwKeOurAwxfqmlOG/QR4m9s37DzAg==";

    public static Uri Address { get; } = new("https://partner.example.test/hooks");

    public static DateTimeOffset When { get; } = DateTimeOffset.FromUnixTimeSeconds(1674087231);

    public static byte[] Body() =>
        """{"type":"contact.created","timestamp":"2022-11-03T20:26:10.344522Z","data":{"id":"1f81eb52-5198-4599-803e-771906343485"}}"""u8.ToArray();
}
