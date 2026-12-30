using System;

namespace Schemata.Event.Skeleton;

/// <summary>Terminal outcome category reported for one event consumption attempt.</summary>
public enum EventConsumptionStatus
{
    /// <summary>One or more eligible handlers processed the event without error.</summary>
    Processed,

    /// <summary>No eligible handler or consumer scope claimed the event.</summary>
    Ignored,

    /// <summary>A consumption advisor short-circuited delivery with <c>AdviseResult.Handle</c>.</summary>
    Handled,

    /// <summary>The delivery was rejected before handler execution (contract, payload, or advisor block).</summary>
    Rejected,

    /// <summary>Matching, advisor, handler, or observation execution threw an exception.</summary>
    Failed,
}

/// <summary>Immutable outcome of consuming one event within a named consumption scope.</summary>
/// <param name="Status">The terminal consumption status.</param>
/// <param name="Group">The local scope name or broker queue name that consumed the event.</param>
/// <param name="Error">The failure or rejection exception, when present.</param>
public sealed record EventConsumption(EventConsumptionStatus Status, string Group, Exception? Error = null);
