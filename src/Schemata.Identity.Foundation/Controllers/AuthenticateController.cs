using System.Collections.Generic;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.BearerToken;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Schemata.Dispatch;
using Schemata.Identity.Skeleton.Entities;

namespace Schemata.Identity.Foundation.Controllers;

/// <summary>Exposes identity authentication and account-management endpoints.</summary>
/// <typeparam name="TUser">User entity type handled by the controller.</typeparam>
[ApiController]
[Route("~/Authenticate")]
public sealed partial class AuthenticateController<TUser>(
    IRequestDispatcher                        dispatcher,
    IOptionsMonitor<BearerTokenOptions>       bearer,
    IOptions<SchemataIdentityOptions>         identity,
    IEnumerable<Skeleton.IHostSignInObserver> observers,
    IAuthenticationSchemeProvider?            schemes = null
) : ControllerBase
    where TUser : SchemataUser, new();
