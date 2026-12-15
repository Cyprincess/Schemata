using System.Security.Claims;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Models;

namespace Schemata.Authorization.Skeleton.Contexts;

/// <summary>
///     Data carrier for the authorization endpoint pipeline.
///     Populated by the authorize handler and consumed by <see cref="Advisors.IAuthorizeAdvisor{TApplication}" />.
/// </summary>
public sealed class AuthorizeContext<TApplication>
    where TApplication : SchemataApplication
{
    /// <summary>Parsed authorization request parameters.</summary>
    public AuthorizeRequest? Request { get; set; }

    public string? DpopProof { get; set; }
    public AuthorizationResult? Result { get; set; }
    public string? ResolvedRequestUri { get; set; }
    public string? ResolvedParRequestUri { get; set; }
    public string? ResolvedRequestObject { get; set; }

    /// <summary>Resolved client application.</summary>
    public TApplication? Application { get; set; }

    /// <summary>Authenticated resource owner principal after successful authentication.</summary>
    public ClaimsPrincipal? Principal { get; set; }

    /// <summary>
    ///     The validated effective response mode, set once by the client/redirect advisor after
    ///     PAR/JAR normalization and redirect validation. A non-null value also marks the point
    ///     after which failures may use <see cref="Request" />'s validated redirect and state.
    /// </summary>
    public string? ResponseMode { get; set; }

    /// <summary>Current consent decision for this authorization request.</summary>
    public ConsentDecision ConsentDecision { get; set; }

    /// <summary>Whether the user must re-authenticate, e.g. due to an expired <c>max_age</c>.</summary>
    public bool RequireReauthentication { get; set; }

    /// <summary>OpenID Connect session management <c>session_state</c> value computed for this request.</summary>
    public string? SessionState { get; set; }
}

