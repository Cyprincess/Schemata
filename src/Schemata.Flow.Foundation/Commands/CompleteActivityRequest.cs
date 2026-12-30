using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;

namespace Schemata.Flow.Foundation.Commands;

/// <summary>Requests completion of an activity token in an existing process.</summary>
/// <param name="ProcessCanonicalName">Canonical name of the process to advance.</param>
/// <param name="Token">Canonical token name, or <see langword="null" /> when the engine must select it.</param>
[method: JsonConstructor]
public sealed record CompleteActivityRequest(
    string  ProcessCanonicalName,
    string? Token
) : ICommand<ProcessSnapshot>, IProcessScoped, IRequestPrincipal
{
    /// <summary>Initializes a new <see cref="CompleteActivityRequest" /> with caller identity.</summary>
    public CompleteActivityRequest(
        string           ProcessCanonicalName,
        string?          Token,
        ClaimsPrincipal? Principal
    ) : this(ProcessCanonicalName, Token) =>
        this.Principal = Principal;

    /// <summary>Caller associated with the transition.</summary>
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}
