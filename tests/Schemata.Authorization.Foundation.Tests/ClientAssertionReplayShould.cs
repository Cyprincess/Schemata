using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Extensions.Options;
using Schemata.Authorization.Foundation.Authentication;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation.Services;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using static Schemata.Authorization.Skeleton.AuthorizationConstants;
using Xunit;

namespace Schemata.Authorization.Foundation.Tests;

public class ClientAssertionReplayShould
{
    private const string Issuer   = "https://as.example";
    private const string Audience = "https://as.example/token";
    private const string ClientId = "client-1";

    private static readonly DateTimeOffset Now = new(2026, 8, 26, 0, 0, 0, TimeSpan.Zero);

    private static readonly ISet<string> AllowedAlgorithms =
        new HashSet<string>(StringComparer.Ordinal) { "RS256", "HS256" };
    private static ClientAssertionValidator<SchemataToken> Validator(Mock<ITokenStore<SchemataToken>> slots) =>
        new(slots.Object, Options.Create(new SchemataAuthorizationOptions()), new FakeTimeProvider(Now));

    private static Task<JsonWebToken> Validate(
        ClientAssertionValidator<SchemataToken> validator,
        string                    assertion,
        IReadOnlyList<string>?    audiences = null,
        ISet<string>?             allowed   = null
    ) {
        return validator.ValidateAsync(assertion, ClientId, Issuer, audiences ?? [Audience], allowed ?? AllowedAlgorithms, default);
    }

    private static string Mint(string issuer = Issuer, string subject = ClientId, string jti = "unique", DateTimeOffset? expires = null) {
        const string header = "{\"alg\":\"RS256\"}";
        var claims = new { iss = issuer, sub = subject, aud = Audience, jti, exp = (expires ?? Now.AddMinutes(5)).ToUnixTimeSeconds() };
        return $"{Base64UrlEncoder.Encode(header)}.{Base64UrlEncoder.Encode(JsonSerializer.Serialize(claims))}.c2ln";
    }

    [Fact]
    public async Task Reject_A_Replayed_Jti() {
        var slots = new Mock<ITokenStore<SchemataToken>>();
        slots.Setup(
                 value => value.GetOrCreateAsync(
                     It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                     It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new SchemataToken { Provider = "assertion", Value = "pre-existing" });
        var validator = Validator(slots);

        var token = await Validate(validator, Mint());

        var ex = await Assert.ThrowsAsync<OAuthException>(() => validator.BurnJtiAsync(token));

        Assert.Equal(OAuthErrors.InvalidClient, ex.Status);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public async Task Reject_Replay_Throughout_The_Configured_Tolerance_Window() {
        var time = new FakeTimeProvider(Now);
        var slots = new Mock<ITokenStore<SchemataToken>>();
        SchemataToken? stored = null;
        var deadline = Now;
        slots.Setup(value => value.GetOrCreateAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? parent, string provider, string name, string? marker, TimeSpan lifetime, CancellationToken _) => {
                if (stored is null || time.GetUtcNow() >= deadline) {
                    stored = new() { Parent = parent, Provider = provider, Key = name, Value = marker };
                    deadline = time.GetUtcNow() + lifetime;
                }
                return stored;
            });
        var options = new SchemataAuthorizationOptions { TokenValidationClockSkew = TimeSpan.FromMinutes(10) };
        var validator = new ClientAssertionValidator<SchemataToken>(slots.Object, Options.Create(options), time);
        var assertion = Mint(expires: Now.AddMinutes(1));
        await validator.BurnJtiAsync(await Validate(validator, assertion));
        time.Advance(TimeSpan.FromMinutes(6));
        var stillValid = await Validate(validator, assertion);
        var error = await Assert.ThrowsAsync<OAuthException>(() => validator.BurnJtiAsync(stillValid));
        Assert.Equal(OAuthErrors.InvalidClient, error.Status);
    }

    [Fact]
    public async Task Scope_Jti_Replay_Slots_By_Issuer_And_Subject() {
        var slots = new Mock<ITokenStore<SchemataToken>>();
        var burned = new Dictionary<string, string>(StringComparer.Ordinal);
        slots.Setup(value => value.GetOrCreateAsync(It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? parent, string provider, string key, string? marker, TimeSpan _, CancellationToken _) => {
                if (!burned.TryGetValue(key, out var existing)) {
                    existing = marker!;
                    burned[key] = existing;
                }
                return new() { Parent = parent, Provider = provider, Key = key, Value = existing };
            });

        var validator = Validator(slots);
        Task<JsonWebToken> Issue(string issuer, string client) =>
            validator.ValidateAsync(Mint(issuer: issuer, subject: client, jti: "shared-jti"),
                client, issuer, [Audience], AllowedAlgorithms);

        var first = await Issue("https://client-a.example", "client-a");
        await validator.BurnJtiAsync(first);
        await validator.BurnJtiAsync(await Issue("https://client-b.example", "client-a"));
        await validator.BurnJtiAsync(await Issue("https://client-a.example", "client-b"));
        await validator.BurnJtiAsync(await Issue("https://client-b.example", "client-b"));

        var replay = await Issue("https://client-a.example", "client-a");
        var error = await Assert.ThrowsAsync<OAuthException>(() => validator.BurnJtiAsync(replay));
        Assert.Equal(OAuthErrors.InvalidClient, error.Status);
        Assert.Equal(AuthorizationResources.ASSERTION_REPLAYED, error.ResourceKey);
    }
}
