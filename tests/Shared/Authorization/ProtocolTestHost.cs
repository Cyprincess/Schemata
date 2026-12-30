using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Schemata.Entity.Repository.Advisors;
using Schemata.Identity.Skeleton.Entities;
using Schemata.Identity.Skeleton.Managers;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton.Advisors;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Entity.EntityFrameworkCore;
using Schemata.Security.Skeleton;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;

namespace Schemata.Authorization.Integration.Tests.Fixtures;

public sealed class ProtocolTestHost
{
    internal const string HostSetting = "TestHost:Protocol";

    internal static async Task RunAsync(WebApplicationBuilder builder) {
        var environment = builder.Environment.EnvironmentName;
        var logout = environment is "Logout" or "LogoutNoSession";
        var useUserInfo = environment is not ("NoUserInfo" or "NoFlows" or "TokenOnly" or "HistoricalWithoutAuthorize");
        var useFlows    = environment is not ("NoFlows" or "EndSessionOnly" or "ParOnly" or "CodeOnly"
                                             or "TokenOnly" or "HistoricalWithoutAuthorize" or "CodeExternal" or "ExternalWithoutJar");
        var useDeviceFlow = builder.Environment.EnvironmentName == "DeviceFlow";
        var issuer = environment switch {
            "IssuerPath" => "https://localhost/issuer1",
            "RootIssuerWithSlash" => "https://localhost/",
            "RootIssuerWithExplicitPort" => "HTTPS://LocalHost:443/",
            "BrowserProfile" => builder.Configuration["BrowserProfile:Issuer"] ?? "https://localhost",
            _ => "https://localhost",
        };
        var connectionString = builder.Configuration["SqliteConnectionString"];
        using var connection = string.IsNullOrWhiteSpace(connectionString)
            ? new SqliteConnection("Data Source=:memory:")
            : null;
        connection?.Open();

        builder.UseSchemata(schema => {
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataApplication>, ResourceNameAdvisor<SchemataApplication>>());
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataAuthorization>, ResourceNameAdvisor<SchemataAuthorization>>());
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataScope>, ResourceNameAdvisor<SchemataScope>>());
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataToken>, ResourceNameAdvisor<SchemataToken>>());
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataSecurity>, ResourceNameAdvisor<SchemataSecurity>>());
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<TestSubject>, ResourceNameAdvisor<TestSubject>>());
            schema.Services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataSubjectMapping>, ResourceNameAdvisor<SchemataSubjectMapping>>());
            schema.UseMapster().Map<SchemataApplication, SchemataApplication>();
            schema.UseMapster().Map<SchemataScope, SchemataScope>();
            schema.UseMapster().Map<SchemataToken, SchemataToken>();
            schema.Services.AddMemoryCacheProvider();
            schema.Services
                  .AddRepository<SchemataApplication, EfCoreRepository<AuthorizationDbContext, SchemataApplication>>()
                  .UseEntityFrameworkCore<AuthorizationDbContext>((services, db) => {
                      db.AddInterceptors(services.GetServices<IInterceptor>());
                      if (connection is not null) {
                          db.UseSqlite(connection);
                      } else {
                          db.UseSqlite(connectionString);
                      }
                      db.ReplaceService<IModelCustomizer, SchemataModelCustomizer>();
                  })
                  .WithUnitOfWork<AuthorizationDbContext>();
            schema.Services.AddRepository<SchemataAuthorization, EfCoreRepository<AuthorizationDbContext, SchemataAuthorization>>();
            schema.Services.AddRepository<SchemataScope, EfCoreRepository<AuthorizationDbContext, SchemataScope>>();
            schema.Services.AddRepository<SchemataToken, EfCoreRepository<AuthorizationDbContext, SchemataToken>>();
            schema.Services.AddRepository<SchemataSecurity, EfCoreRepository<AuthorizationDbContext, SchemataSecurity>>();
            var resource = schema.UseResource();
            resource.MapHttp().Use<TestSubject>();
            resource.MapHttp().Use<SchemataAuthorization>();
            if (builder.Environment.EnvironmentName == "LifecycleManagement") {
                resource.MapHttp().Use<SchemataApplication>();
                resource.MapHttp().Use<SchemataToken>();
            }
            schema.Services.AddRepository<TestSubject, EfCoreRepository<AuthorizationDbContext, TestSubject>>();
            schema.Services.AddRepository<SchemataSubjectMapping, EfCoreRepository<AuthorizationDbContext, SchemataSubjectMapping>>();

            if (environment == "WellKnownBeforeAuthorization") {
                schema.UseWellKnown(options => options.Map("test-policy", () => Results.Text("host policy")));
            }
            if (environment == "WellKnownWithOverride") {
                schema.UseWellKnown(options => options.Map("oauth-authorization-server", () => Results.Text("first")));
            }
            schema.UseSecurity();
            if (logout) {
                schema.Services.AddRepository<SchemataUser, EfCoreRepository<AuthorizationDbContext, SchemataUser>>();
                schema.Services.AddRepository<SchemataRole, EfCoreRepository<AuthorizationDbContext, SchemataRole>>();
                schema.Services.AddRepository<SchemataUserClaim, EfCoreRepository<AuthorizationDbContext, SchemataUserClaim>>();
                schema.Services.AddRepository<SchemataRoleClaim, EfCoreRepository<AuthorizationDbContext, SchemataRoleClaim>>();
                schema.Services.AddRepository<SchemataUserLogin, EfCoreRepository<AuthorizationDbContext, SchemataUserLogin>>();
                schema.Services.AddRepository<SchemataUserToken, EfCoreRepository<AuthorizationDbContext, SchemataUserToken>>();
                schema.Services.AddRepository<SchemataUserRole, EfCoreRepository<AuthorizationDbContext, SchemataUserRole>>();
                schema.UseIdentity();
            }
            schema.Services.AddSingleton<IInitialAccessTokenValidator>(new Schemata.Authorization.Integration.Tests.TestInitialAccessTokenValidator());
            var authorization = schema.UseAuthorization(o => {
                o.Issuer         = issuer;
                o.InteractionUri = builder.Environment.EnvironmentName == "BrowserProfile" ? issuer + "/interact" : "https://localhost/interact";
                if (useDeviceFlow) {
                    o.DeviceVerificationUri = "https://localhost/device";
                }

                // RFC 7662 §2: the resources introspect-client represents in these scenarios — the
                // issuer/default resource, the RFC 8707 calendar/contacts pair, and the Native SSO
                // exchange targets.
                o.IntrospectionResourceAudiences["introspect-client"] = [
                    "https://localhost",
                    "https://cal.example.com/",
                    "https://contacts.example.com/",
                    "https://calendar.example/api",
                    "https://contacts.example/api",
                ];
                o.IntrospectionResourceAudiences["foreign-introspect-client"] = ["https://foreign.example.com/"];
            });
            if (environment == "WellKnownAfterAuthorization") {
                schema.UseWellKnown(options => options.Map("test-policy", () => Results.Text("host policy")));
            }
            if (environment == "WellKnownWithOverride") {
                schema.UseWellKnown(options => options.Map("OAuth-Authorization-Server", () => Results.Text("host metadata")));
            }

            if (builder.Environment.EnvironmentName == "StatelessJwt") {
                authorization.UseStatelessJwtValidation().UsePairwiseSubjects().UseDemonstratingProofOfPossession();
            }

            if (builder.Environment.EnvironmentName == "ParOnly") {
                authorization.UsePushedAuthorizationRequests();
            }

            if (environment is "CodeOnly" or "CodeExternal" or "ExternalWithoutJar") {
                authorization.UseAuthorizationCodeFlow();
            }

            if (environment is "TokenOnly" or "HistoricalWithoutAuthorize") {
                authorization.UseClientCredentialsFlow();
            }

            if (environment is "Historical" or "HistoricalWithoutAuthorize") {
                authorization.UseImplicitFlow().UseHybridFlow().UseNoneFlow();
            }

            if (environment == "Password") {
                authorization.UseResourceOwnerPasswordFlow();
            }

            if (useFlows) {
                authorization = authorization.UseAuthorizationCodeFlow()
                                             .UseClientCredentialsFlow()
                                             .UseRefreshTokenFlow()
                                             .UseJwtBearerGrant()
                                             .UseIntrospection()
                                             .UsePushedAuthorizationRequests(environment == "RequiredReusablePar" ? options => {
                                                 options.Lifetime = TimeSpan.FromSeconds(90);
                                                 options.RequireForAllClients = true;
                                                 options.AllowRequestUriReplay = true;
                                             } : null)
                                             .UseNativeSingleSignOn(environment == "NativeLongSecret" ?
                                                 options => options.DeviceSecretLifetime = TimeSpan.FromDays(30) : null)
                                             .UseClientAssertionAuthentication();
                if (builder.Environment.EnvironmentName != "NoResourceIndicators") {
                    authorization.UseResourceIndicators();
                }

                authorization = builder.Environment.EnvironmentName switch {
                    "ReversedRegistration" => authorization.UseRegistrationDelete()
                                                           .UseRegistrationReplace()
                                                           .UseDynamicClientRegistration(),
                    "RegistrationReadOnly" => authorization.UseDynamicClientRegistration(),
                    _                      => authorization.UseDynamicClientRegistration()
                                                           .UseRegistrationReplace()
                                                           .UseRegistrationDelete(),
                };
                if (builder.Environment.EnvironmentName != "NoClaims") {
                    authorization.UseClaimsParameter();
                }
            }

            if (useDeviceFlow) {
                authorization = authorization.UseDeviceFlow();
            }

            if (builder.Environment.EnvironmentName == "Revocation") {
                authorization = authorization.UseRevocation();
            }

            if (useUserInfo) {
                authorization = authorization.UseUserInfo();
            }

            if (logout || environment is "EndSessionOnly" or "BrowserProfile") {
                authorization = authorization.UseEndSession();
            }

            if (environment is not ("NoSession" or "AuthenticatedNoSession" or "LogoutNoSession" or "TokenOnly" or "HistoricalWithoutAuthorize")) {
                authorization.UseSessionManagement(environment == "CustomSessionCookie" ?
                    options => options.OpStateCookieName = "custom.opstate" : null);
            }

            if (environment is "Dpop" or "BrowserProfile") {
                authorization.UseDemonstratingProofOfPossession(o => o.RequireForAllClients());
            } else if (environment == "DpopOptional") {
                authorization.UseDemonstratingProofOfPossession();
            }

            if (environment is "Native" or "NativeLongSecret") {
                authorization.UsePairwiseSubjects();
            }

            if (environment is "Jar" or "ExternalJar" or "CodeExternal" or "RequiredJar") {
                authorization.UseJwtSecuredAuthorizationRequests(environment == "RequiredJar" ? options => {
                    options.SigningAlgorithms.Clear();
                    options.SigningAlgorithms.Add(SigningAlgorithms.RsaSha256);
                    options.RequireForAllClients = true;
                } : null);
            }

            if (environment is "ExternalJar" or "CodeExternal" or "ExternalWithoutJar") {
                authorization.UseExternalRequestObjects();
            }

            if (builder.Environment.EnvironmentName == "Rar") {
                authorization.UseRichAuthorizationRequests();
                schema.Services.AddSingleton<IAuthorizationDetailTypeDescriptor, Schemata.Authorization.Integration.Tests.PaymentInitiationDescriptor>();
            }

            schema.UseAuthentication((AuthenticationBuilder _) => { });
            if (builder.Environment.EnvironmentName == "BrowserProfile") {
                schema.UseCors(cors => cors.AddPolicy(BrowserProfileCors.PolicyName, policy => policy
                    .WithOrigins("https://127.0.0.1:4173")
                    .WithMethods("GET", "POST", "OPTIONS")
                    .WithHeaders("Authorization", "Content-Type", "DPoP")
                    .WithExposedHeaders("DPoP-Nonce")));
                schema.Services.AddSingleton<ICorsPolicyProvider, BrowserProfileCors>();
                schema.Services.AddAuthentication(options => {
                    options.DefaultAuthenticateScheme = WebAppFactory.InteractionScheme;
                    options.DefaultChallengeScheme = WebAppFactory.InteractionScheme;
                }).AddScheme<AuthenticationSchemeOptions, WebAppFactory.InteractionHandler>(WebAppFactory.InteractionScheme, null);
            }
            if (logout) {
                authorization.UseBackChannelLogout().UsePairwiseSubjects();
                schema.Services.AddAuthentication(o => {
                    o.DefaultAuthenticateScheme = Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme;
                    o.DefaultChallengeScheme = Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme;
                });
                authorization.UseIdentity<SchemataUser>();
            }
            schema.Services.AddScoped<IAuthenticationContextProvider, TestAuthenticationContextProvider>();
        });

        if (builder.Environment.EnvironmentName == "BrowserProfile") {
            builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(options => {
                options.DefaultAuthenticateScheme = WebAppFactory.InteractionScheme;
                options.DefaultChallengeScheme = WebAppFactory.InteractionScheme;
                options.DefaultScheme = WebAppFactory.InteractionScheme;
            });
        }

        var app = builder.Build();

        if (builder.Environment.EnvironmentName == "StepUpAudience") {
            app.MapGet("/test/protected", () => Results.Ok())
               .WithMetadata(new ResourceAudienceAttribute("https://strong.example"))
               .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = SchemataAuthorizationSchemes.Bearer });
        }

        if (!string.Equals(builder.Configuration["Authorization:SkipSeed"], "true", StringComparison.OrdinalIgnoreCase)) {
            using var scope = app.Services.CreateScope();
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AuthorizationDbContext>>();
            await using var context = await factory.CreateDbContextAsync();
            await context.Database.EnsureCreatedAsync();

            if (logout) {
                var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<SchemataUser>>();
                foreach (var name in new[] { "alice", "bob", "callback-only" }) {
                    var created = await users.CreateAsync(new SchemataUser { Name = name, UserName = name });
                    if (!created.Succeeded) {
                        throw new InvalidOperationException($"Could not seed logout user {name}: {string.Join(", ", created.Errors.Select(error => error.Code))}");
                    }
                }
            }

            var applications = scope.ServiceProvider.GetRequiredService<IApplicationManager<SchemataApplication>>();
            var securities   = scope.ServiceProvider.GetRequiredService<ISecurityStore<SchemataSecurity>>();
            var verifier     = scope.ServiceProvider.GetRequiredService<ISecretVerifier>();

            async Task SeedIssuerKeyAsync(string name, string usage, string algorithm) {
                using var rsa = RSA.Create(2048);
                await securities.CreateAsync(new() {
                    Parent    = SecurityParents.Issuer(issuer),
                    Name      = name,
                    Kind      = SecurityConstants.Kinds.PrivateKey,
                    Usage     = usage,
                    Algorithm = algorithm,
                    Kid       = $"eph-{Guid.NewGuid():n}",
                    Value     = rsa.ExportPkcs8PrivateKeyPem(),
                    Status    = SecurityConstants.Statuses.Valid,
                });
            }

            await SeedIssuerKeyAsync("issuer-signing", SecurityConstants.Usages.Signing, SecurityConstants.Algorithms.Rsa);
            await SeedIssuerKeyAsync("issuer-encryption", SecurityConstants.Usages.Encryption, SecurityConstants.Algorithms.Rsa);

            async Task SeedPasswordAsync(SchemataApplication app, string secret) {
                var row = new SchemataSecurity {
                    Parent    = SecurityParents.Application(app),
                    Key       = app.ClientId,
                    Kind      = SecurityConstants.Kinds.Password,
                    Usage     = SecurityConstants.Usages.Authentication,
                    Algorithm = SecurityConstants.Algorithms.Pbkdf2,
                    Status    = SecurityConstants.Statuses.Valid,
                };
                row.Value = await verifier.HashAsync(row, secret);
                await securities.CreateAsync(row);
            }

            var testApp = new SchemataApplication {
                Name        = "test-client",
                ClientId    = "test-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Token"],
                GrantTypes = ["client_credentials"],
            };
            await applications.CreateAsync(testApp);
            await SeedPasswordAsync(testApp, "test-secret");

            var dpopApp = new SchemataApplication {
                Name        = "dpop-client",
                ClientId    = "dpop-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Token"],
                GrantTypes = ["client_credentials"],
                DpopBoundAccessTokens = true,
            };
            await applications.CreateAsync(dpopApp);
            await SeedPasswordAsync(dpopApp, "dpop-secret");

            var codeApp = new SchemataApplication {
                Name         = "code-client",
                ClientId     = "code-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
                RedirectUris = new List<string> { "https://localhost/callback" },
        Permissions  = new List<string> { "e:/Connect/Authorize", "e:/Connect/Token" },
                GrantTypes   = ["authorization_code", "refresh_token"],
                ResponseTypes = ["code"],
                Scope        = "openid offline_access",
            };
            await applications.CreateAsync(codeApp);
            await SeedPasswordAsync(codeApp, "code-secret");

            var jwtApp = new SchemataApplication {
                Name        = "jwt-client",
                ClientId    = "jwt-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Token"],
                GrantTypes = ["urn:ietf:params:oauth:grant-type:jwt-bearer"],
                Scope = "api:read",
            };
            await applications.CreateAsync(jwtApp);
            await SeedPasswordAsync(jwtApp, "jwt-secret");

            var introspectApp = new SchemataApplication {
                Name        = "introspect-client",
                ClientId    = "introspect-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Introspect"],
            };
            await applications.CreateAsync(introspectApp);
            await SeedPasswordAsync(introspectApp, "introspect-secret");

            var foreignIntrospectApp = new SchemataApplication {
                Name        = "foreign-introspect-client",
                ClientId    = "foreign-introspect-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Introspect"],
            };
            await applications.CreateAsync(foreignIntrospectApp);
            await SeedPasswordAsync(foreignIntrospectApp, "foreign-introspect-secret");

            var unmappedIntrospectApp = new SchemataApplication {
                Name        = "unmapped-introspect-client",
                ClientId    = "unmapped-introspect-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Introspect"],
            };
            await applications.CreateAsync(unmappedIntrospectApp);
            await SeedPasswordAsync(unmappedIntrospectApp, "unmapped-introspect-secret");

            var browserApp = new SchemataApplication {
                Name         = "browser-client",
                ClientId     = "browser-client",
                ApplicationType = ApplicationTypes.Native,
                RedirectUris = new List<string> { "https://localhost/callback", "https://127.0.0.1:4173/callback" },
                PostLogoutRedirectUris = ["https://127.0.0.1:4173/logged-out"],
                TokenEndpointAuthMethod = ClientAuthMethods.None,
        Permissions  = new List<string> { "e:/Connect/Authorize", "e:/Connect/Token" },
                GrantTypes   = ["authorization_code", "refresh_token"],
                ResponseTypes = ["code"],
                Scope = "openid offline_access",
            };
            await applications.CreateAsync(browserApp);

            var encryptionJwk = builder.Configuration["BrowserProfile:ClientEncryptionJwk"];
            if (builder.Environment.EnvironmentName == "BrowserProfile" && encryptionJwk is not null) {
                var encryptedApp = new SchemataApplication {
                    Name = "encrypted-rp-client", ClientId = "encrypted-rp-client",
                    ApplicationType = ApplicationTypes.Native, TokenEndpointAuthMethod = ClientAuthMethods.None,
                    RedirectUris = ["https://localhost/callback"],
                    Permissions = ["e:/Connect/Authorize", "e:/Connect/Token"],
                    GrantTypes = ["authorization_code", "refresh_token"], ResponseTypes = ["code"],
                    Scope = "openid offline_access", IdTokenEncryptedResponseAlg = EncryptionAlgorithms.RsaOaep,
                };
                await applications.CreateAsync(encryptedApp);
                await securities.CreateAsync(new() {
                    Parent = SecurityParents.Application(encryptedApp), Key = "encrypted-rp-client",
                    Kind = SecurityConstants.Kinds.Jwks, Usage = SecurityConstants.Usages.Authentication,
                    Status = SecurityConstants.Statuses.Valid, Value = $"{{\"keys\":[{encryptionJwk}]}}",
                });
            }

            var deviceApp = new SchemataApplication {
                Name        = "device-client",
                ClientId    = "device-client",
                TokenEndpointAuthMethod = ClientAuthMethods.ClientSecretPost,
        Permissions = ["e:/Connect/Device", "e:/Connect/Token"],
                GrantTypes = ["urn:ietf:params:oauth:grant-type:device_code"],
                Scope = "api",
            };
            await applications.CreateAsync(deviceApp);
            await SeedPasswordAsync(deviceApp, "device-secret");
        }

        app.MapGet(
            "/test/whoami",
            [Authorize(Policy = SchemataAuthorizationPolicies.Profile)] (
                HttpContext context
            ) => context.User.Identity?.AuthenticationType ?? string.Empty);

        if (logout) {
            app.MapPost("/test/login", async (HttpContext http, IOpSessionService sessions,
                SchemataUserManager<SchemataUser> users, Microsoft.AspNetCore.Identity.SignInManager<SchemataUser> signIn) => {
                var form = await http.Request.ReadFormAsync();
                var subject = form["subject"].ToString();
                var sid = form["sid"].ToString();
                var user = await users.FindByCanonicalNameAsync(subject)
                        ?? throw new InvalidOperationException($"Unknown logout fixture subject: {subject}.");
                var principal = await signIn.CreateUserPrincipalAsync(user);
                if (form["sidless"] != "true" && principal.Identity is ClaimsIdentity identity) {
                    identity.AddClaim(new(Claims.SessionId, sid));
                }
                if (form["sidless"] == "true" && form["subject_only"] != "true") {
                    var established = new ClaimsPrincipal(new ClaimsIdentity([new("sub", subject), new("sid", sid)], "host"));
                    await sessions.IssueAsync(established, subject);
                }
                await http.SignInAsync(Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme, principal);
                return Results.NoContent();
            });
            app.MapPost("/test/issue", async Task<IResult> (HttpContext http, IApplicationManager<SchemataApplication> applications,
                IAuthorizationSignInService signIn) => {
                if (http.User.Identity?.IsAuthenticated != true) return Results.Unauthorized();
                if (await applications.FindByClientIdAsync("logout-smoke") is null) {
                    await applications.CreateAsync(new() {
                        Name = "logout-smoke", ClientId = "logout-smoke", TokenEndpointAuthMethod = ClientAuthMethods.None,
                        Scope = "openid", GrantTypes = [GrantTypes.AuthorizationCode],
                        ResponseTypes = [ResponseTypes.Code], PostLogoutRedirectUris = ["https://client.example/done"],
                    });
                }
                var principal = new ClaimsPrincipal(http.User.Identities.Select(identity => identity.Clone()));
                ((ClaimsIdentity)principal.Identity!).AddClaim(new(Claims.ClientId, "logout-smoke"));
                var response = await signIn.IssueAsync(principal, new Dictionary<string, string?> {
                    [Properties.GrantType] = GrantTypes.AuthorizationCode, [Properties.Scope] = "openid",
                    [Properties.SessionId] = principal.FindFirstValue(Claims.SessionId),
                    [Properties.GrantProfile] = GrantProfiles.OpenIdConnect,
                }, AuthorizationSignInResponseKind.Token);
                return Results.Json(response.Token, new System.Text.Json.JsonSerializerOptions {
                    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
                });
            });
            app.MapGet("/test/session", (HttpContext http) => Results.Json(new {
                Subject = http.User.FindFirstValue("sub"), SessionId = http.User.FindFirstValue("sid"),
            }, new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower }));
        }

        await app.RunAsync();
    }
}

internal sealed class BrowserProfileCors(IOptions<CorsOptions> options) : ICorsPolicyProvider
{
    internal const string PolicyName = "BrowserClient";

    public Task<CorsPolicy?> GetPolicyAsync(HttpContext context, string? policyName) {
        if (policyName is null && (context.Request.Path == "/Connect/Token" || context.Request.Path == "/Connect/Profile")) {
            policyName = PolicyName;
        }

        return Task.FromResult(options.Value.GetPolicy(policyName ?? options.Value.DefaultPolicyName));
    }
}
