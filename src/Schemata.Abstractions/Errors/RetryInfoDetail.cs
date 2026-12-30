using System;
using Schemata.Abstractions.Json;

namespace Schemata.Abstractions.Errors;

/// <summary>
///     Error detail describing how long the caller should wait before retrying the
///     request, per <seealso href="https://google.aip.dev/193">AIP-193: Errors</seealso>.
/// </summary>
/// <remarks>
///     HTTP structured errors use the JSON <see cref="TimeSpan" /> representation and
///     send whole seconds in <c>Retry-After</c>; gRPC uses a protobuf <c>Duration</c>.
/// </remarks>
[Polymorphic(typeof(IErrorDetail), Name = "type.googleapis.com/google.rpc.RetryInfo")]
public class RetryInfoDetail : IErrorDetail
{
    /// <summary>
    ///     Recommended interval to wait before retrying. <see langword="null" /> leaves
    ///     retry timing unspecified.
    /// </summary>
    public virtual TimeSpan? RetryDelay { get; set; }

    /// <summary>Reports whether a delay fits the nonnegative protobuf Duration range.</summary>
    /// <param name="delay">The candidate delay.</param>
    /// <returns>Whether retry guidance can be included in a structured error.</returns>
    public static bool IsRepresentable(TimeSpan? delay) =>
        delay is { Ticks: >= 0 and <= 315_576_000_000L * TimeSpan.TicksPerSecond };
}
