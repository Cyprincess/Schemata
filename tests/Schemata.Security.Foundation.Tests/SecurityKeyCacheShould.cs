using System;
using System.Security.Cryptography;
using Schemata.Security.Foundation.Services;
using Schemata.Security.Skeleton.Entities;
using Xunit;

namespace Schemata.Security.Foundation.Tests;

public class SecurityKeyCacheShould
{
    [Fact]
    public void Rotation_Keeps_Outstanding_Borrowers_Alive() {
        using var cache = new SecurityKeyCache();
        var row = new SchemataSecurity { Uid = Guid.NewGuid(), Timestamp = Guid.NewGuid(), Value = "first" };
        using var first = cache.Borrow(row, () => RSA.Create(2048))!;
        using var shared = cache.Borrow(row, () => RSA.Create(2048))!;
        Assert.Same(first.Material, shared.Material);

        row.Timestamp = Guid.NewGuid();
        row.Value = "second";
        using var next = cache.Borrow(row, () => RSA.Create(3072))!;
        Assert.Equal(3072, next.Material.KeySize);
        first.Dispose();
        Assert.Equal(2048, shared.Material.ExportParameters(false).Modulus!.Length * 8);
        shared.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Material.ExportParameters(false));
    }

    [Fact]
    public void Removing_A_Key_From_The_Current_Set_Releases_Its_Last_Lease() {
        using var cache = new SecurityKeyCache();
        var row = new SchemataSecurity { Parent = "issuer", Usage = "signing", Value = "material" };
        using var active = cache.Borrow(row, () => RSA.Create(2048))!;
        cache.Retain<SchemataSecurity>("issuer", "signing", []);
        Assert.NotEmpty(active.Material.ExportParameters(false).Modulus!);
        active.Dispose();
        Assert.Throws<ObjectDisposedException>(() => active.Material.ExportParameters(false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Removing_One_Material_Retires_It_Even_When_Another_Row_Has_The_Same_Stamps(bool stamped) {
        using var cache = new SecurityKeyCache();
        var removed = new SchemataSecurity {
            Parent = "issuer", Usage = "signing", Value = "removed",
            Uid = stamped ? Guid.NewGuid() : Guid.Empty, Timestamp = stamped ? Guid.NewGuid() : Guid.Empty,
        };
        var retained = new SchemataSecurity {
            Parent = removed.Parent, Usage = removed.Usage, Value = "retained",
            Uid = removed.Uid, Timestamp = removed.Timestamp,
        };
        using var departing = cache.Borrow(removed, () => RSA.Create(2048))!;
        using var staying = cache.Borrow(retained, () => RSA.Create(2048))!;

        cache.Retain<SchemataSecurity>("issuer", "signing", [retained]);
        Assert.NotEmpty(departing.Material.ExportParameters(false).Modulus!);
        departing.Dispose();
        Assert.Throws<ObjectDisposedException>(() => departing.Material.ExportParameters(false));
        using var next = cache.Borrow(retained, () => RSA.Create(2048))!;
        Assert.Same(staying.Material, next.Material);
    }

    [Fact]
    public void Different_Material_With_Unset_Identity_Does_Not_Share_And_Failed_Imports_Can_Retry() {
        using var cache = new SecurityKeyCache();
        var first = new SchemataSecurity { Value = "first" };
        var second = new SchemataSecurity { Value = "second" };
        using var borrowed = cache.Borrow(first, () => RSA.Create(2048))!;
        Assert.Throws<CryptographicException>(() => cache.Borrow<RSA>(second, () => throw new CryptographicException()));
        using var recovered = cache.Borrow(second, () => RSA.Create(3072))!;
        Assert.Equal(3072, recovered.Material.KeySize);
        Assert.NotEqual(borrowed.Material.KeySize, recovered.Material.KeySize);
    }
}
