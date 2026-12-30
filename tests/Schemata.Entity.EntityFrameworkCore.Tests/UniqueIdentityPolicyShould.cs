using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Errors;
using Xunit;

namespace Schemata.Entity.EntityFrameworkCore.Tests;

public class UniqueIdentityPolicyShould
{
    [Fact]
    public void Single_Confirmed_Candidate_Exposes_Its_Canonical_Name() {
        var uid  = Guid.NewGuid();
        var name = $"courses/{uid:n}";

        var ex = EfCoreUnitOfWork<DbContext>.ClassifyUniqueIdentity(
            new object?[] { new CourseIdentity { Uid = uid, CanonicalName = name } });

        var info = Assert.Single(ex.Details ?? [], d => d is ResourceInfoDetail);
        Assert.Equal(name, ((ResourceInfoDetail)info).ResourceName);
    }

    [Fact]
    public void Single_Candidate_Without_Canonical_Name_Exposes_Type_Only() {
        var ex = EfCoreUnitOfWork<DbContext>.ClassifyUniqueIdentity(
            new object?[] { new CourseIdentity { Uid = Guid.NewGuid() } });

        var info = Assert.Single((ex.Details ?? []).OfType<ResourceInfoDetail>());
        Assert.Equal("Course", info.ResourceType);
        Assert.Null(info.ResourceName);
    }

    [Fact]
    public void Multiple_Candidates_Expose_No_Guessed_Identity() {
        var ex = EfCoreUnitOfWork<DbContext>.ClassifyUniqueIdentity(new object?[] {
            new CourseIdentity { Uid = Guid.NewGuid(), CanonicalName = "courses/one" },
            new CourseIdentity { Uid = Guid.NewGuid(), CanonicalName = "courses/two" },
        });

        Assert.DoesNotContain(ex.Details ?? [], d => d is ResourceInfoDetail);
    }

    [Fact]
    public void Zero_Candidates_Expose_No_Identity() {
        var ex = EfCoreUnitOfWork<DbContext>.ClassifyUniqueIdentity(Array.Empty<object?>());

        Assert.DoesNotContain(ex.Details ?? [], d => d is ResourceInfoDetail);
    }

    [Fact]
    public void Single_Null_Candidate_Exposes_No_Identity() {
        var ex = EfCoreUnitOfWork<DbContext>.ClassifyUniqueIdentity(new object?[] { null });

        Assert.DoesNotContain(ex.Details ?? [], d => d is ResourceInfoDetail);
    }

    [CanonicalName("courses/{course}")]
    private sealed class CourseIdentity : ICanonicalName, IIdentifier
    {
        public Guid Uid { get; set; }
        public string? Name { get; set; }
        public string? CanonicalName { get; set; }
    }
}
