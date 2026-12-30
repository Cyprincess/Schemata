using System;

namespace Schemata.Dispatch.RabbitMq;

/// <summary>Classification of a transport-level failure during RabbitMQ unary request dispatch.</summary>
public enum DispatchOutcome
{
    /// <summary>The request was proven not to have reached any worker queue.</summary>
    NotSent,

    /// <summary>
    ///     The request may have been delivered to or executed by a worker, but no trusted reply
    ///     was received. Callers must not assume the remote operation did not occur.
    /// </summary>
    Unknown,
}

/// <summary>Exception thrown when a RabbitMQ unary request fails at the transport boundary.</summary>
public sealed class RequestDispatchException : Exception
{
    /// <summary>Initializes a new <see cref="RequestDispatchException" /> with an explicit <see cref="DispatchOutcome" />.</summary>
    public RequestDispatchException(DispatchOutcome outcome, string message, Exception? innerException = null)
        : base(message, innerException) {
        Outcome = outcome;
    }

    /// <summary>Whether the request was proven unsent (<see cref="DispatchOutcome.NotSent" />) or has an undetermined execution state (<see cref="DispatchOutcome.Unknown" />).</summary>
    public DispatchOutcome Outcome { get; }
}
