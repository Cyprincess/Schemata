namespace Schemata.Quota.Skeleton;

public static class QuotaConstants
{
    public static class Contracts
    {
        public const string Reserve = "quota.v1.reserve";
        public const string Commit = "quota.v1.commit";
        public const string Release = "quota.v1.release";
        public const string ListLedger = "quota.v1.list-ledger";
    }

    public static class Algorithms
    {
        public const string FixedWindow = "fixed-window";
        public const string SlidingWindow = "sliding-window";
        public const string TokenBucket = "token-bucket";
        public const string Concurrency = "concurrency";
    }

    public static class Jobs
    {
        public const string Expiry = "schemata.quota.expiry";
        public const string ReservationUidVariable = "reservation_uid";
        public const string SweepVariable = "sweep";
    }
}
