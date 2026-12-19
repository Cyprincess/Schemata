using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Scim.Services;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Services;
using Schemata.Identity.Skeleton.Stores;
using Schemata.Scim;
using Schemata.Scim.Entities;
using Schemata.Scim.Models;
using Schemata.Scim.Services;

namespace Schemata.Identity.Scim.Handlers;

/// <summary>Provisions the selected Identity user type through the shared SCIM protocol.</summary>
/// <typeparam name="TUser">The user entity type selected by <c>UseIdentity</c>.</typeparam>
public sealed class ScimUserHandler<TUser>(
    SchemataUserManager<TUser> users,
    IUserStore<TUser> store,
    IRepository<TUser> repository,
    IScimBindingStore bindings,
    IScimProvisioningDomainProvider domains,
    IScimUserGroupReader<TUser> groupReader,
    IOptions<ScimServiceProviderOptions> options
) : IScimResourceHandler
    where TUser : SchemataUser, new()
{

    public ScimResourceType ResourceType => ScimUserMapper.ResourceType;

    public IReadOnlyList<ScimSchema> Schemas => [ScimUserMapper.Schema];

    public async Task<ScimResource?> GetAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        var user = await FindEntityAsync(id, ct);
        if (user is null) {
            return null;
        }

        var domain = await domains.GetDomainAsync(principal, ct);
        var binding = await bindings.FindByEntityUidAsync(ResourceType.Name, user.Uid, domain, ct);
        if (binding is null) {
            return null;
        }

        return ScimUserMapper.Map(user, binding.ExternalId, await GroupsForAsync(user, domain, ct));
    }

    public Task<ScimSearchResult> SearchAsync(
        ScimSearchRequest request,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        return GuardAsync(() => SearchCoreAsync(request, principal, ct));
    }

    public void ValidateInput(JsonObject body) => RejectPassword(body);

    public Task<ScimResource> CreateAsync(JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
        RejectPassword(body);
        return GuardAsync(() => CreateCoreAsync(body, principal, ct));
    }

    public Task<ScimResource?> ReplaceAsync(
        string id,
        JsonObject body,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        RejectPassword(body);
        return GuardAsync(() => ReplaceCoreAsync(id, body, principal, ct));
    }

    public Task<ScimResource?> PatchAsync(
        string id,
        ScimPatchDocument patch,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        foreach (var operation in patch.Operations) {
            RejectPassword(operation.Value);
            if (IsPasswordPath(operation.Path)) {
                throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The password attribute is not supported.");
            }
        }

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
        ScimFilterExpression? filter;
        var normalizeUserName = false;
        try {
            filter = request.FilterExpression is { } expression ? NormalizeFilter(expression, ref normalizeUserName) : null;
        } catch (FormatException) {
            throw new ScimProtocolException(400, ScimConstants.InvalidFilter, "The username filter value is invalid.");
        }
        var externalIds = new List<string>();
        ScimFilterPushdown.CollectEqualities(filter, "externalId", externalIds);

        IReadOnlyDictionary<Guid, ScimProvisioningBinding> domainBindings;
        if (externalIds.Count > 0) {
            var distinct = externalIds.Distinct(StringComparer.Ordinal).ToList();
            if (distinct.Count > 1) {
                return ScimFilterPushdown.EmptyResult(request);
            }

            var bound = await bindings.FindByExternalIdAsync(ResourceType.Name, domain, distinct[0], ct);
            if (bound is null) {
                return ScimFilterPushdown.EmptyResult(request);
            }

            domainBindings = new Dictionary<Guid, ScimProvisioningBinding> { [bound.EntityUid] = bound };
        } else {
            domainBindings = await bindings.ListByDomainAsync(ResourceType.Name, domain, ct);
            if (domainBindings.Count == 0) {
                return ScimFilterPushdown.EmptyResult(request);
            }
        }

        var boundUids = domainBindings.Keys.ToArray();
        var entities = await repository.ListAsync(
            query => query.Where(user => boundUids.Contains(user.Uid)).OrderBy(user => user.Uid), ct).ToListAsync(ct);
        if (entities.Count == 0) {
            return ScimFilterPushdown.EmptyResult(request);
        }

        var groups = await LoadGroupsAsync(entities, domain, ct);
        var matches = new List<ScimResource>(entities.Count);
        foreach (var entity in entities) {
            var resource = ScimUserMapper.Map(entity, domainBindings[entity.Uid].ExternalId, groups.GetValueOrDefault(entity.Uid) ?? []);
            if (filter is not null) {
                var comparison = normalizeUserName
                    ? resource with { UserName = users.NormalizeName(resource.UserName) ?? resource.UserName }
                    : resource;
                var json = ScimProjection.Apply(comparison, Schemas, null, null);
                if (!ScimFilterEvaluator.Matches(filter, json)) {
                    continue;
                }
            }

            matches.Add(resource);
        }

        var page = matches.Skip(request.StartIndex - 1).Take(request.Count).ToList();
        return new() {
            TotalResults = matches.Count,
            StartIndex = request.StartIndex,
            Resources = page,
        };
    }

    private async Task<ScimResource> CreateCoreAsync(
        JsonObject body,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var input = ScimUserMapper.Read(body);
        var domain = await domains.GetDomainAsync(principal, ct);
        var user = new TUser {
            UserName = input.UserName,
            DisplayName = input.DisplayName,
            AdministrativelyActive = input.Active,
        };
        await using var transaction = BeginProvisioning();
        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, null, transaction, ct);
        ThrowIfFailed(await users.CreateAsync(user, transaction, ct));
        await bindings.SyncAsync(ResourceType.Name, user.Uid, domain, input.ExternalId, null, transaction, ct);
        await transaction.CommitAsync(ct);
        return ScimUserMapper.Map(user, input.ExternalId, []);
    }

    private async Task<ScimResource?> ReplaceCoreAsync(
        string id,
        JsonObject body,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var user = await FindEntityAsync(id, ct);
        if (user is null) {
            return null;
        }

        var input = ScimUserMapper.Read(body);
        var domain = await domains.GetDomainAsync(principal, ct);
        await WritableBindingAsync(user, domain, null, ct);
        var groups = await GroupsForAsync(user, domain, ct);
        return await UpdateAsync(user, input, groups, domain, ct);
    }

    private async Task<ScimResource?> PatchCoreAsync(
        string id,
        ScimPatchDocument patch,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var user = await FindEntityAsync(id, ct);
        if (user is null) {
            return null;
        }

        var domain = await domains.GetDomainAsync(principal, ct);
        var binding = await WritableBindingAsync(user, domain, null, ct);
        var groups = await GroupsForAsync(user, domain, ct);
        var current = ScimUserMapper.Map(user, binding.ExternalId, groups);
        var json = ScimProjection.Apply(current, Schemas, null, null);
        var patched = ScimPatchProcessor.Apply(
            json,
            patch,
            Schemas,
            options.Value.MaxPatchOperations,
            options.Value.MaxFilterLength,
            options.Value.MaxFilterDepth,
            options.Value.MaxFilterNodes);
        var input = ScimUserMapper.Read(patched);
        return await UpdateAsync(user, input, groups, domain, ct);
    }

    private async Task<ScimResource> UpdateAsync(
        TUser user,
        ScimUserInput input,
        IReadOnlyList<ScimUserGroup> groups,
        string domain,
        CancellationToken ct
    ) {
        user.UserName = input.UserName;
        user.DisplayName = input.DisplayName;
        await using var transaction = BeginProvisioning();
        var binding = await WritableBindingAsync(user, domain, transaction, ct);
        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, user.Uid, transaction, ct);
        var result = user.AdministrativelyActive == input.Active
            ? await users.UpdateAsync(user, transaction, ct)
            : await users.SetAdministrativeActiveAsync(user, input.Active, transaction, ct);
        ThrowIfFailed(result);
        await bindings.SyncAsync(ResourceType.Name, user.Uid, domain, input.ExternalId, binding, transaction, ct);
        await transaction.CommitAsync(ct);
        return ScimUserMapper.Map(user, input.ExternalId, groups);
    }

    private async Task<bool> DeleteCoreAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        var user = await FindEntityAsync(id, ct);
        if (user is null) {
            return false;
        }

        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = BeginProvisioning();
        await WritableBindingAsync(user, domain, transaction, ct);
        ThrowIfFailed(await users.DeleteAsync(user, transaction, ct));

        await transaction.CommitAsync(ct);
        return true;
    }

    private IUnitOfWork BeginProvisioning() {
        if (store is not IUserProvisioningStore<TUser> provisioning) {
            throw new NotSupportedException("The user store does not support transactional provisioning.");
        }

        return provisioning.BeginProvisioning();
    }

    private Task<TUser?> FindEntityAsync(string id, CancellationToken ct) {
        return Guid.TryParse(id, out var uid) ? users.FindByIdAsync(uid.ToString()) : Task.FromResult<TUser?>(null);
    }

    private async Task<ScimProvisioningBinding> WritableBindingAsync(
        TUser user,
        string domain,
        IUnitOfWork? transaction,
        CancellationToken ct
    ) {
        var entityBindings = transaction is null
            ? await bindings.ListByEntityUidAsync(ResourceType.Name, user.Uid, ct)
            : await bindings.ListByEntityUidAsync(ResourceType.Name, user.Uid, transaction, ct);
        if (entityBindings.Any(binding => !string.Equals(binding.ProvisioningDomain, domain, StringComparison.Ordinal))) {
            throw new ScimProtocolException(403, null, "The user is provisioned in another domain.");
        }

        return entityBindings.SingleOrDefault(binding => string.Equals(binding.ProvisioningDomain, domain, StringComparison.Ordinal))
            ?? throw new ScimProtocolException(403, null, "The user is not bound to this provisioning domain.");
    }



    private async Task<IReadOnlyList<ScimUserGroup>> GroupsForAsync(TUser user, string domain, CancellationToken ct) {
        var projected = await LoadGroupsAsync([user], domain, ct);
        return projected.GetValueOrDefault(user.Uid) ?? [];
    }

    private Task<IReadOnlyDictionary<Guid, IReadOnlyList<ScimUserGroup>>> LoadGroupsAsync(
        IReadOnlyCollection<TUser> entities,
        string domain,
        CancellationToken ct
    ) {
        return groupReader.ListAsync(entities, domain, ct);
    }

    private ScimFilterExpression NormalizeFilter(ScimFilterExpression expression, ref bool normalizeUserName) {
        switch (expression) {
            case ScimAttributeExpression attribute when attribute.Path.Name == "userName"
                && attribute.Value is JsonValue scalar && scalar.TryGetValue<string>(out var value):
                normalizeUserName = true;
                return attribute with {
                    Path = attribute.Path with { Attribute = attribute.Path.Attribute with { CaseExact = true } },
                    Value = JsonValue.Create(users.KeyNormalizer is UsernameCaseMappedNormalizer
                        && attribute.Operator is (ScimComparisonOperator.Co or ScimComparisonOperator.Sw or ScimComparisonOperator.Ew)
                        ? UsernameCaseMappedNormalizer.PrepareComparison(value)
                        : users.NormalizeName(value)),
                };
            case ScimLogicalExpression logical:
                var left = NormalizeFilter(logical.Left, ref normalizeUserName);
                var right = NormalizeFilter(logical.Right, ref normalizeUserName);
                return ReferenceEquals(left, logical.Left) && ReferenceEquals(right, logical.Right)
                    ? logical : logical with { Left = left, Right = right };
            case ScimNotExpression negation:
                var operand = NormalizeFilter(negation.Operand, ref normalizeUserName);
                return ReferenceEquals(operand, negation.Operand) ? negation : negation with { Operand = operand };
            default:
                return expression;
        }
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> operation) {
        try {
            return await operation();
        } catch (Exception error) when (error is AlreadyExistsException or AbortedException) {
            throw new ScimProtocolException(409, ScimConstants.Uniqueness, "The user conflicts with an existing resource.");
        } catch (FormatException error) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, error.Message);
        }
    }

    private static void ThrowIfFailed(IdentityResult result) {
        if (result.Succeeded) {
            return;
        }

        if (result.Errors.Any(error => error.Code is "DuplicateUserName" or "DuplicateEmail")) {
            throw new ScimProtocolException(409, ScimConstants.Uniqueness,
                string.Join("; ", result.Errors.Select(error => error.Description)));
        }

        throw new ScimProtocolException(400, ScimConstants.InvalidValue,
            string.Join("; ", result.Errors.Select(error => error.Description)));
    }

    private static bool IsPasswordPath(string? path) {
        return path is not null && (string.Equals(path, "password", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(":password", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".password", StringComparison.OrdinalIgnoreCase));
    }

    private static void RejectPassword(JsonNode? body) {
        if (body is JsonArray array) {
            foreach (var item in array) {
                RejectPassword(item);
            }

            return;
        }

        if (body is not JsonObject value) {
            return;
        }

        foreach (var property in value) {
            if (IsPasswordPath(property.Key)) {
                throw new ScimProtocolException(400, ScimConstants.InvalidValue, "The password attribute is not supported.");
            }

            RejectPassword(property.Value);
        }
    }
}
