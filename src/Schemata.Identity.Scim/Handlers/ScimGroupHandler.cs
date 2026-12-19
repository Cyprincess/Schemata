using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Identity.Scim.Services;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Identity.Skeleton.Stores;
using Schemata.Scim;
using Schemata.Scim.Entities;
using Schemata.Scim.Models;
using Schemata.Scim.Services;

namespace Schemata.Identity.Scim.Handlers;

/// <summary>Provisions roles and direct user memberships through the shared SCIM protocol.</summary>
/// <typeparam name="TUser">The user entity type selected by <c>UseIdentity</c>.</typeparam>
/// <typeparam name="TRole">The role entity type selected by <c>UseIdentity</c>.</typeparam>
public sealed class ScimGroupHandler<TUser, TRole>(
    SchemataRoleManager<TRole> roles,
    SchemataUserManager<TUser> users,
    IRoleStore<TRole> roleStore,
    IRepository<TRole> roleRepository,
    IRepository<TUser> userRepository,
    IScimBindingStore bindings,
    IScimProvisioningDomainProvider domains,
    IHttpContextAccessor context,
    IOptions<ScimServiceProviderOptions> options
) : IScimResourceHandler, IScimUserGroupReader<TUser>
    where TUser : SchemataUser, new()
    where TRole : SchemataRole, new()
{
    public ScimResourceType ResourceType => ScimGroupMapper.ResourceType;

    public IReadOnlyList<ScimSchema> Schemas => [ScimGroupMapper.Schema];

    public async Task<ScimResource?> GetAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        var role = await FindEntityAsync(id, ct);
        if (role is null) {
            return null;
        }

        var domain = await domains.GetDomainAsync(principal, ct);
        var binding = await bindings.FindByEntityUidAsync(ResourceType.Name, role.Uid, domain, ct);
        return binding is null ? null : await MapAsync(role, binding, domain, ct);
    }

    public Task<ScimSearchResult> SearchAsync(
        ScimSearchRequest request,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        return GuardAsync(() => SearchCoreAsync(request, principal, ct));
    }

    public Task<ScimResource> CreateAsync(JsonObject body, ClaimsPrincipal principal, CancellationToken ct) {
        return GuardAsync(() => CreateCoreAsync(body, principal, ct));
    }

    public Task<ScimResource?> ReplaceAsync(
        string id,
        JsonObject body,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        return GuardAsync(() => ReplaceCoreAsync(id, body, principal, ct));
    }

    public Task<ScimResource?> PatchAsync(
        string id,
        ScimPatchDocument patch,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        return GuardAsync(() => PatchCoreAsync(id, patch, principal, ct));
    }

    public Task<bool> DeleteAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        return GuardAsync(() => DeleteCoreAsync(id, principal, ct));
    }

    async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ScimUserGroup>>> IScimUserGroupReader<TUser>.ListAsync(
        IReadOnlyCollection<TUser> entities,
        string domain,
        CancellationToken ct
    ) {
        var result = entities.ToDictionary(entity => entity.Uid, _ => (IReadOnlyList<ScimUserGroup>)[]);
        if (result.Count == 0) {
            return result;
        }

        var bound = await BoundRolesAsync(domain, ct);
        if (bound.Count == 0) {
            return result;
        }

        foreach (var user in entities) {
            var names = await users.GetRolesAsync(user);
            var groups = bound.Where(pair => pair.Key.DisplayName is not null && names.Contains(pair.Key.DisplayName))
                              .Select(pair => new ScimUserGroup {
                                  Value = pair.Key.Uid.ToString(),
                                  Display = pair.Key.DisplayName,
                                  Ref = ScimResults.ReferenceLocation(
                                      (context.HttpContext ?? throw new InvalidOperationException("SCIM mapping requires an HTTP request.")).Request,
                                      ResourceType.Name, pair.Key.Uid.ToString()),
                                  Type = "direct",
                              })
                              .OrderBy(group => group.Value, StringComparer.Ordinal)
                              .ToList();
            result[user.Uid] = groups;
        }

        return result;
    }

    private async Task<ScimSearchResult> SearchCoreAsync(
        ScimSearchRequest request,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var domain = await domains.GetDomainAsync(principal, ct);
        var displayNames = new List<string>();
        var externalIds = new List<string>();
        ScimFilterPushdown.CollectEqualities(request.FilterExpression, "displayName", displayNames);
        ScimFilterPushdown.CollectEqualities(request.FilterExpression, "externalId", externalIds);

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

        var normalizedNames = new List<string>(displayNames.Count);
        foreach (var displayName in displayNames) {
            try {
                if (roles.NormalizeKey(displayName) is { } normalized) {
                    normalizedNames.Add(normalized);
                }
            } catch (FormatException) {
            }
        }

        var boundUids = domainBindings.Keys.ToArray();
        var entities = await roleRepository.ListAsync(query => {
            query = query.Where(role => boundUids.Contains(role.Uid));
            foreach (var normalized in normalizedNames) {
                var name = normalized;
                query = query.Where(role => role.NormalizedName == name);
            }

            return query.OrderBy(role => role.Uid);
        }, ct).ToListAsync(ct);

        var matches = new List<ScimResource>(entities.Count);
        foreach (var role in entities) {
            var resource = await MapAsync(role, domainBindings[role.Uid], domain, ct);
            if (request.FilterExpression is not null) {
                var json = ScimProjection.Apply(resource, Schemas, null, null);
                if (!ScimFilterEvaluator.Matches(request.FilterExpression, json)) {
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
        var input = ScimGroupMapper.Read(body);
        var domain = await domains.GetDomainAsync(principal, ct);
        var role = new TRole { DisplayName = input.DisplayName };
        await using var transaction = BeginProvisioning();
        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, null, transaction, ct);
        var members = await ResolveMembersAsync(input.Members, domain, transaction, ct);
        ThrowIfFailed(await roles.CreateAsync(role, transaction, ct));
        await bindings.SyncAsync(ResourceType.Name, role.Uid, domain, input.ExternalId, null, transaction, ct);
        foreach (var member in members) {
            await users.AddToRoleAsync(member, role, transaction, ct);
        }
        var result = ScimGroupMapper.Map(role, input.ExternalId, members.Select(MapMember).ToList());
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<ScimResource?> ReplaceCoreAsync(
        string id,
        JsonObject body,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = BeginProvisioning();
        var role = await FindEntityAsync(id, ct, transaction);
        if (role is null) {
            return null;
        }

        var binding = await WritableBindingAsync(role, domain, transaction, ct);
        var current = await VisibleMembersAsync(role, domain, transaction, ct);
        return await UpdateAsync(role, ScimGroupMapper.Read(body), binding, current, transaction, ct);
    }

    private async Task<ScimResource?> PatchCoreAsync(
        string id,
        ScimPatchDocument patch,
        ClaimsPrincipal principal,
        CancellationToken ct
    ) {
        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = BeginProvisioning();
        var role = await FindEntityAsync(id, ct, transaction);
        if (role is null) {
            return null;
        }

        var binding = await WritableBindingAsync(role, domain, transaction, ct);
        var current = await VisibleMembersAsync(role, domain, transaction, ct);
        var mapped = ScimGroupMapper.Map(role, binding.ExternalId, current.Select(MapMember).ToList());
        var json = ScimProjection.Apply(mapped, Schemas, null, null);
        var patched = ScimPatchProcessor.Apply(
            json,
            patch,
            Schemas,
            options.Value.MaxPatchOperations,
            options.Value.MaxFilterLength,
            options.Value.MaxFilterDepth,
            options.Value.MaxFilterNodes);
        var input = ScimGroupMapper.Read(patched);
        return await UpdateAsync(role, input, binding, current, transaction, ct);
    }

    private async Task<ScimResource> UpdateAsync(
        TRole role,
        ScimGroupInput input,
        ScimProvisioningBinding binding,
        IReadOnlyList<TUser> current,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        var desiredIds = input.Members.ToHashSet();
        if (role.DisplayName == input.DisplayName && binding.ExternalId == input.ExternalId
            && current.Count == desiredIds.Count && current.All(user => desiredIds.Contains(user.Uid))) {
            return ScimGroupMapper.Map(role, binding.ExternalId, current.Select(MapMember).ToList());
        }

        var domain = binding.ProvisioningDomain;
        var desired = await ResolveMembersAsync(input.Members, domain, transaction, ct);
        await bindings.EnsureAvailableAsync(ResourceType.Name, domain, input.ExternalId, role.Uid, transaction, ct);
        role.DisplayName = input.DisplayName;
        ThrowIfFailed(await roles.UpdateAsync(role, transaction, ct));
        await bindings.SyncAsync(ResourceType.Name, role.Uid, domain, input.ExternalId, binding, transaction, ct);
        var currentIds = current.Select(user => user.Uid).ToHashSet();
        foreach (var removed in current.Where(user => !desiredIds.Contains(user.Uid))) {
            await users.RemoveFromRoleAsync(removed, role, transaction, ct);
        }
        foreach (var added in desired.Where(user => !currentIds.Contains(user.Uid))) {
            await users.AddToRoleAsync(added, role, transaction, ct);
        }
        var result = ScimGroupMapper.Map(role, input.ExternalId, desired.Select(MapMember).ToList());
        await transaction.CommitAsync(ct);
        return result;
    }

    private async Task<bool> DeleteCoreAsync(string id, ClaimsPrincipal principal, CancellationToken ct) {
        var domain = await domains.GetDomainAsync(principal, ct);
        await using var transaction = BeginProvisioning();
        var role = await FindEntityAsync(id, ct, transaction);
        if (role is null) {
            return false;
        }

        await WritableBindingAsync(role, domain, transaction, ct);
        ThrowIfFailed(await roles.DeleteAsync(role, transaction, ct));
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task<List<KeyValuePair<TRole, ScimProvisioningBinding>>> BoundRolesAsync(
        string domain,
        CancellationToken ct
    ) {
        var domainBindings = await bindings.ListByDomainAsync(ResourceType.Name, domain, ct);
        if (domainBindings.Count == 0) {
            return [];
        }

        var boundUids = domainBindings.Keys.ToArray();
        var entities = await roleRepository.ListAsync(query => query.Where(role => boundUids.Contains(role.Uid))
                                                                   .OrderBy(role => role.Uid), ct)
                                           .ToListAsync(ct);
        return entities.Select(role => new KeyValuePair<TRole, ScimProvisioningBinding>(role, domainBindings[role.Uid])).ToList();
    }

    private async Task<ScimGroupResource> MapAsync(
        TRole role,
        ScimProvisioningBinding binding,
        string domain,
        CancellationToken ct
    ) {
        var members = await VisibleMembersAsync(role, domain, null, ct);
        return ScimGroupMapper.Map(role, binding.ExternalId, members.Select(MapMember).ToList());
    }

    private async Task<IReadOnlyList<TUser>> VisibleMembersAsync(
        TRole role,
        string domain,
        IUnitOfWork? transaction,
        CancellationToken ct
    ) {
        var members = await users.GetUsersInRoleAsync(role, transaction, ct);
        if (members.Count == 0) {
            return [];
        }

        var memberUids = members.Select(user => user.Uid).ToArray();
        var memberBindings = await bindings.ListByEntityUidsAsync(ScimUserMapper.ResourceType.Name, domain, memberUids, ct, transaction);
        return members.Where(user => memberBindings.ContainsKey(user.Uid)).OrderBy(user => user.Uid).ToList();
    }

    private ScimGroupMember MapMember(TUser user) {
        var request = (context.HttpContext ?? throw new InvalidOperationException("SCIM mapping requires an HTTP request.")).Request;
        return ScimGroupMapper.MapMember(user,
            ScimResults.ReferenceLocation(request, ScimUserMapper.ResourceType.Name, user.Uid.ToString()));
    }

    private async Task<IReadOnlyList<TUser>> ResolveMembersAsync(
        IReadOnlyList<Guid> ids,
        string domain,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        if (ids.Count == 0) {
            return [];
        }

        userRepository.Join(transaction);
        var entities = await userRepository.ListAsync(query => query.Where(user => ids.Contains(user.Uid)), ct, new(IgnoreCache: true))
                                           .ToListAsync(ct);
        var byUid = entities.ToDictionary(user => user.Uid);
        var memberBindings = await bindings.ListByEntityUidsAsync(ScimUserMapper.ResourceType.Name, domain, ids, ct, transaction);
        var members = new List<TUser>(ids.Count);
        foreach (var id in ids) {
            if (!byUid.TryGetValue(id, out var user) || !memberBindings.ContainsKey(id)) {
                throw new ScimProtocolException(400, ScimConstants.InvalidValue,
                    "Every member must be an existing User bound to the group's provisioning domain.");
            }

            members.Add(user);
        }

        return members;
    }

    private async Task<ScimProvisioningBinding> WritableBindingAsync(
        TRole role,
        string domain,
        IUnitOfWork transaction,
        CancellationToken ct
    ) {
        var entityBindings = await bindings.ListByEntityUidAsync(ResourceType.Name, role.Uid, transaction, ct);
        if (entityBindings.Any(binding => !string.Equals(binding.ProvisioningDomain, domain, StringComparison.Ordinal))) {
            throw new ScimProtocolException(403, null, "The group is provisioned in another domain.");
        }

        return entityBindings.SingleOrDefault(binding => string.Equals(binding.ProvisioningDomain, domain, StringComparison.Ordinal))
            ?? throw new ScimProtocolException(403, null, "The role is not bound to this provisioning domain.");
    }


    private IUnitOfWork BeginProvisioning() {
        if (roleStore is not IRoleProvisioningStore<TRole> provisioning) {
            throw new NotSupportedException("The role store does not support transactional provisioning.");
        }

        return provisioning.BeginProvisioning();
    }

    private async Task<TRole?> FindEntityAsync(string id, CancellationToken ct, IUnitOfWork? transaction = null) {
        if (!Guid.TryParse(id, out var uid)) {
            return null;
        }

        if (transaction is not null) {
            roleRepository.Join(transaction);
        }

        return await roleRepository.SingleOrDefaultAsync(query => query.Where(role => role.Uid == uid), ct,
            new(IgnoreCache: transaction is not null));
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> operation) {
        try {
            return await operation();
        } catch (Exception error) when (error is AlreadyExistsException or AbortedException) {
            throw new ScimProtocolException(409, ScimConstants.Uniqueness, "The group conflicts with an existing resource.");
        } catch (FormatException error) {
            throw new ScimProtocolException(400, ScimConstants.InvalidValue, error.Message);
        }
    }

    private static void ThrowIfFailed(IdentityResult result) {
        if (result.Succeeded) {
            return;
        }

        if (result.Errors.Any(error => error.Code == "DuplicateRoleName")) {
            throw new ScimProtocolException(409, ScimConstants.Uniqueness,
                string.Join("; ", result.Errors.Select(error => error.Description)));
        }

        throw new ScimProtocolException(400, ScimConstants.InvalidValue,
            string.Join("; ", result.Errors.Select(error => error.Description)));
    }
}
