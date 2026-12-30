namespace Schemata.Scheduling.Skeleton;

/// <summary>Constants used by the Scheduling domain.</summary>
public static class SchedulingConstants
{
    /// <summary>Well-known keys for Scheduling request-handler registrations.</summary>
    public static class Handlers
    {
        /// <summary>The Foundation handler used when no optional wrapper replaces the unkeyed alias.</summary>
        public const string Default = "default";
    }

    /// <summary>Stable Dispatch request contract names contributed by the Scheduling host.</summary>
    public static class Contracts
    {
        /// <summary>One-shot trigger submission contract.</summary>
        public const string Trigger = "schemata.scheduling.trigger.v1";

        /// <summary>Persistent schedule registration/replacement contract.</summary>
        public const string Schedule = "schemata.scheduling.schedule.v1";

        /// <summary>Schedule revocation contract.</summary>
        public const string Unschedule = "schemata.scheduling.unschedule.v1";
    }
}
