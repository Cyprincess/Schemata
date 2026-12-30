using System;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation;

internal sealed class PushBindingProtection(IDataProtectionProvider provider)
{
    public string ProtectBinding(SchemataPushSubscription row, PushBindingMaterial material) =>
        ForRow(PushConstants.BindingProtectionPurpose, row).Protect(JsonSerializer.Serialize(material));

    public PushBindingMaterial? ReadBinding(SchemataPushSubscription row) {
        if (row.ProtectedBinding is not { } payload) return null;
        try {
            return JsonSerializer.Deserialize<PushBindingMaterial>(ForRow(PushConstants.BindingProtectionPurpose, row).Unprotect(payload));
        } catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException) {
            return null;
        }
    }

    public string ProtectState(SchemataPushSubscription row, string state) =>
        ForRow(PushConstants.StateProtectionPurpose, row).Protect(state);

    public string? ReadState(SchemataPushSubscription row) =>
        row.ProtectedState is { } state ? ForRow(PushConstants.StateProtectionPurpose, row).Unprotect(state) : null;

    public string ProtectRequest<T>(string contract, T input, params string[] identifiers) =>
        provider.CreateProtector(PushConstants.RequestProtectionPurpose, contract).CreateProtector(identifiers)
                .Protect(JsonSerializer.Serialize(input));

    public T? ReadRequest<T>(string contract, string payload, params string[] identifiers) =>
        JsonSerializer.Deserialize<T>(provider.CreateProtector(PushConstants.RequestProtectionPurpose, contract)
                                              .CreateProtector(identifiers).Unprotect(payload));

    private IDataProtector ForRow(string purpose, SchemataPushSubscription row) =>
        provider.CreateProtector(purpose, row.Owner ?? string.Empty, row.Provider ?? string.Empty,
            row.ProviderKey ?? string.Empty, row.CanonicalName ?? string.Empty, row.BindingVersion.ToString("N"));
}
