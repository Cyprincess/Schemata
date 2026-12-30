namespace Schemata.Push.Skeleton;

/// <summary>Push domain constants.</summary>
public static class PushConstants
{
    public static class Contracts
    {
        public const string Send = "push.v1.send";
        public const string SendControl = "push.v1.control.send";
        public const string CreateControl = "push.v1.control.create";
        public const string ListControl = "push.v1.control.list";
        public const string DeleteControl = "push.v1.control.delete";
        public const string ChangeMembership = "push.v1.subscriptions.change-membership";
        public const string ChangeSubscriptionControl = "push.v1.control.change-subscription";
        public const string AddSubscription = "push.v1.subscriptions.add";
        public const string ChangeSubscription = "push.v1.subscriptions.change";
        public const string RemoveSubscription = "push.v1.subscriptions.remove";
        public const string ListSubscriptions = "push.v1.subscriptions.list";
        public const string ExistsSubscription = "push.v1.subscriptions.exists";
    }

    /// <summary>
    ///     Stable warning event ID emitted when a queued or scheduled notification falls back to
    ///     immediate delivery because no <c>IScheduler</c> is installed.
    /// </summary>
    public const int SchedulerUnavailable = 5001;

    /// <summary>Data protection purpose for subscription list continuations.</summary>
    public const string SubscriptionPageTokenPurpose = "Schemata.Push.Foundation.SubscriptionPageToken";

    public const string BindingProtectionPurpose = "Schemata.Push.Binding.v1";
    public const string StateProtectionPurpose = "Schemata.Push.State.v1";
    public const string RequestProtectionPurpose = "Schemata.Push.Request.v1";

    /// <summary>Named <c>HttpClient</c> registered in DI for outbound Push HTTP transports.</summary>
    public const string HttpClientName = "Schemata.Push";

    /// <summary>Reason returned when the frozen delivery deadline has elapsed.</summary>
    public const string TtlElapsed = "ttl_elapsed";

    /// <summary>Reason returned when the current endpoint binding could not be checked.</summary>
    public const string TargetCheckFailed = "target_check_failed";

    /// <summary>Reason returned when a delivery advisor vetoes a send.</summary>
    public const string PolicyDenied = "policy_denied";

    public const string SubscriptionPaused = "subscription_paused";

    /// <summary>Reason returned when a delivery advisor takes over a send.</summary>
    public const string PolicyHandled = "policy_handled";

    /// <summary>Reason returned when the delivery advice chain fails.</summary>
    public const string PolicyFailed = "policy_failed";

    /// <summary>Default handler key used when no explicit key is registered.</summary>
    public static class Handlers
    {
        /// <summary>The default handler key.</summary>
        public const string Default = "default";
    }

    /// <summary>Built-in inline push content contract names.</summary>
    public static class Content
    {
        /// <summary>Raw binary payload contract (<c>application/octet-stream</c>).</summary>
        public const string Bytes = "push.bytes.v1";

        /// <summary>UTF-8 plain text payload contract (<c>text/plain; charset=utf-8</c>).</summary>
        public const string Text = "push.text.v1";

        /// <summary>UTF-8 raw JSON payload contract (<c>application/json</c>).</summary>
        public const string Json = "push.json.v1";
    }

    /// <summary>Built-in inline push media types.</summary>
    public static class MediaTypes
    {
        /// <summary>Media type for <see cref="Content.Bytes" />.</summary>
        public const string OctetStream = "application/octet-stream";

        /// <summary>Media type for <see cref="Content.Text" />.</summary>
        public const string PlainText = "text/plain; charset=utf-8";

        /// <summary>Media type for <see cref="Content.Json" />.</summary>
        public const string Json = "application/json";
    }

    /// <summary>HTTP paths owned by the Push management surface.</summary>
    public static class Routes
    {
        /// <summary>The Push management controller base path.</summary>
        public const string Base = "/v1/push";

        /// <summary>The subscription collection segment.</summary>
        public const string Subscriptions = "subscriptions";

        /// <summary>The subscription collection path.</summary>
        public const string SubscriptionsPath = Base + "/" + Subscriptions;
    }
}
