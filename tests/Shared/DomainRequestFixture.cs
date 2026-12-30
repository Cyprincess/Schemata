using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Tests.Shared;

internal static class DomainRequestFixture
{
    internal static readonly DateTimeOffset BaseTime = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    internal static ClaimsPrincipal Caller(string subject, params string[] roles) {
        var claims = new List<Claim> {
            new(IdentityClaims.Subject, subject),
            new(ClaimTypes.Name, subject),
        };
        foreach (var role in roles) {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    internal static void Configure(BrokerPair broker, IServiceCollection services, bool worker, bool transportFirst,
        Action<IServiceCollection> registerBusiness) {
        if (!transportFirst) registerBusiness(services);
        if (worker) broker.ConfigureWorker(services);
        else broker.ConfigureClient(services);
        if (transportFirst) registerBusiness(services);
    }

    internal static Task RunDomainWorkerAsync(this BrokerPair broker, IServiceProvider services, CancellationToken ct,
        Func<CancellationToken, Task> run, IEnumerable<IHostedService>? hosted = null,
        (Func<CancellationToken, Task> Start, Func<CancellationToken, Task> Stop)? prerequisite = null) =>
        broker.RunWorkerAsync(services, BrokerPair.Timeout, ct, async token => {
            await run(token);
            foreach (var request in broker.Requests) {
                Assert.Equal(request.DeliveryTag, await broker.WaitForAckAsync(request.DeliveryTag, BrokerPair.Timeout, token));
            }

            Assert.Empty(broker.Rejections);
        }, hosted, prerequisite);
}
