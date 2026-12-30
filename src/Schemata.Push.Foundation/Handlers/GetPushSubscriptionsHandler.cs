using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Entity.Repository;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation.Handlers;

public sealed class GetPushSubscriptionsHandler<TPushSubscription>(
    IRepository<TPushSubscription> subscriptions,
    IOptions<SchemataResourceOptions> options,
    IDataProtectionProvider protection)
    : IRequestHandler<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>
    where TPushSubscription : SchemataPushSubscription
{
    private sealed record Cursor(string Owner, string? Provider, int Skip);

    private readonly IDataProtector _protector = protection.CreateProtector(PushConstants.SubscriptionPageTokenPurpose);

    public Task<PushSubscriptionPage<SchemataPushSubscription>> HandleAsync(
        GetPushSubscriptionsQuery request,
        AdviceContext             context,
        CancellationToken         ct = default
    ) {
        var scope = context.ServiceProvider.GetRequiredService<PushSubscriptionScope<TPushSubscription>>();
        return scope.ForOwnerAsync(request.Owner, () => ListAsync(request, ct));
    }

    private async Task<PushSubscriptionPage<SchemataPushSubscription>> ListAsync(GetPushSubscriptionsQuery request, CancellationToken ct) {
        if (request.PageSize < 0) {
            throw new InvalidArgumentException(args: new Dictionary<string, string?> { ["field"] = "page_size" });
        }

        var policy = options.Value;
        if (policy.DefaultPageSize <= 0 || policy.DefaultPageSize > policy.MaxPageSize || policy.MaxPageSize == int.MaxValue) {
            throw new InvalidOperationException("Push list paging requires 0 < DefaultPageSize <= MaxPageSize < int.MaxValue.");
        }

        var offset = DecodeOffset(request);
        var pageSize = request.PageSize == 0 ? policy.DefaultPageSize : Math.Min(request.PageSize, policy.MaxPageSize);
        var candidates = subscriptions.ListAsync(q => {
            var query = q.Where(row => row.Owner == request.Owner && (request.Provider == null || row.Provider == request.Provider))
                         .OrderBy(row => row.Uid);
            return subscriptions is RepositoryBase<TPushSubscription> source ? source.AsDetachedQuery(query) : query;
        }, ct);
        var results = new List<TPushSubscription>();
        var skip = offset;
        // Storage equality can admit other owners or providers; only ordinal matches consume offsets and page capacity.
        await foreach (var row in candidates) {
            if (!StringComparer.Ordinal.Equals(row.Owner, request.Owner)
             || (request.Provider is not null && !StringComparer.Ordinal.Equals(row.Provider, request.Provider))) {
                continue;
            }

            if (skip > 0) {
                skip--;
                continue;
            }

            if (results.Count == pageSize) {
                if (offset >= int.MaxValue - pageSize) {
                    throw new InvalidArgumentException(SchemataResources.INVALID_PAGE_TOKEN);
                }

                var token = ProtectedContinuation.Encode(_protector, new Cursor(request.Owner, request.Provider, offset + pageSize));
                return new(results, token);
            }

            results.Add(row);
        }

        if (offset > 0 && results.Count == 0) {
            throw new InvalidArgumentException(SchemataResources.INVALID_PAGE_TOKEN);
        }

        return new(results, null);
    }

    private int DecodeOffset(GetPushSubscriptionsQuery request) {
        if (string.IsNullOrEmpty(request.PageToken)) {
            return 0;
        }

        Cursor cursor;
        try {
            cursor = ProtectedContinuation.Decode<Cursor>(_protector, request.PageToken);
        } catch (Exception ex) when (ex is FormatException or CryptographicException or JsonException or IOException or InvalidDataException) {
            throw new InvalidArgumentException(SchemataResources.INVALID_PAGE_TOKEN);
        }

        if (cursor.Owner != request.Owner || cursor.Provider != request.Provider || cursor.Skip is <= 0 or int.MaxValue) {
            throw new InvalidArgumentException(SchemataResources.INVALID_PAGE_TOKEN);
        }

        return cursor.Skip;
    }
}
