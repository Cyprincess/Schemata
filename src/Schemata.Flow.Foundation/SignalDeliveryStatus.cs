namespace Schemata.Flow.Foundation;

/// <summary>Outcome of delivering a trigger to one process.</summary>
public enum SignalDeliveryStatus
{
    /// <summary>The signal reached a target and the resulting snapshot was committed.</summary>
    Delivered,

    /// <summary>No live token matched the requested catch by the time delivery ran.</summary>
    NoLongerWaiting,

    /// <summary>Delivery threw; <see cref="SignalDeliveryResult.Error" /> carries the exception.</summary>
    Failed,

    /// <summary>Delivery was cancelled before it completed.</summary>
    Canceled,

    /// <summary>A live catch matched, but its transition conditions did not accept the payload.</summary>
    ConditionNotMet,
}