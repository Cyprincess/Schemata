using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Resource.Foundation.Linking;
using Schemata.Resource.Foundation.Models;
using Xunit;

namespace Schemata.Resource.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class ResourceLinkPolicyShould
{
    [Fact]
    public void Paging_Adapter_Preserves_Protected_Continuation_Fields() {
        var protection = new EphemeralDataProtectionProvider();
        var protector = protection.CreateProtector(PageToken.ProtectionPurpose);
        var original = new PageToken {
            Collection = "example:Example.Student",
            Filter = "full_name=one", Language = "aip", Parent = "schools/one", OrderBy = "name desc",
            Caller = new ProtectedContinuationCaller(true, "test", "users/one", null),
            ShowDeleted = true, PageSize = 7, Skip = 14,
        };
        var policy = new ResourceLinkPolicy(protection, Options.Create(new SchemataResourceOptions()));
        var basis = policy.ReadPage(original.ToString(protector));
        Assert.NotNull(basis);
        Assert.Equal((7, 14), (basis.PageSize, basis.Skip));

        var first = PageToken.FromString(policy.WritePage(basis, 0), protector);

        Assert.NotNull(first);
        Assert.Equal(0, first.Skip);
        Assert.Equal(7, first.PageSize);
        Assert.Equal(original.Filter, first.Filter);
        Assert.Equal(original.Language, first.Language);
        Assert.Equal(original.Parent, first.Parent);
        Assert.Equal(original.OrderBy, first.OrderBy);
        Assert.Equal(original.ShowDeleted, first.ShowDeleted);
        Assert.Equal(original.Caller, first.Caller);
        Assert.Equal("example:Example.Student", first.Collection);
    }
}
