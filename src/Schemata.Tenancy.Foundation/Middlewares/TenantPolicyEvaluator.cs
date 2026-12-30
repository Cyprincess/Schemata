using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Schemata.Tenancy.Skeleton.Tenancy;

namespace Schemata.Tenancy.Foundation.Middlewares;

/// <summary>
///     Binds the tenant-resolved principal after authentication and runs authorization inside the
///     request's tenant scope.
/// </summary>
internal sealed class TenantPolicyEvaluator : IPolicyEvaluator
{
    private const string ServiceKey = "Schemata.Tenancy.PolicyEvaluator";

    internal static void Install(IServiceCollection services) {
        var serviceType = typeof(IPolicyEvaluator);
        for (var i = services.Count - 1; i >= 0; i--) {
            var descriptor = services[i];
            if (descriptor.ServiceType != serviceType || descriptor.IsKeyedService) continue;
            if (descriptor.ImplementationType == typeof(TenantPolicyEvaluator)) return;

            // Retain the host's effective evaluator and lifetime as the fallback for tenant scopes.
            var keyed = descriptor switch {
                { ImplementationType: { } implementation } => new ServiceDescriptor(serviceType, ServiceKey, implementation, descriptor.Lifetime),
                { ImplementationFactory: { } factory }     => new ServiceDescriptor(serviceType, ServiceKey, (sp, _) => factory(sp), descriptor.Lifetime),
                { ImplementationInstance: { } instance }   => ServiceDescriptor.KeyedSingleton(serviceType, ServiceKey, instance),
                _                                          => throw new InvalidOperationException("Unsupported IPolicyEvaluator service descriptor."),
            };
            services[i] = ServiceDescriptor.Singleton<IPolicyEvaluator, TenantPolicyEvaluator>();
            services.TryAdd(keyed);
            return;
        }

        // A later AddAuthorization keeps the unkeyed adapter. Create its native evaluator
        // only when a policy runs, so Tenancy-only hosts need no authorization dependencies.
        services.AddSingleton<IPolicyEvaluator, TenantPolicyEvaluator>();
        services.TryAddKeyedTransient<IPolicyEvaluator>(ServiceKey,
            static (sp, _) => new PolicyEvaluator(sp.GetRequiredService<IAuthorizationService>()));
    }

    public async Task<AuthenticateResult> AuthenticateAsync(AuthorizationPolicy policy, HttpContext context) {
        var evaluator = context.RequestServices.GetRequiredKeyedService<IPolicyEvaluator>(ServiceKey);
        var result = await evaluator.AuthenticateAsync(policy, context);
        if (context.Features.Get<ITenantRequestBinding>() is { } binding) await binding.BindPrincipalAsync(context);
        return result;
    }

    public Task<PolicyAuthorizationResult> AuthorizeAsync(AuthorizationPolicy policy, AuthenticateResult authenticationResult,
        HttpContext context, object? resource) {
        var evaluator = context.RequestServices.GetRequiredKeyedService<IPolicyEvaluator>(ServiceKey);
        return evaluator.AuthorizeAsync(policy, authenticationResult, context, resource);
    }
}

internal interface ITenantRequestBinding
{
    TenantIdentity Identity { get; }
    IServiceProvider Original { get; }
    Task BindPrincipalAsync(HttpContext http);
}
