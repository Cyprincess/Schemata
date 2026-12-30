using System;

namespace Schemata.Dispatch;

/// <summary>
///     Domain-owned failure codec projecting safe public exceptions across remote dispatch
///     boundaries and reconstructing the caller-side exception without leaking worker internals.
/// </summary>
public interface IRequestFailureCodec
{
    /// <summary>
    ///     Projects <paramref name="error" /> into a safe <see cref="RequestFailure" />, or returns
    ///     <see langword="null" /> when this codec does not own the exception type.
    /// </summary>
    RequestFailure? Encode(Exception error);

    /// <summary>
    ///     Reconstructs an exception from <paramref name="failure" />, or returns
    ///     <see langword="null" /> when this codec does not recognize the failure kind.
    /// </summary>
    Exception? Decode(RequestFailure failure);
}
