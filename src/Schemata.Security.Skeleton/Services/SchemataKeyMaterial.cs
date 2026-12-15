using System;
using System.Security.Cryptography;
using Schemata.Security.Skeleton.Entities;

namespace Schemata.Security.Skeleton.Services;

/// <summary>A stored security row paired with its loaded, domain-neutral key material.</summary>
/// <param name="Security">The stored row the material was loaded from.</param>
/// <param name="Material">The loaded material.</param>
/// <remarks>Asymmetric keys are freshly imported on every load; the caller owns the returned
/// <see cref="RSA" /> / <see cref="ECDsa" /> instances and must dispose them unless it transfers
/// ownership into a lease.</remarks>
public sealed record SchemataKeyMaterial(SchemataSecurity Security, SecurityKeyMaterial Material) : IDisposable
{
    /// <inheritdoc />
    public void Dispose() {
        switch (Material) {
            case SecurityKeyMaterial.RsaKey rsa:
                rsa.Key.Dispose();
                break;
            case SecurityKeyMaterial.EcKey ec:
                ec.Key.Dispose();
                break;
        }
    }
}