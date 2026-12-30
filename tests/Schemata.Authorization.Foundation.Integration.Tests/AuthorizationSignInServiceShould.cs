using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Abstractions.Resource;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Integration.Tests.Fixtures;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Tests;
using Schemata.Common;
using Schemata.Core.Building;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Entity.LinqToDB;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Security.Foundation.Stores;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;

namespace Schemata.Authorization.Foundation.Integration.Tests;

[Trait("Layer", "Integration")]
public class AuthorizationSignInServiceShould
{
    private const string Code = "redeemed-code";
    private const string Subject = "users/u-1";
    private const string Application = "applications/client-1";
    private const string Authorization = "authorizations/grant-1";
    private const string DeviceSecret = "device-secret";
    private const string CallbackSession = "sid-callback";

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Publish_The_Actual_Code_Outcome_In_The_Selected_Token_Store(bool revoked, bool refresh, bool device) {
        await using var fixture = await PublicationHost.CreateAsync(revoked, refresh);
        var result = await fixture.IssueAsync(refresh, device);
        var response = Assert.IsType<TokenResponse>(result.Token);

        await using var scope = fixture.Storage.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        var expectedStatus = revoked ? TokenStatuses.Revoked : TokenStatuses.Valid;
        Assert.Equal(revoked ? TokenStatuses.Revoked : TokenStatuses.Redeemed,
            (await store.FindByReferenceIdAsync(Code))?.Status);
        Assert.Equal(expectedStatus, (await store.FindByReferenceIdAsync(response.AccessToken))?.Status);
        Assert.Equal(device ? TokenStatuses.Revoked : null, (await store.FindByReferenceIdAsync(DeviceSecret))?.Status);
        if (refresh) {
            Assert.NotNull(response.RefreshToken);
            var token = await store.FindByReferenceIdAsync(response.RefreshToken);
            Assert.NotNull(token);
            Assert.Equal(expectedStatus, token.Status);
            Assert.NotNull(token.Family);
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
            var marker = await repository.SingleOrDefaultAsync(
                q => q.Where(t => t.FamilyKey == token.Family && t.Type == SecurityConstants.TokenTypes.Family));
            Assert.Equal(revoked ? SecurityConstants.Statuses.FamilyInvalidated : SecurityConstants.Statuses.FamilyActive, marker?.Status);
            Assert.Equal(!revoked, await store.IsFamilyActiveAsync(token.Family));
        } else {
            Assert.Null(response.RefreshToken);
        }

        if (revoked && (device || refresh)) {
            var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
            var issued = await repository.ListAsync(
                q => q.Where(t => t.Parent == Subject && t.Type != TokenTypes.AuthorizationCode)).ToListAsync();
            Assert.Equal(2, issued.Count);
            Assert.All(issued, token => Assert.Equal(TokenStatuses.Revoked, token.Status));
            Assert.Equal(response.AccessToken, Assert.Single(issued, t => t.Type == TokenTypes.AccessToken).ReferenceId);
            var second = Assert.Single(issued, t => t.Type == (device ? TokenTypes.DeviceSecret : TokenTypes.RefreshToken));
            Assert.Equal(device ? DeviceSecret : response.RefreshToken, second.ReferenceId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejected_Application_Publication_Leaves_No_Tokens_Or_Family(bool refresh) {
        var rejection = new FailedPreconditionException();
        await using var fixture = await PublicationHost.CreateAsync(true, refresh, rejection);

        Assert.Same(rejection, await Assert.ThrowsAsync<FailedPreconditionException>(() => fixture.IssueAsync(refresh, false)));

        await using var scope = fixture.Storage.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
        var remaining = await repository.ListAsync<SchemataToken>(null).ToListAsync();
        var code = Assert.Single(remaining);
        Assert.Equal(Code, code.ReferenceId);
        Assert.Equal(TokenStatuses.Revoked, code.Status);
    }

    [Fact]
    public async Task Hybrid_Callback_Rolls_Back_Atomically_When_Persistence_Fails() {
        await using var fixture = await PublicationHost.CreateAsync(null, false, veto: TokenTypes.AuthorizationCode);
        await Assert.ThrowsAsync<FailedPreconditionException>(() =>
            fixture.IssueCallbackAsync($"{ResponseTypes.Code} {ResponseTypes.Token}"));
        await using var scope = fixture.Storage.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
        Assert.Empty(await repository.ListAsync<SchemataToken>(null).ToListAsync());
    }

    [Fact]
    public async Task Complete_A_Credential_Free_Callback_And_Record_The_Session_Participant() {
        await using var fixture = await PublicationHost.CreateAsync(null, false);
        var result = await fixture.IssueCallbackAsync("none");

        Assert.NotNull(result.Callback);
        Assert.DoesNotContain(Parameters.Code, result.Callback.Parameters.Keys);
        Assert.DoesNotContain(Parameters.AccessToken, result.Callback.Parameters.Keys);
        await using var scope = fixture.Storage.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
        Assert.Equal(Application, Assert.Single(await store.ListParticipantsAsync(Subject, CallbackSession)));
    }

    [Theory]
    [InlineData(ResponseTypes.IdToken)]
    [InlineData("none")]
    public async Task Reject_A_Credential_Free_Callback_When_Participant_Publication_Fails(string responseType) {
        await using var fixture = await PublicationHost.CreateAsync(null, false, veto: SecurityConstants.TokenTypes.SessionParticipant);
        await Assert.ThrowsAsync<FailedPreconditionException>(() => fixture.IssueCallbackAsync(responseType));
        await using var scope = fixture.Storage.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
        Assert.Empty(await repository.ListAsync<SchemataToken>(null).ToListAsync());
    }

    [Theory]
    [InlineData(ResponseTypes.IdToken)]
    [InlineData("none")]
    public async Task Reject_A_Credential_Free_Callback_When_Participant_Commit_Fails(string responseType) {
        var failure = new AlreadyExistsException();
        await using var fixture = await PublicationHost.CreateAsync(null, false, commitFailure: failure);

        Assert.Same(failure, await Assert.ThrowsAsync<AlreadyExistsException>(() => fixture.IssueCallbackAsync(responseType)));

        await using var scope = fixture.Storage.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataToken>>();
        Assert.Empty(await repository.ListAsync<SchemataToken>(null).ToListAsync());
    }

    private sealed class PublicationHost(ServiceProvider storage, ServiceProvider host, string path) : IAsyncDisposable
    {
        public ServiceProvider Storage => storage;

        public static async Task<PublicationHost> CreateAsync(bool? revoked, bool refresh, Exception? reject = null,
            string? veto = null, AlreadyExistsException? commitFailure = null) {
            var path = Path.Combine(Path.GetTempPath(), $"schemata-selected-tokens-{Guid.NewGuid():N}.db");
            var connectionString = $"Data Source={path};Pooling=False";
            var time = new FakeTimeProvider(new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero));
            var registry = new ResourceRegistry();
            registry.Add(new(typeof(SchemataApplication)), []);
            registry.Add(new(typeof(SchemataAuthorization)), []);
            registry.Add(new(typeof(SchemataToken)), []);
            var storageServices = new ServiceCollection()
                .AddSingleton<TimeProvider>(time)
                .AddSingleton(registry)
                .AddSingleton<IResourceTypeResolver, DefaultResourceTypeResolver>()
                .AddScoped<IRepositoryAddAdvisor<SchemataToken>, ResourceNameAdvisor<SchemataToken>>()
                .AddScoped<RepositoryTokenStore<SchemataToken>>();
            if (veto is not null) {
                storageServices.AddSingleton<IRepositoryAddAdvisor<SchemataToken>>(new VetoTokenAdd(veto));
            }

            ParticipantCommitConflict? interceptor = null;
            if (commitFailure is not null) {
                interceptor = new();
                storageServices.AddDbContextFactory<TokenContext>(options => options.UseSqlite(connectionString)
                    .ReplaceService<IModelCustomizer, SchemataModelCustomizer>()
                    .AddInterceptors(interceptor));
                storageServices.AddRepository<SchemataToken, EfCoreRepository<TokenContext, SchemataToken>>();
            } else {
                var schema = new MappingSchema();
                schema.AddMetadataReader(new SystemComponentModelDataAnnotationsSchemaAttributeReader());
                var dataOptions = new DataOptions().UseSQLite(connectionString).UseMappingSchema(schema);
                storageServices.AddSingleton<Func<TokenConnection>>(_ => () => new(dataOptions));
                storageServices.AddRepository<SchemataToken, LinqToDbRepository<TokenConnection, SchemataToken>>();
                using var connection = new TokenConnection(dataOptions);
                connection.CreateTable<SchemataToken>();
            }

            var storage = storageServices.BuildServiceProvider();
            if (interceptor is not null) {
                await using var db = await storage.GetRequiredService<IDbContextFactory<TokenContext>>().CreateDbContextAsync();
                await db.Database.EnsureCreatedAsync();
                interceptor.Failure = commitFailure;
            }
            if (revoked is { } codeRevoked) {
                await using var seed = storage.CreateAsyncScope();
                var store = seed.ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>();
                await store.CreateAsync(new() {
                    Type = TokenTypes.AuthorizationCode,
                    Status = codeRevoked ? TokenStatuses.Revoked : TokenStatuses.Redeemed,
                    ReferenceId = Code,
                    Authorization = Authorization,
                    Application = Application,
                    Parent = Subject,
                });
            }

            var options = new SchemataAuthorizationOptions { Issuer = "https://issuer.example", AccessTokenFormat = TokenFormats.Jwt };
            var app = new SchemataApplication { ClientId = "client-1", CanonicalName = Application };
            var apps = new Mock<IApplicationManager<SchemataApplication>>();
            apps.Setup(a => a.FindByClientIdAsync("client-1", It.IsAny<CancellationToken>())).ReturnsAsync(app);
            apps.Setup(a => a.HasPermissionAsync(app, PermissionPrefixes.Endpoint + Endpoints.Token, It.IsAny<CancellationToken>()))
                .ReturnsAsync(refresh);
            apps.Setup(a => a.HasGrantTypeAsync(app, GrantTypes.RefreshToken, It.IsAny<CancellationToken>())).ReturnsAsync(refresh);
            if (reject is not null) {
                apps.Setup(a => a.EnlistTokenPublicationAsync(It.IsAny<IUnitOfWork>(),
                    It.IsAny<IReadOnlyCollection<SchemataToken>>(), It.IsAny<CancellationToken>())).ThrowsAsync(reject);
            }
            var registrations = new ServiceCollection()
                .AddSingleton<TimeProvider>(time)
                .AddSingleton(Options.Create(options))
                .AddSingleton(Options.Create(new JsonSerializerOptions()))
                .AddSingleton(TestSecurityKeys.CreateTokenService(options, time: time))
                .AddSingleton(apps.Object)
                .AddScoped(_ => storage.CreateScope())
                .AddScoped<ITokenStore<SchemataToken>>(sp => sp.GetRequiredService<IServiceScope>()
                    .ServiceProvider.GetRequiredService<RepositoryTokenStore<SchemataToken>>())
                .AddScoped<IAuthorizationSignInService, AuthorizationSignInService<SchemataApplication, SchemataSecurity, SchemataToken>>();
            if (refresh) {
                registrations.AddSingleton(Mock.Of<TokenEndpoint>())
                    .AddKeyedSingleton(GrantTypes.RefreshToken, Mock.Of<IGrantHandler>());
            }
            return new(storage, registrations.BuildServiceProvider(), path);
        }

        public Task<AuthorizationSignInResponse> IssueAsync(bool refresh, bool device) {
            var properties = new Dictionary<string, string?> {
                [Properties.GrantType] = GrantTypes.AuthorizationCode,
                [Properties.Scope] = refresh ? $"{Scopes.OpenId} {Scopes.OfflineAccess}" : Scopes.OpenId,
                [Properties.AuthorizationCode] = Code,
                [Properties.AuthorizationName] = Authorization,
            };
            if (device) {
                var transfer = new PreparedDeviceSecretTransfer(TokenTypes.DeviceSecret, TokenStatuses.Valid, null,
                    DeviceSecret, null, Application, Authorization, Subject, null, null, null);
                properties[Properties.DeviceSecretToken] = JsonSerializer.Serialize(transfer, SchemataJson.Default);
            }
            return IssueAsync(properties, AuthorizationSignInResponseKind.Token);
        }

        public Task<AuthorizationSignInResponse> IssueCallbackAsync(string responseType) =>
            IssueAsync(new() {
                [Properties.GrantType] = GrantTypes.AuthorizationCode,
                [Properties.ResponseType] = responseType,
                [Properties.RedirectUri] = "https://rp.example/cb",
                [Properties.ResponseMode] = ResponseModes.FormPost,
                [Properties.Scope] = Scopes.OpenId,
                [Properties.SessionId] = CallbackSession,
                [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
            }, AuthorizationSignInResponseKind.Callback);

        private async Task<AuthorizationSignInResponse> IssueAsync(
            Dictionary<string, string?> properties, AuthorizationSignInResponseKind kind) {
            await using var scope = host.CreateAsyncScope();
            var signIn = scope.ServiceProvider.GetRequiredService<IAuthorizationSignInService>();
            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new(IdentityClaims.Subject, Subject), new(Claims.ClientId, "client-1"),
            ], "grant"));
            return await signIn.IssueAsync(principal, properties, kind);
        }

        public async ValueTask DisposeAsync() {
            await host.DisposeAsync();
            await storage.DisposeAsync();
            File.Delete(path);
        }

        private sealed class TokenConnection(DataOptions options) : DataConnection(options);

        private sealed class TokenContext(DbContextOptions<TokenContext> options) : DbContext(options)
        {
            protected override void OnModelCreating(ModelBuilder model) {
                model.Entity<SchemataToken>();
            }
        }

        private sealed class ParticipantCommitConflict : DbTransactionInterceptor
        {
            public AlreadyExistsException? Failure { get; set; }

            public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
                DbTransaction transaction, TransactionEventData eventData, InterceptionResult result,
                CancellationToken cancellationToken = default) {
                if (Failure is { } failure && eventData.Context is { } db
                 && await db.Set<SchemataToken>().AnyAsync(t => t.Type == SecurityConstants.TokenTypes.SessionParticipant
                        && t.Parent == Subject && t.SessionId == CallbackSession && t.Application == Application
                        && t.Status == TokenStatuses.Valid, cancellationToken)) {
                    throw failure;
                }

                return result;
            }
        }

        private sealed class VetoTokenAdd(string type) : IRepositoryAddAdvisor<SchemataToken>
        {
            public int Order => 10;

            public Task<AdviseResult> AdviseAsync(AdviceContext context, IRepository<SchemataToken> repository,
                SchemataToken entity, MutationOptions options, CancellationToken ct) {
                return Task.FromResult(entity.Type == type ? AdviseResult.Block : AdviseResult.Continue);
            }
        }
    }
}
