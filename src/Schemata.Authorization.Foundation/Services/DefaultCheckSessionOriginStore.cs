using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Services;

namespace Schemata.Authorization.Foundation.Services;

/// <summary>
///     Caches lowercase hex <c>SHA-256($"{clientId} {origin}")</c> digests across requests and
///     rebuilds on demand after <see cref="Invalidate" />.
/// </summary>
public sealed class DefaultCheckSessionOriginStore<TApp>(
    IServiceScopeFactory scopeFactory
) : ICheckSessionOriginStore, IDisposable
    where TApp : SchemataApplication
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private IReadOnlyCollection<string>? _cached;
    private long _version;

    #region ICheckSessionOriginStore Members

    public async Task<IReadOnlyCollection<string>> GetOriginDigestsAsync(CancellationToken ct = default) {
        if (Volatile.Read(ref _cached) is { } hit) {
            return hit;
        }

        await _gate.WaitAsync(ct);
        try {
            if (Volatile.Read(ref _cached) is { } second) {
                return second;
            }

            long version;
            lock (_sync) {
                version = _version;
            }

            var digests = new HashSet<string>(StringComparer.Ordinal);

            await using var scope = scopeFactory.CreateAsyncScope();
            var apps = scope.ServiceProvider.GetRequiredService<IApplicationManager<TApp>>();
            await foreach (var app in apps.ListAsync(null, ct)) {
                if (string.IsNullOrWhiteSpace(app.ClientId) || app.RedirectUris is null) {
                    continue;
                }

                foreach (var redirectUri in app.RedirectUris) {
                    if (OriginOf(redirectUri) is not { } origin) {
                        continue;
                    }

                    digests.Add(ComputeDigest(app.ClientId, origin));
                }
            }

            IReadOnlyCollection<string> snapshot = digests.ToArray();
            lock (_sync) {
                if (_version == version) {
                    Volatile.Write(ref _cached, snapshot);
                }
            }

            return snapshot;
        } finally {
            _gate.Release();
        }
    }

    public void Invalidate() {
        lock (_sync) {
            _version++;
            Volatile.Write(ref _cached, null);
        }
    }

    #endregion

    #region IDisposable Members

    public void Dispose() {
        _gate.Dispose();
    }

    #endregion

    internal static string ComputeDigest(string clientId, string origin) {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{clientId} {origin}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string? OriginOf(string uri) {
        return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
            ? parsed.GetLeftPart(UriPartial.Authority)
            : null;
    }
}
