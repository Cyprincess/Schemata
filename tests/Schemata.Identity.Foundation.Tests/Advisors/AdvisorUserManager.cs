using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;

namespace Schemata.Identity.Foundation.Tests.Advisors;

internal static class AdvisorUserManager
{
    internal static readonly ClaimsPrincipal Anonymous = new();

    internal static readonly ClaimsPrincipal Alice = new(
        new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "42")], "test"));

    internal static SchemataUserManager<SchemataUser> Create(SchemataUser user) {
        var manager = new Mock<SchemataUserManager<SchemataUser>>(MockBehavior.Loose,
            Mock.Of<IServiceProvider>(), Mock.Of<IUserStore<SchemataUser>>(), Options.Create(new IdentityOptions()),
            Mock.Of<IPasswordHasher<SchemataUser>>(), Array.Empty<IUserValidator<SchemataUser>>(),
            Array.Empty<IPasswordValidator<SchemataUser>>(), Mock.Of<ILookupNormalizer>(),
            new IdentityErrorDescriber(), NullLogger<SchemataUserManager<SchemataUser>>.Instance);
        manager.Setup(value => value.GetUserAsync(Anonymous)).ReturnsAsync((SchemataUser?)null);
        manager.Setup(value => value.GetUserAsync(Alice)).ReturnsAsync(user);
        return manager.Object;
    }
}
