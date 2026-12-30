namespace Schemata.Report.Skeleton;

/// <summary>Report domain constants.</summary>
public static class ReportConstants
{
    public static class Contracts
    {
        public const string Run = "resource.v1.reports.method.run";
        public const string Generate = "resource.v1.reports.method.generate";
    }

    /// <summary>Well-known request-handler registration keys.</summary>
    public static class Handlers
    {
        /// <summary>The Foundation handler used when no optional wrapper replaces the unkeyed alias.</summary>
        public const string Default = "default";
    }

    /// <summary>Well-known reason codes emitted by report contracts.</summary>
    public static class Reasons
    {
        /// <summary>The supplied operation has not reached a terminal state.</summary>
        public const string OperationNotComplete = "OPERATION_NOT_COMPLETE";

        /// <summary>The supplied operation completed with an error status.</summary>
        public const string OperationFailed = "OPERATION_FAILED";

        /// <summary>The completed operation omitted or contained an invalid report output payload.</summary>
        public const string InvalidOperationOutput = "INVALID_OPERATION_OUTPUT";
    }
}
