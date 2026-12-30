using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Services;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;

namespace Schemata.Authorization.Foundation.Tests;

internal static class TestRequestObjectKeys
{
    internal const string Issuer = "https://as.example";

    internal static RequestObjectDecrypter<SchemataSecurity> CreateDecrypter(
        JwtSecuredAuthorizationRequestsOptions options, SchemataSecurity? recipient = null, TimeProvider? time = null
    ) {
        var store = new Mock<ISecurityStore<SchemataSecurity>>(MockBehavior.Strict);
        var parent = SecurityParents.Issuer(Issuer);
        store.Setup(s => s.ListByParentAsync(parent, null, SecurityConstants.Usages.Encryption,
                 It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .Returns((string? _, string? _, string? _, string? status, CancellationToken _) => Recipients(status));

        return new(Options.Create(options), Options.Create(new SchemataAuthorizationOptions { Issuer = Issuer }),
            Options.Create(new SchemataSecurityOptions()), store.Object, time);

        async IAsyncEnumerable<SchemataSecurity> Recipients(string? status) {
            await Task.CompletedTask;
            if (recipient is not null && (status is null || recipient.Status == status)) yield return recipient;
        }
    }
}
