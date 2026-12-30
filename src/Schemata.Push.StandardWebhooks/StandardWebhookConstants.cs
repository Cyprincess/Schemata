using Schemata.Push.Foundation.Features;

namespace Schemata.Push.StandardWebhooks;

/// <summary>Protocol identifiers, header names, limits, and feature ordering anchors for Standard Webhooks.</summary>
public static class StandardWebhookConstants
{
    /// <summary>Push provider name for the Standard Webhooks sender.</summary>
    public const string Provider = "standard-webhooks";

    /// <summary>Minimum raw byte length of a symmetric webhook secret.</summary>
    public const int MinSecretBytes = 24;

    /// <summary>Maximum raw byte length of a symmetric webhook secret.</summary>
    public const int MaxSecretBytes = 64;

    /// <summary>Required raw byte length of a <c>v1</c> HMAC-SHA256 signature.</summary>
    public const int V1SignatureBytes = 32;

    /// <summary>Required raw byte length of a <c>v2a</c> pure Ed25519 signature.</summary>
    public const int V2aSignatureBytes = 64;

    /// <summary>Required raw byte length of an Ed25519 public key.</summary>
    public const int V2aPublicKeyBytes = 32;

    /// <summary>Maximum permitted length of protocol message and endpoint identifiers.</summary>
    public const int MaxProtocolIdLength = 128;

    internal const string EndpointLookupFailed = "endpoint-lookup-failed";
    internal const string EndpointVersionMismatch = "endpoint-version-mismatch";
    internal const string TtlElapsed = "ttl-elapsed";
    internal const string VerificationKeyUnsupported = "verification-key-unsupported";

    /// <summary>Standard Webhooks HTTP header names.</summary>
    public static class Headers
    {
        /// <summary>Stable message identifier header.</summary>
        public const string Id = "webhook-id";

        /// <summary>Attempt Unix timestamp (seconds) header.</summary>
        public const string Timestamp = "webhook-timestamp";

        /// <summary>Space-delimited signature list header.</summary>
        public const string Signature = "webhook-signature";

        /// <summary>WEV challenge header.</summary>
        public const string Challenge = "webhook-challenge";

        /// <summary>WEV challenge proof response header.</summary>
        public const string ChallengeResponse = "webhook-challenge-response";
    }

    /// <summary>Supported signature scheme identifiers.</summary>
    public static class Schemes
    {
        /// <summary>HMAC-SHA256 symmetric signature scheme.</summary>
        public const string V1 = "v1";

        /// <summary>SHA-256 plus pure Ed25519 asymmetric signature scheme.</summary>
        public const string V2a = "v2a";
    }

    /// <summary>Encoded key and verification identifier prefixes.</summary>
    public static class Prefixes
    {
        /// <summary>Prefix for Base64-encoded symmetric webhook secrets.</summary>
        public const string Secret = "whsec_";

        /// <summary>Prefix for Base64-encoded Ed25519 public keys.</summary>
        public const string PublicKey = "whpk_";

        /// <summary>Reserved prefix for WEV message identifiers.</summary>
        public const string VerificationId = "wev_";
    }

    /// <summary>Safe fixed diagnostic event IDs for non-fatal operational failures.</summary>
    public static class Events
    {
        /// <summary>Retirement commit failed after a confirmed HTTP 410.</summary>
        public const int RetirementFailed = 5101;

        /// <summary>Pause observer threw after a WEV pause transition committed.</summary>
        public const int PauseObserverFailed = 5103;
    }

    /// <summary>Service-registration <c>Order</c> anchors for Standard Webhooks features.</summary>
    public static class Orders
    {
        /// <summary>Base Standard Webhooks feature order.</summary>
        public const int Base = SchemataPushFeature.DefaultPriority + 500_000;

        /// <summary>Symmetric <c>v1</c> signing feature order.</summary>
        public const int SymmetricSigning = Base + 100;

        /// <summary>Asymmetric <c>v2a</c> signing feature order.</summary>
        public const int AsymmetricSigning = Base + 200;

        /// <summary>Key rotation feature order.</summary>
        public const int Rotation = Base + 300;

        /// <summary>Recommended JSON envelope feature order.</summary>
        public const int RecommendedJson = Base + 400;

        /// <summary>WEV endpoint verification feature order.</summary>
        public const int EndpointVerification = Base + 800;

        /// <summary>Scheduled periodic re-verification feature order.</summary>
        public const int PeriodicVerification = Base + 900;
    }
}
