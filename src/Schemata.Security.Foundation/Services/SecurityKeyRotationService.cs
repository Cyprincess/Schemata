#nullable enable

using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Entity.Repository;
using Schemata.Security.Foundation.Internal;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;

namespace Schemata.Security.Foundation.Services;

/// <summary>Stages generated credentials and atomically advances the active row for one parent and usage.</summary>
/// <typeparam name="TSecurity">Concrete security entity type.</typeparam>
public sealed class SecurityKeyRotationService<TSecurity>(
    ISecurityStore<TSecurity> securities,
    ISecurityKeyGenerator<TSecurity> generator,
    IResourceMutation<TSecurity> mutation,
    IServiceProvider services,
    TimeProvider? time = null
) where TSecurity : SchemataSecurity, new()
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Stages a usable credential, then activates it and retires older rows in one serializable transaction.</summary>
    /// <param name="parent">Canonical parent owning the key slot.</param>
    /// <param name="usage">Purpose whose active credential rotates.</param>
    /// <param name="algorithm">Stored algorithm requested from the generator.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The activated credential.</returns>
    /// <exception cref="AbortedException">The active slot changed after its concurrency stamps were captured.</exception>
    /// <exception cref="InvalidOperationException">The generator did not supply a usable credential with a distinct key id.</exception>
    public async Task<TSecurity> RotateAsync(string parent, string usage, string algorithm, CancellationToken ct) {
        ArgumentException.ThrowIfNullOrWhiteSpace(parent);
        ArgumentException.ThrowIfNullOrWhiteSpace(usage);
        ArgumentException.ThrowIfNullOrWhiteSpace(algorithm);

        var previous = new Dictionary<Guid, Guid>();
        await foreach (var row in securities.ListByParentAsync(parent, usage: usage, status: SecurityConstants.Statuses.Valid, ct: ct)) {
            if (string.Equals(row.Algorithm, algorithm, StringComparison.Ordinal)) {
                previous.Add(row.Uid, row.Timestamp);
            }
        }

        var generated = await generator.GenerateAsync(new(parent, usage, algorithm), ct)
                     ?? throw new InvalidOperationException("The security key generator returned no credential.");
        generated.Parent = parent;
        generated.Usage = usage;
        generated.Algorithm = algorithm;
        generated.Status = SecurityConstants.Statuses.Staged;
        generated.ActivationTime = null;
        generated.RetirementTime = null;
        ValidateMaterial(generated, usage, algorithm);
        await foreach (var row in securities.ListByParentAsync(parent, usage: usage, ct: ct)) {
            if (string.Equals(row.Kid, generated.Kid, StringComparison.Ordinal)) {
                throw new InvalidOperationException("The generated key id already exists for this purpose.");
            }
        }

        var staged = await securities.CreateAsync(generated, ct)
                  ?? throw new InvalidOperationException("The staged security key was not created.");

        try {
            return await ActivateStagedAsync(parent, usage, algorithm, staged, previous, ct);
        } catch {
            await CleanupStagedAsync(staged);
            throw;
        }
    }

    private async Task<TSecurity> ActivateStagedAsync(
        string parent,
        string usage,
        string algorithm,
        TSecurity staged,
        Dictionary<Guid, Guid> previous,
        CancellationToken ct
    ) {
        await using var repository = services.GetRequiredService<IRepository<TSecurity>>();
        await using var transaction = repository.Begin(IsolationLevel.Serializable);
        var pending = await repository.SingleOrDefaultAsync(
            query => query.Where(row => row.Uid == staged.Uid), ct);
        if (pending?.Status != SecurityConstants.Statuses.Staged) {
            throw new InvalidOperationException("The staged security key is not available for activation.");
        }

        var current = new List<TSecurity>();
        await foreach (var row in repository.ListAsync(query => query.Where(row => row.Parent == parent
            && row.Usage == usage && row.Algorithm == algorithm && row.Status == SecurityConstants.Statuses.Valid), ct)) {
            if (!previous.TryGetValue(row.Uid, out var timestamp) || row.Timestamp != timestamp) {
                throw new AbortedException();
            }

            current.Add(row);
        }
        if (current.Count != previous.Count) {
            throw new AbortedException();
        }

        if (await repository.AnyAsync(query => query.Where(row => row.Parent == parent && row.Usage == usage
            && row.Kid == pending.Kid && row.Uid != pending.Uid && row.Status != SecurityConstants.Statuses.Staged), ct)) {
            throw new AbortedException();
        }

        var now = _time.GetUtcNow().UtcDateTime;
        pending.Status = SecurityConstants.Statuses.Valid;
        pending.ActivationTime = now;
        await RequireApplied(mutation.UpdateAsync(pending, transaction, Operations.Update, ct));

        foreach (var row in current) {
            row.Status = SecurityConstants.Statuses.Retired;
            row.RetirementTime = now;
            await RequireApplied(mutation.UpdateAsync(row, transaction, Operations.Update, ct));
        }

        await transaction.CommitAsync(ct);
        return pending;
    }

    private async Task CleanupStagedAsync(TSecurity staged) {
        await TransientConflictRetry.ExecuteAsync(async _ => {
            var current = !string.IsNullOrWhiteSpace(staged.CanonicalName)
                ? await securities.FindByCanonicalNameAsync(staged.CanonicalName, CancellationToken.None)
                : staged;
            if (current is { Status: SecurityConstants.Statuses.Staged }) {
                await securities.DeleteAsync(current, CancellationToken.None);
            }

            return true;
        }, ex => ex is AbortedException aborted && DatabaseErrorClassifier.IsTransientConflict(aborted), CancellationToken.None);
    }

    private static void ValidateMaterial(TSecurity generated, string usage, string algorithm) {
        if (string.IsNullOrWhiteSpace(generated.Kid)) {
            throw new InvalidOperationException("The generated key requires a key id.");
        }

        try {
            using var material = generated.ToInlineKeyMaterial();
            switch (material?.Material) {
                case SecurityKeyMaterial.RsaKey { Key: { KeySize: >= 2048 } rsa }:
                    if (usage == SecurityConstants.Usages.Signing) {
                        rsa.SignData("rotation"u8, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                        return;
                    }
                    if (usage == SecurityConstants.Usages.Encryption) {
                        var padding = RSAEncryptionPadding.OaepSHA1;
                        rsa.Decrypt(rsa.Encrypt("rotation"u8, padding), padding);
                        return;
                    }
                    break;
                case SecurityKeyMaterial.EcKey { Key: var ec } when usage == SecurityConstants.Usages.Signing:
                    var (curve, hash) = algorithm switch {
                        SecurityConstants.Algorithms.P256 => (ECCurve.NamedCurves.nistP256, HashAlgorithmName.SHA256),
                        SecurityConstants.Algorithms.P384 => (ECCurve.NamedCurves.nistP384, HashAlgorithmName.SHA384),
                        SecurityConstants.Algorithms.P521 => (ECCurve.NamedCurves.nistP521, HashAlgorithmName.SHA512),
                        _ => default,
                    };
                    if (hash != default && ec.ExportParameters(false).Curve.Oid.Value == curve.Oid.Value) {
                        ec.SignData("rotation"u8, hash);
                        return;
                    }
                    break;
                case SecurityKeyMaterial.JwkJson { Json: var json } when usage is SecurityConstants.Usages.Signing or SecurityConstants.Usages.Encryption:
                    using (var document = JsonDocument.Parse(json)) {
                        if (document.RootElement.ValueKind == JsonValueKind.Object
                         && document.RootElement.TryGetProperty("kty", out var kty)
                         && kty.ValueKind == JsonValueKind.String
                         && !string.IsNullOrWhiteSpace(kty.GetString())) {
                            return;
                        }
                    }
                    break;
                case SecurityKeyMaterial.Symmetric { Key.Length: >= 32 } when usage == SecurityConstants.Usages.Signing && algorithm is "HS256" or SecurityConstants.Algorithms.HmacSha256:
                case SecurityKeyMaterial.Symmetric { Key.Length: >= 48 } when usage == SecurityConstants.Usages.Signing && algorithm == "HS384":
                case SecurityKeyMaterial.Symmetric { Key.Length: >= 64 } when usage == SecurityConstants.Usages.Signing && algorithm == "HS512":
                case SecurityKeyMaterial.Symmetric { Key.Length: 16 } when usage == SecurityConstants.Usages.Encryption && algorithm == "A128KW":
                case SecurityKeyMaterial.Symmetric { Key.Length: 24 } when usage == SecurityConstants.Usages.Encryption && algorithm == "A192KW":
                case SecurityKeyMaterial.Symmetric { Key.Length: 32 } when usage == SecurityConstants.Usages.Encryption && algorithm == "A256KW":
                    return;
            }
        } catch (Exception error) when (error is CryptographicException or NotSupportedException or JsonException) {
            throw new InvalidOperationException("The generated key cannot serve the requested slot.", error);
        }

        throw new InvalidOperationException("The generated key cannot serve the requested slot.");
    }

    private static async Task RequireApplied(Task<MutationResult> update) {
        if (await update != MutationResult.Applied) {
            throw new InvalidOperationException("The security key transition was not staged.");
        }
    }
}
