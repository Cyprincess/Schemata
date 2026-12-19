namespace Schemata.Abstractions.Resource;

/// <summary>
///     Carries a unique client-supplied request identifier for idempotency, per
///     <seealso href="https://google.aip.dev/155">AIP-155: Request identification</seealso>.
///     Implement on mutating request messages (standard and custom methods), never on the
///     resource itself. The wire property is <c>request_id</c> on both HTTP and gRPC.
/// </summary>
public interface IRequestIdentification
{
    /// <summary>
    ///     The unique, client-assigned request ID for deduplication, up to 36 printable ASCII
    ///     characters. A hyphenated UUID is compared by its value; other IDs are case-sensitive.
    ///     An omitted or empty ID skips deduplication. Replays in the same cache scope within
    ///     the configured retention window return the previous successful response or fail
    ///     validation if the request payload has changed.
    /// </summary>
    string? RequestId { get; set; }
}
