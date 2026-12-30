using System.Security.Claims;
using System.Text.Json.Serialization;
using Schemata.Flow.Skeleton.Models;
using Schemata.Dispatch;

namespace Schemata.Flow.Foundation.Commands;

/// <summary>Requests termination of an existing process and cancellation of its tokens.</summary>
/// <param name="ProcessCanonicalName">Canonical name of the process to terminate.</param>
[method: JsonConstructor]
public sealed record TerminateProcessRequest(
    string ProcessCanonicalName
) : ICommand<ProcessSnapshot>, IProcessScoped, IRequestPrincipal
{
    /// <summary>Initializes a new <see cref="TerminateProcessRequest" /> with caller identity.</summary>
    public TerminateProcessRequest(
        string           ProcessCanonicalName,
        ClaimsPrincipal? Principal
    ) : this(ProcessCanonicalName) =>
        this.Principal = Principal;

    /// <summary>Caller associated with cancellation transitions.</summary>
    [JsonIgnore]
    public ClaimsPrincipal? Principal { get; set; }
}
