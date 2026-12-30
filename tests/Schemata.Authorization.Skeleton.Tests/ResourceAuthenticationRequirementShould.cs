using System;
using Schemata.Authorization.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Skeleton.Tests;

public sealed class ResourceAuthenticationRequirementShould
{
    private const string Password = "urn:example:password";
    private const string Multifactor = "urn:example:mfa";

    private static readonly DateTimeOffset Anchor = new(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);
    private static readonly ResourceAuthenticationRequirement Requirement = new([Multifactor], TimeSpan.FromSeconds(300));

    [Fact]
    public void Accept_Evidence_At_The_Max_Age_Boundary() {
        var authTime = Anchor.AddSeconds(-300).ToUnixTimeSeconds();

        Assert.True(Requirement.IsSatisfiedBy(Multifactor, authTime, Anchor));
    }

    [Fact]
    public void Reject_A_Different_Authentication_Class() {
        var authTime = Anchor.AddMinutes(-1).ToUnixTimeSeconds();

        Assert.False(Requirement.IsSatisfiedBy(Password, authTime, Anchor));
    }

    [Fact]
    public void Reject_Authentication_Older_Than_Max_Age() {
        var authTime = Anchor.AddSeconds(-301).ToUnixTimeSeconds();

        Assert.False(Requirement.IsSatisfiedBy(Multifactor, authTime, Anchor));
    }

    [Fact]
    public void Reject_Missing_Or_Future_Authentication_Time() {
        var future = Anchor.AddSeconds(1).ToUnixTimeSeconds();

        Assert.False(Requirement.IsSatisfiedBy(Multifactor, null, Anchor));
        Assert.False(Requirement.IsSatisfiedBy(Multifactor, future, Anchor));
    }
}
