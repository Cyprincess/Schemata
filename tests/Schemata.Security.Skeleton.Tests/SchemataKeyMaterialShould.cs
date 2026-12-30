using System;
using System.Security.Cryptography;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Security.Skeleton.Tests;

public sealed class SchemataKeyMaterialShould
{
    [Fact]
    public void Disposing_Material_Releases_Its_Rsa_Key() {
        var key = new TrackedRsa();
        var material = new SchemataKeyMaterial(new(), new SecurityKeyMaterial.RsaKey(key));

        material.Dispose();

        Assert.True(key.Disposed);
    }

    [Fact]
    public void Disposing_Material_Releases_Its_Ec_Key() {
        var key = new TrackedEcdsa();
        var material = new SchemataKeyMaterial(new(), new SecurityKeyMaterial.EcKey(key));

        material.Dispose();

        Assert.True(key.Disposed);
    }

    private sealed class TrackedRsa : RSA
    {
        public bool Disposed { get; private set; }

        public override RSAParameters ExportParameters(bool includePrivateParameters) => throw new NotSupportedException();

        public override void ImportParameters(RSAParameters parameters) => throw new NotSupportedException();

        protected override void Dispose(bool disposing) {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TrackedEcdsa : ECDsa
    {
        public bool Disposed { get; private set; }

        public override byte[] SignHash(byte[] hash) => throw new NotSupportedException();

        public override bool VerifyHash(byte[] hash, byte[] signature) => throw new NotSupportedException();

        protected override void Dispose(bool disposing) {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
