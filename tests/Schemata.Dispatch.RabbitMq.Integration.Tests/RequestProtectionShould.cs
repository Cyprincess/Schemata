using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Schemata.Dispatch.RabbitMq.Runtime;
using Schemata.Transport.RabbitMq;
using Xunit;

namespace Schemata.Dispatch.RabbitMq.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class RequestProtectionShould
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private sealed class MutableTime(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private static (IDataProtectionProvider Provider, IDisposable Host) CreateIsolatedProvider() {
        var services = new ServiceCollection();
        services.AddDataProtection()
                .SetApplicationName("Schemata.Dispatch.ProtectionTest")
                .UseEphemeralDataProtectionProvider();
        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<IDataProtectionProvider>(), sp);
    }

    [Fact]
    public void Round_Trip_Request_With_Two_Identities_Roles_Claim_Properties_And_Message_Context() {
        var (dp, host) = CreateIsolatedProvider();
        using var _    = host;
        var clock      = new MutableTime(BaseTime);
        var protection = new RequestProtection(dp, "orders-service", clock);

        var primary = new ClaimsIdentity("Bearer", "preferred_username", "role");
        var sub     = new Claim("sub", "u-42", ClaimValueTypes.String, "https://issuer.test", "https://orig.test");
        sub.Properties["access_token"] = "token";
        primary.AddClaim(sub);
        primary.AddClaim(new Claim("preferred_username", "alice"));
        primary.AddClaim(new Claim("role", "admin"));
        primary.BootstrapContext = "raw-cookie-or-bootstrap-must-not-leak";

        var secondary = new ClaimsIdentity("ApiKey", ClaimTypes.Name, ClaimTypes.Role);
        secondary.AddClaim(new Claim(ClaimTypes.Name, "svc-orders"));
        secondary.AddClaim(new Claim(ClaimTypes.Role, "auditor"));

        var principal = new ClaimsPrincipal([primary, secondary]);
        var captured  = RequestIdentity.Capture(principal);
        var context   = new MessageContext(new Dictionary<string, string?> { ["TenantId"] = "tenant-a", ["Locale"] = "en-US" });
        var request   = new RequestEnvelope(
            "orders.v1.get",
            "corr-1",
            BaseTime.AddMinutes(1),
            context,
            captured,
            JsonSerializer.SerializeToElement(new { id = 42 }));

        var protectedBytes = protection.ProtectRequest(request);
        var opened         = protection.OpenRequest(protectedBytes, "orders.v1.get", "corr-1");

        Assert.Equal("orders.v1.get", opened.Contract);
        Assert.Equal("corr-1", opened.CorrelationId);
        Assert.Equal(BaseTime.AddMinutes(1), opened.Deadline);
        Assert.Equal("tenant-a", opened.Context!.Items["TenantId"]);
        Assert.Equal("en-US", opened.Context.Items["Locale"]);

        var restored = opened.Caller!.Restore();
        Assert.Equal(2, restored.Identities.Count());
        Assert.True(restored.IsInRole("admin"));
        Assert.True(restored.IsInRole("auditor"));
        Assert.False(restored.IsInRole("unknown"));

        var identities = new List<ClaimsIdentity>(restored.Identities);
        Assert.Equal("Bearer", identities[0].AuthenticationType);
        Assert.Equal("preferred_username", identities[0].NameClaimType);
        Assert.Equal("role", identities[0].RoleClaimType);
        Assert.Equal("alice", identities[0].Name);
        Assert.Null(identities[0].BootstrapContext);

        var restoredSub = identities[0].FindFirst("sub")!;
        Assert.Equal("u-42", restoredSub.Value);
        Assert.Equal("https://issuer.test", restoredSub.Issuer);
        Assert.Equal("https://orig.test", restoredSub.OriginalIssuer);
        Assert.Equal("token", restoredSub.Properties["access_token"]);

        Assert.Equal("ApiKey", identities[1].AuthenticationType);
        Assert.Equal("svc-orders", identities[1].Name);
    }

    [Fact]
    public void Accept_Valid_Null_Reply_Value_And_Reject_Missing_Both_Or_Missing_Required_Value() {
        var (dp, host) = CreateIsolatedProvider();
        using var _    = host;
        var clock      = new MutableTime(BaseTime);
        var protection = new RequestProtection(dp, "orders-service", clock);

        var request = new RequestEnvelope(
            "orders.v1.get",
            "corr-2",
            BaseTime.AddMinutes(1),
            null,
            null,
            JsonSerializer.SerializeToElement(new { }));

        var ok = new ReplyEnvelope(
            request.Contract,
            request.CorrelationId,
            request.Deadline,
            new ReplyValue(JsonSerializer.SerializeToElement<string?>(null)),
            null);
        var opened = protection.OpenReply(protection.ProtectReply(ok), ok.Contract, ok.CorrelationId);
        Assert.Equal(JsonValueKind.Null, Assert.IsType<ReplyValue>(opened.Body).Value.ValueKind);
        Assert.Null(opened.Error);

        var failed = new RequestFailure("internal", 500, "INTERNAL", JsonSerializer.SerializeToElement(new { }));
        foreach (var bad in new[] { ok with { Body = null }, ok with { Error = failed } }) {
            Assert.Throws<InvalidDataException>(() => protection.OpenReply(
                protection.ProtectReply(bad), bad.Contract, bad.CorrelationId));
        }

        // Missing [JsonRequired] Value property on ReplyValue inside a validly protected reply is rejected.
        var replyProtector = dp.CreateProtector("Schemata.Dispatch.RabbitMq.v1")
                               .CreateProtector("orders-service")
                               .CreateProtector("reply");
        var missingValueJson = JsonSerializer.SerializeToUtf8Bytes(new {
            Contract      = request.Contract,
            CorrelationId = request.CorrelationId,
            Deadline      = request.Deadline,
            Body          = new { },
            Error         = (object?)null,
        });
        var missingValueCipher = replyProtector.Protect(missingValueJson);
        Assert.Throws<InvalidDataException>(() =>
            protection.OpenReply(missingValueCipher, request.Contract, request.CorrelationId));
    }

    [Fact]
    public void Reject_Wrong_Service_Swapped_Purpose_Tampering_Wrong_Route_Wrong_Id_Expiration_And_Oversized() {
        var (dp, host) = CreateIsolatedProvider();
        using var _    = host;
        var clock      = new MutableTime(BaseTime);
        var protection = new RequestProtection(dp, "orders-service", clock, maxEnvelopeBytes: 4096);
        var otherSvc   = new RequestProtection(dp, "billing-service", clock, maxEnvelopeBytes: 4096);

        var request = new RequestEnvelope(
            "orders.v1.get",
            "corr-3",
            BaseTime.AddSeconds(30),
            null,
            null,
            JsonSerializer.SerializeToElement(new { id = 1 }));

        var protectedBody = protection.ProtectRequest(request);

        // Wrong service name -> CryptographicException.
        Assert.Throws<CryptographicException>(() => otherSvc.OpenRequest(protectedBody, request.Contract, request.CorrelationId));

        // Swapped purposes -> CryptographicException in both directions.
        Assert.Throws<CryptographicException>(() => protection.OpenReply(protectedBody, request.Contract, request.CorrelationId));
        var validReply     = new ReplyEnvelope(request.Contract, request.CorrelationId, request.Deadline, new ReplyValue(JsonSerializer.SerializeToElement(1)), null);
        var protectedReply = protection.ProtectReply(validReply);
        Assert.Throws<CryptographicException>(() => protection.OpenRequest(protectedReply, request.Contract, request.CorrelationId));

        // Modified ciphertext -> CryptographicException.
        var tampered = (byte[])protectedBody.Clone();
        tampered[^1] ^= 0xFF;
        Assert.Throws<CryptographicException>(() => protection.OpenRequest(tampered, request.Contract, request.CorrelationId));

        // Oversized ciphertext rejected before unprotecting -> InvalidDataException.
        var oversized = new byte[4097];
        Assert.Throws<InvalidDataException>(() => protection.OpenRequest(oversized, request.Contract, request.CorrelationId));
        Assert.Throws<InvalidDataException>(() => protection.OpenReply(oversized, request.Contract, request.CorrelationId));

        // Different correlation ID -> InvalidDataException.
        Assert.Throws<InvalidDataException>(() => protection.OpenRequest(protectedBody, request.Contract, "other"));
        Assert.Throws<InvalidDataException>(() => protection.OpenReply(protectedReply, request.Contract, "other"));

        // Different route/contract -> InvalidDataException.
        Assert.Throws<InvalidDataException>(() => protection.OpenRequest(protectedBody, "orders.v1.other", request.CorrelationId));
        Assert.Throws<InvalidDataException>(() => protection.OpenReply(protectedReply, "orders.v1.other", request.CorrelationId));

        // Expired envelope -> InvalidDataException.
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Throws<InvalidDataException>(() => protection.OpenRequest(protectedBody, request.Contract, request.CorrelationId));
        Assert.Throws<InvalidDataException>(() => protection.OpenReply(protectedReply, request.Contract, request.CorrelationId));
    }

    [Theory]
    [InlineData(false, "orders-service", "IDataProtectionProvider is required")]
    [InlineData(true, "   ", "RabbitMqRequestOptions.ServiceName must be configured")]
    public async Task Reject_Unprotected_Dispatch_Before_Opening_A_Broker_Connection(
        bool registerProvider, string serviceName, string diagnostic) {
        var connections = new Mock<IRabbitMqConnectionProvider>(MockBehavior.Strict);
        var services = new ServiceCollection();
        if (registerProvider) services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddSingleton(connections.Object);
        services.AddRabbitMqTransport();
        services.AddRabbitMqRequestDispatcher(options => options.ServiceName = serviceName);
        services.AddRequestContract<ProbeRequest, string>("orders.probe");

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<IRequestDispatcher>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            dispatcher.SendAsync<ProbeRequest, string>(new("order-1")));

        Assert.StartsWith(diagnostic, error.Message, StringComparison.Ordinal);
        connections.VerifyNoOtherCalls();
    }

    private sealed record ProbeRequest(string Id) : IRequest<string>;
}
