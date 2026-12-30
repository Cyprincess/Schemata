namespace Schemata.Push.WebPush;

/// <summary>Web Push (RFC 8030/8291/8292) addressing constants.</summary>
public static class WebPushConstants
{
    /// <summary>The stable provider name identifying Web Push subscriptions and targets.</summary>
    public const string Provider = "webpush";

    public const string BrowserMetadata = "webpush.browser";
    public const string PublicKey = "p256dh";
    public const string AuthSecret = "auth";
}
