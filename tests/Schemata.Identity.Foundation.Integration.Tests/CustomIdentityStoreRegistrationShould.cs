using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Abstractions.Entities;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.Repository;
using Schemata.Identity.Skeleton.Entities;
using Xunit;
using IdentityRoleStore = Schemata.Identity.Skeleton.Stores.SchemataRoleStore<Schemata.Identity.Skeleton.Entities.SchemataRole, Schemata.Identity.Skeleton.Entities.SchemataRoleClaim, Schemata.Identity.Skeleton.Entities.SchemataUserRole>;
using IdentityUserStore = Schemata.Identity.Skeleton.Stores.SchemataUserStore<Schemata.Identity.Skeleton.Entities.SchemataUser, Schemata.Identity.Skeleton.Entities.SchemataRole, Schemata.Identity.Skeleton.Entities.SchemataUserClaim, Schemata.Identity.Skeleton.Entities.SchemataUserRole, Schemata.Identity.Skeleton.Entities.SchemataUserLogin, Schemata.Identity.Skeleton.Entities.SchemataUserToken, Schemata.Identity.Skeleton.Entities.SchemataRoleClaim>;

namespace Schemata.Identity.Foundation.Integration.Tests;

public sealed class CustomIdentityStoreRegistrationShould
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Custom_Store_Overload_Uses_The_Host_Mutation_Or_Cascades_BuiltIn_Relations(bool hostMutation) {
        var user = new SchemataUser { Uid = Guid.NewGuid(), Name = "alice", CanonicalName = "users/alice", UserName = "alice" };
        var role = new SchemataRole { Uid = Guid.NewGuid(), Name = "reader", CanonicalName = "roles/reader", DisplayName = "reader" };
        var userClaim = new SchemataUserClaim { Uid = Guid.NewGuid(), UserId = "users/alice", ClaimType = "feature", ClaimValue = "read" };
        var roleClaim = new SchemataRoleClaim { Uid = Guid.NewGuid(), RoleId = "roles/reader", ClaimType = "feature", ClaimValue = "read" };
        var otherUser = new SchemataUser { Uid = Guid.NewGuid(), Name = "bob", CanonicalName = "users/bob", UserName = "bob" };
        var otherRole = new SchemataRole { Uid = Guid.NewGuid(), Name = "editor", CanonicalName = "roles/editor", DisplayName = "editor" };
        var userMembership = new SchemataUserRole { UserId = "users/alice", RoleId = "roles/editor" };
        var roleMembership = new SchemataUserRole { UserId = "users/bob", RoleId = "roles/reader" };
        var login = new SchemataUserLogin { UserId = "users/alice", LoginProvider = "host", ProviderKey = "alice-key" };
        var token = new SchemataUserToken { UserId = "users/alice", LoginProvider = "host", Name = "refresh" };
        var userOwner = new Mock<IResourceMutation<SchemataUser>>(MockBehavior.Strict);
        var roleOwner = new Mock<IResourceMutation<SchemataRole>>(MockBehavior.Strict);
        userOwner.Setup(owner => owner.DeleteAsync(It.Is<SchemataUser>(row => row.Uid == user.Uid && row.CanonicalName == user.CanonicalName),
            It.Is<IUnitOfWork>(transaction => transaction != null), Operations.Delete, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MutationResult.NoWrite);
        roleOwner.Setup(owner => owner.DeleteAsync(It.Is<SchemataRole>(row => row.Uid == role.Uid && row.CanonicalName == role.CanonicalName),
            It.Is<IUnitOfWork>(transaction => transaction != null), Operations.Delete, It.IsAny<CancellationToken>()))
            .ReturnsAsync(MutationResult.NoWrite);
        await using var connection = await OpenAsync();
        await using var app = Build(connection, customStore: true, services => {
            if (hostMutation) {
                services.AddScoped(_ => userOwner.Object);
                services.AddScoped(_ => roleOwner.Object);
            }
        });
        using (var scope = app.Services.CreateScope()) {
            var context = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            context.AddRange(user, role, otherUser, otherRole, userClaim, roleClaim, userMembership, roleMembership, login, token);
            await context.SaveChangesAsync();
        }

        using (var scope = app.Services.CreateScope()) {
            var users = scope.ServiceProvider.GetRequiredService<IUserStore<SchemataUser>>();
            var roles = scope.ServiceProvider.GetRequiredService<IRoleStore<SchemataRole>>();
            var storedUser = await users.FindByIdAsync(user.Uid.ToString(), CancellationToken.None);
            var storedRole = await roles.FindByIdAsync(role.Uid.ToString(), CancellationToken.None);
            Assert.NotNull(storedUser);
            Assert.NotNull(storedRole);
            Assert.Equal(!hostMutation, (await users.DeleteAsync(storedUser, CancellationToken.None)).Succeeded);
            Assert.Equal(!hostMutation, (await roles.DeleteAsync(storedRole, CancellationToken.None)).Succeeded);
        }
        using var read = app.Services.CreateScope();
        var fresh = read.ServiceProvider.GetRequiredService<IdentityDbContext>();
        Assert.Equal(hostMutation, await fresh.Users.AnyAsync(row => row.CanonicalName == "users/alice"));
        Assert.Equal(hostMutation, await fresh.Roles.AnyAsync(row => row.CanonicalName == "roles/reader"));
        Assert.Equal(hostMutation, await fresh.UserClaims.AnyAsync(row => row.UserId == "users/alice"));
        Assert.Equal(hostMutation, await fresh.RoleClaims.AnyAsync(row => row.RoleId == "roles/reader"));
        Assert.Equal(hostMutation, await fresh.UserRoles.AnyAsync(row => row.UserId == "users/alice" && row.RoleId == "roles/editor"));
        Assert.Equal(hostMutation, await fresh.UserRoles.AnyAsync(row => row.UserId == "users/bob" && row.RoleId == "roles/reader"));
        Assert.Equal(hostMutation, await fresh.UserLogins.AnyAsync(row => row.UserId == "users/alice" && row.ProviderKey == "alice-key"));
        Assert.Equal(hostMutation, await fresh.UserTokens.AnyAsync(row => row.UserId == "users/alice" && row.Name == "refresh"));
        if (hostMutation) {
            userOwner.Verify(owner => owner.DeleteAsync(It.Is<SchemataUser>(row => row.Uid == user.Uid && row.CanonicalName == user.CanonicalName),
                It.Is<IUnitOfWork>(transaction => transaction != null), Operations.Delete, It.IsAny<CancellationToken>()), Times.Once);
            roleOwner.Verify(owner => owner.DeleteAsync(It.Is<SchemataRole>(row => row.Uid == role.Uid && row.CanonicalName == role.CanonicalName),
                It.Is<IUnitOfWork>(transaction => transaction != null), Operations.Delete, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, null, "HOST_POLICY")]
    [InlineData(false, "alice@example.com", null)]
    [InlineData(false, "invalid-email", nameof(IdentityErrorDescriber.InvalidEmail))]
    [InlineData(true, "invalid-email", null)]
    [InlineData(true, "alice@example.com", "HOST_POLICY")]
    public async Task User_Creation_Applies_The_Precis_Default_Or_The_Host_Validator(
        bool hostValidator, string? email, string? expectedError
    ) {
        var user = new SchemataUser {
            Uid = Guid.NewGuid(), Name = "alice", UserName = "Álice", Email = email,
        };
        var validator = new Mock<IUserValidator<SchemataUser>>(MockBehavior.Strict);
        validator.Setup(item => item.ValidateAsync(It.IsAny<UserManager<SchemataUser>>(), user))
                 .ReturnsAsync(email == "invalid-email"
                     ? IdentityResult.Success
                     : IdentityResult.Failed(new IdentityError { Code = "HOST_POLICY", Description = "Rejected by the application." }));
        await using var connection = await OpenAsync();
        await using var app = Build(connection, customStore: false, services => {
            if (email is not null) {
                services.Configure<IdentityOptions>(options => options.User.RequireUniqueEmail = true);
            }

            if (hostValidator) services.AddScoped(_ => validator.Object);
        });
        using (var scope = app.Services.CreateScope()) {
            var manager = scope.ServiceProvider.GetRequiredService<UserManager<SchemataUser>>();
            var result = await manager.CreateAsync(user);
            if (expectedError is null) {
                Assert.True(result.Succeeded, string.Join(", ", result.Errors.Select(error => error.Code)));
            } else {
                Assert.False(result.Succeeded);
                Assert.Equal(expectedError, Assert.Single(result.Errors).Code);
            }
        }
        using var read = app.Services.CreateScope();
        var context = read.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var persisted = await context.Users.SingleOrDefaultAsync(row => row.Uid == user.Uid);
        if (expectedError is null) {
            Assert.NotNull(persisted);
            Assert.Equal("Álice", persisted.UserName);
            Assert.Equal("álice", persisted.NormalizedUserName);
            Assert.Equal(email, persisted.Email);
        } else {
            Assert.Null(persisted);
        }
    }

    private static async Task<SqliteConnection> OpenAsync() {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static WebApplication Build(SqliteConnection connection, bool customStore, Action<IServiceCollection> configure) {
        var builder = WebApplication.CreateBuilder();
        builder.UseSchemata(schema => {
            var services = schema.Services;
            configure(services);
            services.AddDbContextFactory<IdentityDbContext>(options => options.UseSqlite(connection).ReplaceService<IModelCustomizer, SchemataModelCustomizer>());
            services.AddRepository<SchemataUser, EfCoreRepository<IdentityDbContext, SchemataUser>>();
            services.AddRepository<SchemataRole, EfCoreRepository<IdentityDbContext, SchemataRole>>();
            services.AddRepository<SchemataUserClaim, EfCoreRepository<IdentityDbContext, SchemataUserClaim>>();
            services.AddRepository<SchemataUserRole, EfCoreRepository<IdentityDbContext, SchemataUserRole>>();
            services.AddRepository<SchemataUserLogin, EfCoreRepository<IdentityDbContext, SchemataUserLogin>>();
            services.AddRepository<SchemataUserToken, EfCoreRepository<IdentityDbContext, SchemataUserToken>>();
            services.AddRepository<SchemataRoleClaim, EfCoreRepository<IdentityDbContext, SchemataRoleClaim>>();
            if (customStore) {
                schema.UseIdentity<SchemataUser, SchemataRole, IdentityUserStore, IdentityRoleStore>();
            } else {
                schema.UseIdentity();
            }
        });
        var app = builder.Build();
        using var scope = app.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<IdentityDbContext>().Database.EnsureCreated();
        return app;
    }
}
