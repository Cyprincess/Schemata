using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;

namespace Schemata.Flow.Foundation.Commands;

/// <summary>Requests cancellation of one token in an existing process.</summary>
/// <param name="ProcessCanonicalName">Canonical name of the token's process.</param>
/// <param name="TokenCanonicalName">Canonical name of the token to cancel.</param>
[method: JsonConstructor]
public sealed record CancelTokenRequest(
    string ProcessCanonicalName,
    string TokenCanonicalName
) : ICommand<ProcessSnapshot>, IProcessScoped, IRequestPrincipal
{
    /// <summary>Initializes a new <see cref="CancelTokenRequest" /> with caller identity.</summary>
    public CancelTokenRequest(
        string           ProcessCanonicalName,
        string           TokenCanonicalName,
        ClaimsPrincipal? Principal
    ) : this(ProcessCanonicalName, TokenCanonicalName) =>
        this.Principal = Principal;

    /// <summary>Caller associated with the cancellation transition.</summary>
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}
