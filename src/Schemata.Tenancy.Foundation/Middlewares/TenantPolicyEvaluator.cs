using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Tenancy.Foundation.Middlewares;

/// <summary>
///     Binds the tenant-resolved principal after authentication and runs authorization inside the
///     request's tenant scope.
/// </summary>
internal sealed class TenantPolicyEvaluator(IPolicyEvaluator inner) : IPolicyEvaluator
{
    internal const string ServiceKey = "Schemata.Tenancy.PolicyEvaluator";

    public async Task<AuthenticateResult> AuthenticateAsync(AuthorizationPolicy policy, HttpContext context) {
        var result = await inner.AuthenticateAsync(policy, context);
        if (context.Features.Get<ITenantRequestBinding>() is { } binding) await binding.BindPrincipalAsync(context);
        return result;
    }

    public async Task<PolicyAuthorizationResult> AuthorizeAsync(AuthorizationPolicy policy, AuthenticateResult authenticationResult,
        HttpContext context, object? resource) {
        var evaluator = context.RequestServices.GetRequiredKeyedService<IPolicyEvaluator>(ServiceKey);
        return await evaluator.AuthorizeAsync(policy, authenticationResult, context, resource);
    }
}

internal interface ITenantRequestBinding
{
    TenantIdentity Identity { get; }
    IServiceProvider Original { get; }
    Task BindPrincipalAsync(HttpContext http);
}
