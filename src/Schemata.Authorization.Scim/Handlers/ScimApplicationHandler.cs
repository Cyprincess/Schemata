using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Advice;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Scim.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Entity.Repository;
using Schemata.Scim;
using Schemata.Scim.Entities;
using Schemata.Scim.Models;
using Schemata.Scim.Services;

namespace Schemata.Authorization.Scim.Handlers;

/// <summary>Provisions OAuth applications through the shared registration manager and metadata mapper.</summary>
public sealed class ScimApplicationHandler<TApp>(
    IApplicationManager<TApp> applications,
    IRepository<TApp> repository,
    IApplicationSecurityMetadataStore security,
    IOptions<SchemataAuthorizationOptions> options,
    IHttpClientFactory http,
    IScimBindingStore bindings,
    IScimProvisioningDomainProvider domains,
    IServiceProvider services,
    IOptions<ScimServiceProviderOptions> scimOptions,
    IOptions<JsonSerializerOptions> jsonOptions,
    IScimApplicationPermissionAuthorizer? permissionAuthorizer = null,
    ScimAuthorizationPolicy? authorization = null
) : IScimResourceHandler
    where TApp : SchemataApplication, new()
{
    public ScimResourceType ResourceType => ScimApplicationSchema.ResourceType;

    public IReadOnlyList<ScimSchema> Schemas => [ScimApplicationSchema.Application, ScimApplicationSchema.Authorization];

    public async Task<ScimResource?> GetAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        var application = await FindEntityAsync(id, ct);
        if (application is null) {
            return null;
        }
        var domain = await domains.GetDomainAsync(principal, ct);
        var entityBindings = await bindings.ListByEntityUidAsync(ResourceType.Name, application.Uid, ct);
        if (!TryResolveDomainBinding(entityBindings, domain, out var binding)) {
            return null;
        }
        return await MapResultAsync(application, binding?.ExternalId, ct);
    }

    public Task<ScimSearchResult> SearchAsync(ScimSearchRequest request, ClaimsPrincipal principal, CancellationToken ct) {
        return GuardAsync(() => SearchCoreAsync(request, principal, ct));
    }

    public Task<ScimResource> CreateAsync(JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
        return GuardAsync(() => CreateCoreAsync(body, principal, ct));
    }

    public Task<ScimResource?> ReplaceAsync(string id, JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
        return GuardAsync(() => ReplaceCoreAsync(id, body, principal, ct));
    }

    public Task<ScimResource?> PatchAsync(string id, ScimPatchDocument patch, ClaimsPrincipal principal, CancellationToken ct) {
        return GuardAsync(() => PatchCoreAsync(id, patch, principal, ct));
    }

    public Task<bool> DeleteAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        return GuardAsync(() => DeleteCoreAsync(id, principal, ct));
    }

    private async Task<ScimSearchResult> SearchCoreAsync(
        ScimSearchRequest request,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var domain = await domains.GetDomainAsync(principal, ct);
        var clientIds = new List<string>();
        var externalIds = new List<string>();
        ScimFilterPushdown.CollectEqualities(request.FilterExpression, "clientId", clientIds);
        ScimFilterPushdown.CollectEqualities(request.FilterExpression, "externalId", externalIds);

        Guid? targetUid = null;
        if (externalIds.Count > 0) {
            var distinct = externalIds.Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count > 1) {
                return ScimFilterPushdown.EmptyResult(request);
            }

            var bound = await bindings.FindByExternalIdAsync(ResourceType.Name, domain, distinct[0], ct);
            if (bound is null) {
                return ScimFilterPushdown.EmptyResult(request);
            }

            targetUid = bound.EntityUid;
        }

        var entities = await repository.ListAsync(query => {
            if (targetUid is { } uid) {
                query = query.Where(application => application.Uid == uid);
            }

            foreach (var clientId in clientIds) {
                var lower = clientId.ToLowerInvariant();
                query = query.Where(application => application.ClientId != null && application.ClientId.ToLower() == lower);
            }

            return query.OrderBy(application => application.Uid);
        }, ct).ToListAsync(ct);
        if (entities.Count == 0) {
            return ScimFilterPushdown.EmptyResult(request);
        }

        var entityBindings = await bindings.ListByEntityUidsAsync(ResourceType.Name, entities.Select(application => application.Uid).ToArray(), ct);
        var bindingsByUid = entityBindings.ToLookup(binding => binding.EntityUid);
        var matches = new List<ScimResource>(entities.Count);
        foreach (var application in entities) {
            if (!TryResolveDomainBinding(bindingsByUid[application.Uid], domain, out var binding)) {
                continue;
            }

            var resource = await MapResultAsync(application, binding?.ExternalId, ct);
            if (request.FilterExpression is not null) {
                var json = ScimProjection.Apply(resource, Schemas, null, null);
                if (!ScimFilterEvaluator.Matches(request.FilterExpression, json)) {
                    continue;
                }
            }
            matches.Add(resource);
        }

        return new() {
            TotalResults = matches.Count,
            StartIndex = request.StartIndex,
            Resources = matches.Skip(request.StartIndex - 1).Take(request.Count).ToList(),
        };
    }

    private async Task<ScimResource> CreateCoreAsync(JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
        var input = ScimApplicationMapper.Read(body, jsonOptions.Value);
        var domain = await domains.GetDomainAsync(principal, ct);
        await AuthorizePermissionsAsync(principal, input, null, ct);

        var application = await RegistrationMetadataMapper.ToApplicationAsync<TApp>(input.Metadata, options, http, ct);
        if (await Advisor.For<IRegistrationRequestAdvisor<TApp>>()
                .RunAsync(new AdviceContext(services), input.Metadata, application, ct) != AdviseResult.Continue) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The Application registration metadata is invalid.");
        }
        if (input.PermissionsSpecified) {
            application.Permissions = input.Permissions;
        }

        await using var transaction = applications.BeginProvisioning();
        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, null, transaction, ct);
        var created = await applications.CreateAsync(application, transaction, ct)
            ?? throw new InvalidOperationException("The application was not staged.");
        await security.ReplaceAsync(created, input.Metadata, transaction, ct);
        await bindings.SyncAsync(ResourceType.Name, created.Uid, domain, input.ExternalId, null, transaction, ct);
        await transaction.CommitAsync(ct);
        return await MapResultAsync(created, input.ExternalId, ct);
    }

    private async Task<ScimResource?> ReplaceCoreAsync(
        string id,
        JsonObject body,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var application = await FindEntityAsync(id, ct);
        if (application is null) {
            return null;
        }
        var input = ScimApplicationMapper.Read(body, jsonOptions.Value);
        var domain = await domains.GetDomainAsync(principal, ct);
        await WritableBindingAsync(application, domain, null, ct);
        return await UpdateAsync(application, input, domain, principal, ct);
    }

    private async Task<ScimResource?> PatchCoreAsync(
        string id,
        ScimPatchDocument patch,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var application = await FindEntityAsync(id, ct);
        if (application is null) {
            return null;
        }
        var domain = await domains.GetDomainAsync(principal, ct);
        var binding = await WritableBindingAsync(application, domain, null, ct);
        var current = await MapResultAsync(application, binding?.ExternalId, ct);
        var json = ScimProjection.Apply(current, Schemas, null, null);
        var patched = ScimPatchProcessor.Apply(
            json,
            patch,
            Schemas,
            scimOptions.Value.MaxPatchOperations,
            scimOptions.Value.MaxFilterLength,
            scimOptions.Value.MaxFilterDepth,
            scimOptions.Value.MaxFilterNodes);
        var input = ScimApplicationMapper.Read(patched, jsonOptions.Value);
        return await UpdateAsync(application, input, domain, principal, ct);
    }

    private async Task<ScimResource> UpdateAsync(
        TApp application,
        ScimApplicationInput input,
        string domain,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        await AuthorizePermissionsAsync(principal, input, application.Permissions, ct);
        await RegistrationMetadataMapper.ApplyAsync(application, input.Metadata, options, http, ct);
        if (await Advisor.For<IRegistrationRequestAdvisor<TApp>>()
                .RunAsync(new AdviceContext(services), input.Metadata, application, ct) != AdviseResult.Continue) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The Application registration metadata is invalid.");
        }
        if (input.PermissionsSpecified) {
            application.Permissions = input.Permissions;
        }

        await using var transaction = applications.BeginProvisioning();
        var binding = await WritableBindingAsync(application, domain, transaction, ct);
        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, application.Uid, transaction, ct);
        await applications.UpdateAsync(application, transaction, ct);
        await security.ReplaceAsync(application, input.Metadata, transaction, ct);
        await bindings.SyncAsync(ResourceType.Name, application.Uid, domain, input.ExternalId, binding, transaction, ct);
        await transaction.CommitAsync(ct);
        return await MapResultAsync(application, input.ExternalId, ct);
    }

    private async Task<bool> DeleteCoreAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        var application = await FindEntityAsync(id, ct);
        if (application is null) {
            return false;
        }
        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = applications.BeginProvisioning();
        var binding = await WritableBindingAsync(application, domain, transaction, ct);
        await applications.DeleteAsync(application, transaction, ct);
        if (binding is not null) {
            await bindings.RemoveAsync(binding, transaction, ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    private Task<TApp?> FindEntityAsync(string id, CancellationToken ct) {
        if (!Guid.TryParse(id, out var uid)) {
            return Task.FromResult<TApp?>(null);
        }
        return repository.SingleOrDefaultAsync(query => query.Where(application => application.Uid == uid), ct).AsTask();
    }

    private async Task<ScimProvisioningBinding?> WritableBindingAsync(
        TApp application,
        string domain,
        IUnitOfWork? transaction,
        CancellationToken ct
    ) {
        var entityBindings = transaction is null
            ? await bindings.ListByEntityUidAsync(ResourceType.Name, application.Uid, ct)
            : await bindings.ListByEntityUidAsync(ResourceType.Name, application.Uid, transaction, ct);
        if (entityBindings.Any(binding => !string.Equals(binding.ProvisioningDomain, domain, StringComparison.Ordinal))) {
            throw new ScimProtocolException(403, null, "The application is provisioned in another domain.");
        }
        return entityBindings.SingleOrDefault(binding => string.Equals(binding.ProvisioningDomain, domain, StringComparison.Ordinal));
    }

    private static bool TryResolveDomainBinding(
        IEnumerable<ScimProvisioningBinding> entityBindings,
        string domain,
        out ScimProvisioningBinding? match
    ) {
        match = null;
        var hasOther = false;
        foreach (var binding in entityBindings) {
            if (string.Equals(binding.ProvisioningDomain, domain, StringComparison.Ordinal)) {
                match = binding;
                return true;
            }

            hasOther = true;
        }

        return !hasOther;
    }

    private async Task AuthorizePermissionsAsync(
        ClaimsPrincipal principal,
        ScimApplicationInput input,
        IEnumerable<string>? current,
        CancellationToken ct
    ) {
        if (authorization is null) {
            return;
        }

        if (!input.PermissionsSpecified
            || current is null == input.Permissions is null
            && (current ?? []).SequenceEqual(input.Permissions ?? [])) {
            return;
        }
        if (permissionAuthorizer is null || !await permissionAuthorizer.AuthorizeAsync(principal, ct)) {
            throw new ScimProtocolException(403, null, "The Application permissions change is not permitted.");
        }
    }



    private async Task<ScimApplicationResource> MapResultAsync(TApp application, string? externalId, CancellationToken ct) {
        var registration = await RegistrationMetadataMapper.ToResponse(application, security, ct);
        if (await Advisor.For<IRegistrationResponseAdvisor<TApp>>()
                .RunAsync(new AdviceContext(services), application, registration, ct) != AdviseResult.Continue) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The Application registration metadata is invalid.");
        }
        return ScimApplicationMapper.Map(application, registration, externalId, application.Permissions?.ToArray(), jsonOptions.Value);
    }


    private static async Task<T> GuardAsync<T>(Func<Task<T>> operation) {
        try {
            return await operation();
        } catch (OAuthException error) {
            throw new ScimProtocolException(error.Code, ScimConstants.InvalidValue, "The Application registration metadata is invalid.");
        } catch (Exception error) when (error is AlreadyExistsException or AbortedException) {
            throw new ScimProtocolException(409, ScimConstants.Uniqueness, "The application conflicts with an existing resource.");
        } catch (FormatException) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The Application representation is invalid.");
        }
    }
}
