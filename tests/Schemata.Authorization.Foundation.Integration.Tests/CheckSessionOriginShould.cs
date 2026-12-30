using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Entities;
using Schemata.Authorization.Skeleton.Exceptions;
using Schemata.Authorization.Foundation;
using Schemata.Authorization.Foundation.Advisors;
using Schemata.Authorization.Foundation.Authentication;
using Schemata.Authorization.Foundation.Features;
using Schemata.Authorization.Foundation.Filters;
using Schemata.Authorization.Foundation.Handlers;
using Schemata.Authorization.Foundation.Managers;
using Schemata.Authorization.Foundation.Services;
using Schemata.Authorization.Skeleton;
using Schemata.Authorization.Skeleton.Contexts;
using Schemata.Authorization.Skeleton.Entities;
using Schemata.Authorization.Skeleton.Handlers;
using Schemata.Authorization.Skeleton.Managers;
using Schemata.Authorization.Skeleton.Models;
using Schemata.Authorization.Skeleton.Services;
using Schemata.Authorization.Tests;
using Schemata.Common;
using Schemata.Core;
using Schemata.Entity.Repository;
using Schemata.Identity.Foundation;
using Schemata.Security.Skeleton.Entities;
using Schemata.Security.Skeleton.Services;
using Xunit;

namespace Schemata.Authorization.Foundation.Integration.Tests;

public sealed class CheckSessionOriginShould
{
    [Fact]
    public async Task Render_Hashed_Client_Origin_Digests_Using_WebCrypto_Base64Url() {
        using var cookieServices = new ServiceCollection().AddSingleton(new BrowserCookieNames("p.")).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = cookieServices };
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.SetupTypedMetadata();
        apps.Setup(a => a.ListAsync(null, It.IsAny<CancellationToken>())).Returns(Enumerate(
            new SchemataApplication {
                ClientId     = "native-client",
                RedirectUris = ["https://client.example/callback", "https://client.example/other"],
            },
            new SchemataApplication {
                ClientId     = "other-client",
                RedirectUris = ["https://other.example/callback"],
            }));
        var services = new ServiceCollection();
        services.AddSingleton(apps.Object);
        await using var provider = services.BuildServiceProvider();
        using var store = new DefaultCheckSessionOriginStore<SchemataApplication>(
            provider.GetRequiredService<IServiceScopeFactory>());
        var sessionOptions = Options.Create(new SessionManagementOptions { OpStateCookieName = "opstate" });
        var names          = http.RequestServices.GetRequiredService<BrowserCookieNames>();
        var expected       = names.Get(sessionOptions.Value.OpStateCookieName);
        var handler        = new SessionManagementHandler(store);

        var html = await handler.CheckSessionAsync(expected, CancellationToken.None);

        var nativeDigest = DefaultCheckSessionOriginStore<SchemataApplication>.ComputeDigest("native-client", "https://client.example");
        var otherDigest  = DefaultCheckSessionOriginStore<SchemataApplication>.ComputeDigest("other-client", "https://other.example");
        Assert.Contains($"\"{nativeDigest}\"", html, StringComparison.Ordinal);
        Assert.Contains($"\"{otherDigest}\"",  html, StringComparison.Ordinal);
        Assert.DoesNotContain("native-client",          html, StringComparison.Ordinal);
        Assert.DoesNotContain("other-client",           html, StringComparison.Ordinal);
        Assert.DoesNotContain("https://client.example", html, StringComparison.Ordinal);
        Assert.DoesNotContain("https://other.example",  html, StringComparison.Ordinal);
        Assert.Contains("crypto.subtle.digest('SHA-256'", html, StringComparison.Ordinal);
        Assert.Contains("btoa(s).replace(/\\+/g,'-').replace(/\\//g,'_').replace(/=+$/,'')", html,
                        StringComparison.Ordinal);
        Assert.Contains("ORIGINS.has(key)", html, StringComparison.Ordinal);
        Assert.Contains("postMessage(v,e.origin)", html, StringComparison.Ordinal);
        Assert.DoesNotContain("postMessage(v,'*')", html, StringComparison.Ordinal);
        Assert.DoesNotContain("||true", html, StringComparison.OrdinalIgnoreCase);

        Assert.Contains($"const COOKIE_NAME=\"{expected}\"", html, StringComparison.Ordinal);
        var sessions = new DefaultOpSessionService<SchemataToken>(
            Options.Create(new SchemataAuthorizationOptions { SessionIdClaimType = "sid" }),
            [new OpSessionStore(new HttpContextAccessor { HttpContext = http }, sessionOptions)]);
        await sessions.IssueAsync(new ClaimsPrincipal(new ClaimsIdentity("cookie")), "user-1");
        Assert.Contains(
            http.Response.Headers.SetCookie,
            value => (value?.ToString() ?? string.Empty).StartsWith(expected + "=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cache_Origin_Digests_Across_Reads_And_Invalidate_On_Application_Mutations() {
        var stored = new List<SchemataApplication> {
            new() { ClientId = "c1", RedirectUris = ["https://c1.example/cb"] },
        };
        var listCalls = 0;
        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(a => a.ListAsync(null, It.IsAny<CancellationToken>()))
            .Returns((Func<IQueryable<SchemataApplication>, IQueryable<SchemataApplication>>? _, CancellationToken _) => {
                listCalls++;
                return Enumerate(stored.ToArray());
            });
        var mutation = new Mock<IResourceMutation<SchemataApplication>>();
        mutation.Setup(m => m.CreateAsync(It.IsAny<SchemataApplication>(), It.IsAny<IUnitOfWork?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.UpdateAsync(It.IsAny<SchemataApplication>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);
        mutation.Setup(m => m.DeleteAsync(It.IsAny<SchemataApplication>(), It.IsAny<IUnitOfWork?>(), It.IsAny<Operations>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(MutationResult.Applied);

        var services = new ServiceCollection();
        services.AddSingleton(apps.Object);
        services.AddSingleton<ICheckSessionOriginStore, DefaultCheckSessionOriginStore<SchemataApplication>>();
        await using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredService<ICheckSessionOriginStore>();
        var first  = await store.GetOriginDigestsAsync();
        var second = await store.GetOriginDigestsAsync();
        Assert.Equal(1, listCalls);
        Assert.Equal(first, second);

        var manager = new SchemataApplicationManager<SchemataApplication, SchemataAuthorization>(provider, mutation.Object);
        var created = new SchemataApplication { ClientId = "c2", RedirectUris = ["https://c2.example/cb"] };
        stored.Add(created);
        await manager.CreateAsync(created);
        var afterCreate = await store.GetOriginDigestsAsync();
        Assert.Equal(2, listCalls);
        Assert.Contains(DefaultCheckSessionOriginStore<SchemataApplication>.ComputeDigest("c2", "https://c2.example"), afterCreate);

        created.RedirectUris = ["https://c2-updated.example/cb"];
        await manager.UpdateAsync(created);
        var afterUpdate = await store.GetOriginDigestsAsync();
        Assert.Equal(3, listCalls);
        Assert.Contains(DefaultCheckSessionOriginStore<SchemataApplication>.ComputeDigest("c2", "https://c2-updated.example"), afterUpdate);

        stored.Remove(created);
        await manager.DeleteAsync(created);
        var afterDelete = await store.GetOriginDigestsAsync();
        Assert.Equal(4, listCalls);
        Assert.DoesNotContain(DefaultCheckSessionOriginStore<SchemataApplication>.ComputeDigest("c2", "https://c2-updated.example"), afterDelete);

        // Transactional mutations invalidate only via commit sink.
        Func<CancellationToken, Task>? commitSink = null;
        var uow = new Mock<IUnitOfWork>();
        uow.Setup(u => u.AddCommitSink(CommitOrders.Domain, It.IsAny<Func<CancellationToken, Task>>()))
           .Callback((int _, Func<CancellationToken, Task> sink) => commitSink = sink);
        var txApp = new SchemataApplication { ClientId = "c3", RedirectUris = ["https://c3.example/cb"] };
        stored.Add(txApp);
        await manager.CreateAsync(txApp, uow.Object, CancellationToken.None);
        await store.GetOriginDigestsAsync();
        Assert.Equal(4, listCalls);
        Assert.NotNull(commitSink);
        await commitSink!(CancellationToken.None);
        var afterTxCommit = await store.GetOriginDigestsAsync();
        Assert.Equal(5, listCalls);
        Assert.Contains(DefaultCheckSessionOriginStore<SchemataApplication>.ComputeDigest("c3", "https://c3.example"), afterTxCommit);
    }

    [Fact]
    public async Task Support_Custom_Check_Session_Origin_Store_Override() {
        var customDigest = new string('a', 64);
        var customStore = new Mock<ICheckSessionOriginStore>();
        customStore.Setup(s => s.GetOriginDigestsAsync(It.IsAny<CancellationToken>()))
                   .ReturnsAsync([customDigest]);

        var services = new ServiceCollection();
        services.AddSingleton(customStore.Object);
        new SessionManagementFeature<SchemataApplication>().ConfigureServices(services, new(), new());
        await using var provider = services.BuildServiceProvider();

        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<SessionManagementEndpoint>();

        var html = await handler.CheckSessionAsync("opstate", CancellationToken.None);
        Assert.Contains($"\"{customDigest}\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Do_Not_Cache_Stale_Snapshot_When_Invalidated_During_In_Flight_Load() {
        var stored = new List<SchemataApplication> {
            new() { ClientId = "c1", RedirectUris = ["https://c1.example/cb"] },
        };
        var listCalls = 0;
        var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<SchemataApplication> ControlledList() {
            var snapshot = stored.ToArray();
            var call = Interlocked.Increment(ref listCalls);
            if (call == 1) {
                loadStarted.TrySetResult();
                await allowFinish.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            foreach (var item in snapshot) {
                yield return item;
            }
        }

        var apps = new Mock<IApplicationManager<SchemataApplication>>();
        apps.Setup(a => a.ListAsync(null, It.IsAny<CancellationToken>()))
            .Returns((Func<IQueryable<SchemataApplication>, IQueryable<SchemataApplication>>? _, CancellationToken _) => ControlledList());

        var services = new ServiceCollection();
        services.AddSingleton(apps.Object);
        services.AddSingleton<ICheckSessionOriginStore, DefaultCheckSessionOriginStore<SchemataApplication>>();
        await using var provider = services.BuildServiceProvider();

        var store = provider.GetRequiredService<ICheckSessionOriginStore>();
        var inFlight = store.GetOriginDigestsAsync();
        await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        stored.Add(new() { ClientId = "c2", RedirectUris = ["https://c2.example/cb"] });
        store.Invalidate();
        allowFinish.SetResult();

        var staleResult = await inFlight;
        var c2Digest = DefaultCheckSessionOriginStore<SchemataApplication>.ComputeDigest("c2", "https://c2.example");
        Assert.DoesNotContain(c2Digest, staleResult);

        var refreshed = await store.GetOriginDigestsAsync();
        Assert.Equal(2, listCalls);
        Assert.Contains(c2Digest, refreshed);
    }

    private static async IAsyncEnumerable<T> Enumerate<T>(params T[] values) {
        foreach (var value in values) {
            yield return value;
        }
        await Task.CompletedTask;
    }
}
