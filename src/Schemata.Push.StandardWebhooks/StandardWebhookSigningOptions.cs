namespace Schemata.Push.StandardWebhooks;

/// <summary>Configures active Standard Webhooks signing schemes and overlap-key rotation.</summary>
public sealed class StandardWebhookSigningOptions
{
    /// <summary>Enables symmetric <c>v1</c> HMAC-SHA256 signing.</summary>
    public bool EnableV1 { get; set; }

    /// <summary>Enables asymmetric <c>v2a</c> pure Ed25519 signing.</summary>
    public bool EnableV2a { get; set; }

    /// <summary>Enables non-empty overlap keys during key rotation.</summary>
    public bool EnableRotation { get; set; }
}
