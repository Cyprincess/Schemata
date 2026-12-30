using System;
using Schemata.Abstractions.Exceptions;
using Schemata.Identity.Foundation.Services;
using Schemata.Identity.Skeleton;
using Schemata.Identity.Skeleton.Models;
using Schemata.Identity.Skeleton.Services;
using Xunit;

namespace Schemata.Identity.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class UserAliasResolverShould
{
    [Fact]
    public void Disabled_Registration_Preserves_Username_And_Contacts() {
        var resolver = Resolver(UserNameAliasMode.Disabled);
        var request = new RegisterRequest {
            Username = "Alice", EmailAddress = "alice@example.com", PhoneNumber = "+14155550123", Password = "password",
        };

        var selected = resolver.ResolveRegistration(request);

        Assert.Equal(UserAliasType.UserName, selected.Type);
        Assert.Equal("Alice", selected.Value);
        Assert.Equal("Alice", selected.RegistrationName);
        Assert.Equal("alice@example.com", request.EmailAddress);
        Assert.Equal("+14155550123", request.PhoneNumber);
    }

    [Theory]
    [InlineData("email")]
    [InlineData("phone")]
    [InlineData("split-phone")]
    [InlineData("type")]
    public void Disabled_Login_Rejects_Alternate_Key_Fields(string field) {
        var resolver = Resolver(UserNameAliasMode.Disabled);
        var request = new LoginRequest { Username = "alice", Password = "password" };
        switch (field) {
            case "email": request.EmailAddress = "alice@example.com"; break;
            case "phone": request.PhoneNumber = "+14155550123"; break;
            case "split-phone": request.PhoneRegion = "+1"; request.PhoneNumber = "4155550123"; break;
            default: request.UsernameType = "user-name"; break;
        }

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(request));
    }

    [Fact]
    public void Disabled_Login_Requires_Username() {
        var resolver = Resolver(UserNameAliasMode.Disabled);

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(new LoginRequest { Password = "password" }));
    }

    [Fact]
    public void Enabled_Prefers_Username_When_Contacts_Are_Present() {
        var resolver = Resolver(UserNameAliasMode.Enabled);
        var request = new LoginRequest {
            Username = "alice", EmailAddress = "alice@example.com", PhoneNumber = "+14155550123", Password = "password",
        };

        var selected = resolver.ResolveLogin(request);

        Assert.Equal(UserAliasType.UserName, selected.Type);
        Assert.Equal("alice", selected.Value);
    }

    [Fact]
    public void Enabled_Registration_Uses_Omitted_Username_Email_Alias() {
        var resolver = Resolver(UserNameAliasMode.Enabled);
        var request = new RegisterRequest { EmailAddress = "alice@example.com", Password = "password" };

        var selected = resolver.ResolveRegistration(request);

        Assert.Equal(UserAliasType.Email, selected.Type);
        Assert.Equal("alice@example.com", selected.Value);
        Assert.Equal("alice@example.com", selected.RegistrationName);
    }

    [Fact]
    public void Split_Phone_Registration_Assembles_E164_For_The_Manager() {
        var resolver = Resolver(UserNameAliasMode.Enabled);
        var request = new RegisterRequest { PhoneRegion = "+44", PhoneNumber = "1234567890123", Password = "password" };

        var selected = resolver.ResolveRegistration(request);

        Assert.Equal(UserAliasType.PhoneNumber, selected.Type);
        Assert.Equal("+441234567890123", selected.Value);
        Assert.Equal("+441234567890123", selected.RegistrationName);
        Assert.Equal("+441234567890123", request.PhoneNumber);
    }

    [Theory]
    [InlineData("user-name", UserAliasType.UserName, "alice")]
    [InlineData("email", UserAliasType.Email, "alice@example.com")]
    [InlineData("phone-number", UserAliasType.PhoneNumber, "+14155550123")]
    public void Explicit_Selects_Only_The_Declared_Key(string type, UserAliasType expectedType, string expected) {
        var resolver = Resolver(UserNameAliasMode.Explicit);
        var request = new LoginRequest {
            Username = "alice", EmailAddress = "alice@example.com", PhoneNumber = "+14155550123",
            UsernameType = type, Password = "password",
        };

        var selected = resolver.ResolveLogin(request);

        Assert.Equal(expectedType, selected.Type);
        Assert.Equal(expected, selected.Value);
    }

    [Fact]
    public void Explicit_Registration_Allows_Unselected_Contact_Values() {
        var resolver = Resolver(UserNameAliasMode.Explicit);
        var request = new RegisterRequest {
            Username = "alice", UsernameType = "user-name", EmailAddress = "alice@example.com",
            PhoneRegion = "1", PhoneNumber = "4155550123", Password = "password",
        };

        var selected = resolver.ResolveRegistration(request);

        Assert.Equal("alice", selected.RegistrationName);
        Assert.Equal("+14155550123", request.PhoneNumber);
    }

    [Fact]
    public void Enabled_Rejects_Multiple_Automatic_Candidates() {
        var resolver = Resolver(UserNameAliasMode.Enabled);
        var request = new LoginRequest {
            EmailAddress = "alice@example.com", PhoneNumber = "+14155550123", Password = "password",
        };

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(request));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public void Explicit_Rejects_Missing_Or_Unknown_Type(string? type) {
        var resolver = Resolver(UserNameAliasMode.Explicit);

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(new LoginRequest {
            Username = "alice", UsernameType = type, Password = "password",
        }));
    }

    [Theory]
    [InlineData("user-name")]
    [InlineData("email")]
    [InlineData("phone-number")]
    public void Explicit_Rejects_Missing_Selected_Value(string type) {
        var resolver = Resolver(UserNameAliasMode.Explicit);

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(new LoginRequest {
            UsernameType = type, Password = "password",
        }));
    }

    [Theory]
    [InlineData(UserNameAliasMode.Disabled)]
    [InlineData(UserNameAliasMode.Enabled)]
    public void Username_Type_Is_Rejected_Outside_Explicit_Mode(UserNameAliasMode mode) {
        var resolver = Resolver(mode);

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(new LoginRequest {
            Username = "alice", UsernameType = "user-name", Password = "password",
        }));
    }

    [Theory]
    [InlineData(UserNameAliasMode.Enabled)]
    [InlineData(UserNameAliasMode.Explicit)]
    public void Full_And_Split_Phone_Forms_Are_Rejected_As_Ambiguous(UserNameAliasMode mode) {
        var resolver = Resolver(mode);
        var request = new LoginRequest {
            Username = "alice", UsernameType = mode == UserNameAliasMode.Explicit ? "user-name" : null,
            PhoneRegion = "+1", PhoneNumber = "+14155550123", Password = "password",
        };

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(request));
    }

    [Fact]
    public void Split_Phone_Requires_Its_National_Number() {
        var resolver = Resolver(UserNameAliasMode.Enabled);

        Assert.Throws<ValidationException>(() => resolver.ResolveLogin(new LoginRequest {
            PhoneRegion = "+1", Password = "password",
        }));
    }

    private static IUserAliasResolver Resolver(UserNameAliasMode mode) {
        return mode switch {
            UserNameAliasMode.Disabled => new DisabledUserAliasResolver(),
            UserNameAliasMode.Enabled  => new EnabledUserAliasResolver(),
            UserNameAliasMode.Explicit => new ExplicitUserAliasResolver(),
            var _                      => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
        };
    }
}

