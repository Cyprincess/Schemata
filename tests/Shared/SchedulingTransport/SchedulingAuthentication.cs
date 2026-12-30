using System;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Attributes;
using Schemata.Security.Skeleton;

namespace Schemata.Tests.SchedulingTransport;

public sealed class SchedulingAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    internal const string SchemeName = "Scheduling-Test";
    internal const string CallerHeader = "x-scheduling-caller";
    internal const string PermissionClaim = "permission";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() {
        var caller = Request.Headers[CallerHeader].ToString();
        if (caller.Length == 0) {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var identity = new ClaimsIdentity(SchemeName);
        identity.AddClaim(new(ClaimTypes.Name, caller));
        if (caller != "no-permission") {
            identity.AddClaim(new(PermissionClaim, "schemata-job.*"));
            identity.AddClaim(new(PermissionClaim, "schemata-job-execution.*"));
        }

        return Task.FromResult(AuthenticateResult.Success(new(new ClaimsPrincipal(identity), SchemeName)));
    }
}

internal sealed class SchedulingEntitlement<TEntity, TRequest> : IEntitlementProvider<TEntity, TRequest>
    where TEntity : ICanonicalName
{
    public Task<Expression<Func<TEntity, bool>>?> GenerateEntitlementExpressionAsync(
        AccessContext<TRequest> context, ClaimsPrincipal? principal, CancellationToken ct = default) {
        Expression<Func<TEntity, bool>>? filter = principal?.Identity?.Name == "filtered"
            ? entity => entity.Name != null && entity.Name.StartsWith("visible-")
            : null;
        return Task.FromResult(filter);
    }
}

internal static class SchedulingEntitlement<TEntity> where TEntity : ICanonicalName
{
    internal static void Register(IServiceCollection services) {
        services.AddScoped<IEntitlementProvider<TEntity, GetRequest>, SchedulingEntitlement<TEntity, GetRequest>>();
        services.AddScoped<IEntitlementProvider<TEntity, ListRequest>, SchedulingEntitlement<TEntity, ListRequest>>();
        services.AddScoped<IEntitlementProvider<TEntity, DeleteRequest>, SchedulingEntitlement<TEntity, DeleteRequest>>();
        services.AddScoped<IEntitlementProvider<TEntity, RunJobRequest>, SchedulingEntitlement<TEntity, RunJobRequest>>();
        services.AddScoped<IEntitlementProvider<TEntity, CancelOperationRequest>, SchedulingEntitlement<TEntity, CancelOperationRequest>>();
        services.AddScoped<IEntitlementProvider<TEntity, WaitOperationRequest>, SchedulingEntitlement<TEntity, WaitOperationRequest>>();
    }
}

[ScheduledJob(Key)]
public sealed class SecurityProbeJob(IHttpContextAccessor http) : IScheduledJob
{
    public const string Key = "test.scheduling-security";

    public Task ExecuteAsync(JobContext context, AdviceContext parent, CancellationToken ct) {
        context.Execution!.Output = JsonSerializer.Serialize(new {
            value = context.Variables["value"],
            caller = http.HttpContext?.User.Identity?.Name,
        });
        return Task.CompletedTask;
    }
}
