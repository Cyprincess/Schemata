using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Advice;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Scim.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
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
    IApplicationSecurityMetadataStore security,
    IRegistrationMetadataPolicy<TApp> metadata,
    IScimBindingStore bindings,
    IScimProvisioningDomainProvider domains,
    IServiceProvider services,
    IOptions<ScimServiceProviderOptions> scimOptions,
    IOptions<JsonSerializerOptions> jsonOptions,
    IScimApplicationPermissionAuthorizer permissionAuthorizer
) : IScimResourceHandler
    where TApp : SchemataApplication, new()
{
    private IRepository<TApp>? _reads;

    private IRepository<TApp> ReadRepository => _reads ??= services.GetRequiredService<IRepository<TApp>>();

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

        var repository = ReadRepository;
        var entities = await repository.ListAsync(query => {
            if (targetUid is { } uid) {
                query = query.Where(application => application.Uid == uid);
            }

            foreach (var clientId in clientIds) {
                var lower = clientId.ToLowerInvariant();
                query = query.Where(application => application.ClientId != null && application.ClientId.ToLower() == lower);
            }

            return Detached(repository, query.OrderBy(application => application.Uid));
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
        var context = new AdviceContext(services);
        var application = await metadata.PrepareCreateAsync(input.Metadata, context, ct);
        var change = PermissionChange(application, Operations.Create, domain, false, input);
        await AuthorizeChangeAsync(principal, application, change, ct);
        await metadata.ValidateAsync(application, input.Metadata, context, ct);
        if (HasPermissionDelta(change)) {
            application.Permissions = input.Permissions;
        }

        await using var transaction = applications.BeginProvisioning();
        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, null, transaction, ct);
        var created = await applications.CreateAsync(application, transaction, ct)
            ?? throw new InvalidOperationException("The application was not staged.");
        await metadata.StageSecurityAsync(created, input.Metadata, false, transaction, ct);
        await bindings.SyncAsync(ResourceType.Name, created.Uid, domain, input.ExternalId, null, transaction, ct);
        var result = await MapWriteResultAsync(created, input, ct);
        await CommitAsync(transaction, ct);
        return result;
    }

    private async Task<ScimResource?> ReplaceCoreAsync(
        string id,
        JsonObject body,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = applications.BeginProvisioning();
        var application = await FindEntityAsync(id, ct, transaction);
        if (application is null) {
            return null;
        }

        var binding = await WritableBindingAsync(application, domain, transaction, ct);
        var input = ScimApplicationMapper.Read(body, jsonOptions.Value);
        return await UpdateAsync(application, input, domain, principal, binding, transaction, ct);
    }

    private async Task<ScimResource?> PatchCoreAsync(
        string id,
        ScimPatchDocument patch,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = applications.BeginProvisioning();
        var application = await FindEntityAsync(id, ct, transaction);
        if (application is null) {
            return null;
        }

        var binding = await WritableBindingAsync(application, domain, transaction, ct);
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
        if (!input.PermissionsSpecified && json.ContainsKey(ScimApplicationSchema.AuthorizationUri)) {
            input = input with { PermissionsSpecified = true };
        }
        return await UpdateAsync(application, input, domain, principal, binding, transaction, ct);
    }

    private async Task<ScimResource> UpdateAsync(
        TApp application,
        ScimApplicationInput input,
        string domain,
        ClaimsPrincipal principal,
        ScimProvisioningBinding? binding,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        var change = PermissionChange(application, Operations.Update, domain, binding is null, input);
        await AuthorizeChangeAsync(principal, application, change, ct);
        var context = new AdviceContext(services);
        var hadSecret = await metadata.PrepareReplaceAsync(application, input.Metadata, context, ct);
        await metadata.ValidateAsync(application, input.Metadata, context, ct);
        if (HasPermissionDelta(change)) {
            application.Permissions = input.Permissions;
        }

        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, application.Uid, transaction, ct);
        await applications.UpdateAsync(application, transaction, ct);
        await metadata.StageSecurityAsync(application, input.Metadata, hadSecret, transaction, ct);
        await bindings.SyncAsync(ResourceType.Name, application.Uid, domain, input.ExternalId, binding, transaction, ct);
        var result = await MapWriteResultAsync(application, input, ct);
        await CommitAsync(transaction, ct);
        return result;
    }

    private async Task<bool> DeleteCoreAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = applications.BeginProvisioning();
        var application = await FindEntityAsync(id, ct, transaction);
        if (application is null) {
            return false;
        }

        var binding = await WritableBindingAsync(application, domain, transaction, ct);
        if (binding is null) {
            await AuthorizeChangeAsync(principal, application, PermissionChange(application, Operations.Delete, domain, true, null), ct);
        }

        await applications.DeleteAsync(application, transaction, ct);
        await CommitAsync(transaction, ct);
        return true;
    }

    private static async Task CommitAsync(IUnitOfWork transaction, CancellationToken ct) {
        var committed = false;
        transaction.AddCommitSink(CommitOrders.Domain, _ => {
            committed = true;
            return Task.CompletedTask;
        });
        try {
            await transaction.CommitAsync(ct);
        } catch (Exception error) when (committed) {
            throw new InvalidOperationException("The application provisioning write was committed, but a post-commit operation failed.", error);
        }
    }

    private Task<TApp?> FindEntityAsync(string id, CancellationToken ct, IUnitOfWork? transaction = null) {
        if (!Guid.TryParse(id, out var uid)) {
            return Task.FromResult<TApp?>(null);
        }
        var repository = transaction is null ? ReadRepository : services.GetRequiredService<IRepository<TApp>>();
        if (transaction is not null) {
            repository.Join(transaction);
        }

        return repository.SingleOrDefaultAsync(query => {
            var match = query.Where(application => application.Uid == uid);
            return transaction is null ? Detached(repository, match) : match;
        }, ct, new(IgnoreCache: transaction is not null)).AsTask();
    }

    private static IQueryable<TApp> Detached(IRepository<TApp> repository, IQueryable<TApp> query) =>
        repository is RepositoryBase<TApp> source ? source.AsDetachedQuery(query) : query;

    private async Task<ScimProvisioningBinding?> WritableBindingAsync(
        TApp application,
        string domain,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        var entityBindings = await bindings.ListByEntityUidAsync(ResourceType.Name, application.Uid, transaction, ct);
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

    private static ScimApplicationChange PermissionChange(
        TApp application, Operations operation, string domain, bool unbound, ScimApplicationInput? input
    ) {
        if (input is not { PermissionsSpecified: true }) {
            return new(operation, domain, unbound, input?.ExternalId, input?.Metadata, [], []);
        }

        var current = application.Permissions ?? [];
        var proposed = input.Permissions ?? [];
        return new(operation, domain, unbound, input.ExternalId, input.Metadata,
            proposed.Except(current, StringComparer.Ordinal).ToArray(),
            current.Except(proposed, StringComparer.Ordinal).ToArray());
    }

    private static bool HasPermissionDelta(ScimApplicationChange change) {
        return change.AddedPermissions.Count != 0 || change.RemovedPermissions.Count != 0;
    }

    private async Task AuthorizeChangeAsync(
        ClaimsPrincipal principal, TApp application, ScimApplicationChange change, CancellationToken ct
    ) {
        if ((change.IsUnbound || HasPermissionDelta(change))
            && !await permissionAuthorizer.AuthorizeAsync(principal, application, change, ct)) {
            throw new ScimProtocolException(403, null, "The Application provisioning change is not permitted.");
        }
    }

    private async Task<ScimApplicationResource> MapResultAsync(TApp application, string? externalId, CancellationToken ct) {
        var registration = await RegistrationMetadataMapper.ToResponse(application, security, ct);
        return await MapResultAsync(application, registration, externalId, ct);
    }

    private Task<ScimApplicationResource> MapWriteResultAsync(TApp application, ScimApplicationInput input, CancellationToken ct) {
        var registration = RegistrationMetadataMapper.ToResponse(application);
        if (input.Metadata.Jwks is { ValueKind: JsonValueKind.Object } jwks) {
            registration.Jwks = jwks;
        }
        if (!string.IsNullOrWhiteSpace(input.Metadata.JwksUri)) {
            registration.JwksUri = input.Metadata.JwksUri;
        }
        return MapResultAsync(application, registration, input.ExternalId, ct);
    }

    private async Task<ScimApplicationResource> MapResultAsync(
        TApp application, RegistrationResponse registration, string? externalId, CancellationToken ct
    ) {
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
        } catch (AlreadyExistsException) {
            throw new ScimProtocolException(409, ScimConstants.Uniqueness, "The application conflicts with an existing resource.");
        } catch (AbortedException) {
            throw new ScimProtocolException(409, null, "The application mutation did not apply.");
        } catch (FormatException) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The Application representation is invalid.");
        }
    }
}
