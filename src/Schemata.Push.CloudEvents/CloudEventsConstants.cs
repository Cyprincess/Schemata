using Schemata.Push.Foundation.Features;

namespace Schemata.Push.CloudEvents;

/// <summary>Identifiers for the CloudEvents provider and its wire bindings.</summary>
public static class CloudEventsConstants
{
    /// <summary>CloudEvents provider selected by Push notifications.</summary>
    public const string Provider = "cloudevents";

    /// <summary>CloudEvents wire specification version.</summary>
    public const string SpecVersion = "1.0";

    public const string Expired = "cloudevents.expired";
    public const string EndpointUnavailable = "cloudevents.endpoint_unavailable";
    public const string DestinationTypeMismatch = "cloudevents.destination_type_mismatch";

    public const string RegistrationBinding = "cloudevents.binding";
    public const string RegistrationMode = "cloudevents.mode";
    public const string RegistrationConnection = "cloudevents.connection";
    public const string RegistrationExtensions = "cloudevents.extensions";

    public static class WireMediaTypes
    {
        public const string Json = "application/cloudevents+json";
    }

    public static class Bindings
    {
        public const string Http = "http";
        public const string HttpWebHooks = "http-webhooks";
        public const string Nats = "nats";
    }

    public static class Orders
    {
        public const int Base = SchemataPushFeature.DefaultPriority + 600_000;
        public const int Http = Base + 600;
        public const int HttpWebHooks = Base + 700;
        public const int Nats = Base + 1_100;
    }
}
