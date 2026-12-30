using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Dispatch.RabbitMq;
using Schemata.Entity.Repository;
using Schemata.Entity.Repository.Advisors;
using Schemata.Dispatch.RabbitMq.Integration.Tests.Fixtures;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Http.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Http.Integration.Tests;

public sealed class PushControlShould
{
    private sealed class Factory(Action<IServiceCollection>? configure = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(Path.GetDirectoryName(typeof(Program).Assembly.Location)!);
            builder.ConfigureServices(services => {
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataPushSubscription>, BlockCreate>());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<SchemataPushSubscription>, BlockRemove>());
                configure?.Invoke(services);
            });
        }
    }

    [Theory]
    [InlineData(PushDispatchMode.Default, "immediate", "payment.authorized")]
    [InlineData(PushDispatchMode.RabbitMqAfter, "immediate", "payment.authorized")]
    [InlineData(PushDispatchMode.RabbitMqAfter, "queued", "payment.authorized")]
    [InlineData(PushDispatchMode.Default, "scheduled", "payment.authorized")]
    [InlineData(PushDispatchMode.RabbitMqAfter, "scheduled", null)]
    public async Task Send_One_Business_Notification_Through_Both_Protocols(PushDispatchMode mode, string delivery, string? topic) {
        await using var pair = await PushProtocolPair.StartAsync();
        var factory = new PushDispatchFactory(mode, clientConfigure: pair.ConfigureClock, workerConfigure: pair.Configure);
        await factory.RunAsync(async ct => {
            var bindings = await pair.EnrollAsync(factory.ExecutionServices, ct);
            using var client = Client(factory, "users/operator", "push.send");
            using var response = await client.PostAsJsonAsync("/v1/push/subscriptions:send",
                pair.Request(bindings, delivery, topic), SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(ct);
            pair.AssertSafe(body);
            using var json = JsonDocument.Parse(body);
            if (delivery == "immediate") {
                Assert.Equal(2, json.RootElement.GetProperty("report").GetProperty("outcomes").GetArrayLength());
            } else {
                Assert.Equal("accepted", json.RootElement.GetProperty("kind").GetString());
                var operation = Assert.IsType<string>(json.RootElement.GetProperty("operation").GetProperty("name").GetString());
                await pair.DispatchAsync(factory.ExecutionServices, operation, delivery, topic, ct);
            }
            pair.AssertProtocolRequests(topic);
            if (factory.Broker is { } broker) {
                var tag = Assert.Single(broker.Requests).DeliveryTag;
                Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            }
        });
    }

    [Theory]
    [InlineData(PushDispatchMode.Default)]
    [InlineData(PushDispatchMode.RabbitMqAfter)]
    public async Task Membership_Actions_Return_And_Persist_Only_The_Authorized_Change(PushDispatchMode mode) {
        var factory = new PushDispatchFactory(mode, workerConfigure: services => {
            services.AddSingleton(Mock.Of<IPushSubscriptionMembershipPolicy>());
            services.AddSingleton<IPushOwnerResolver, ApplicationOwnerResolver>();
        });
        await factory.RunAsync(async ct => {
            using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get",
                "push.subscriptions.joinChannel", "push.subscriptions.leaveChannel",
                "push.subscriptions.subscribeTopic", "push.subscriptions.unsubscribeTopic");
            using var created = await alice.PostAsync("/v1/push/subscriptions", Json(
                """{"provider":"fcm","provider_key":"membership-device"}"""), ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var before = (await created.Content.ReadFromJsonAsync<PushSubscriptionInfo>(SchemataJson.Default, ct))!;

            using var operatorClient = Client(factory, "users/application-operator", "push.subscriptions.joinChannel",
                "push.subscriptions.leaveChannel", "push.subscriptions.subscribeTopic", "push.subscriptions.unsubscribeTopic");
            async Task<PushSubscriptionInfo> Change(string action, PushSubscriptionInfo current) {
                using var changed = await operatorClient.PostAsJsonAsync($"/v1/push/subscriptions:{action}", new {
                    Subscription = current.CanonicalName, current.BindingVersion, current.Timestamp, Value = "ops",
                }, SchemataJson.Default, ct);
                Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
                return (await changed.Content.ReadFromJsonAsync<PushSubscriptionInfo>(SchemataJson.Default, ct))!;
            }

            var joined = await Change("joinChannel", before);
            var subscribed = await Change("subscribeTopic", joined);

            using var revoked = Client(factory, "users/alice", "push.subscriptions.subscribeTopic");
            using var denied = await revoked.PostAsJsonAsync("/v1/push/subscriptions:unsubscribeTopic", new {
                Subscription = before.CanonicalName, before.BindingVersion, subscribed.Timestamp, Value = "ops",
            }, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            var left = await Change("leaveChannel", subscribed);
            Assert.Empty(left.Channels);
            Assert.Equal(["ops"], left.Topics);
            Assert.Equal(before.BindingVersion, left.BindingVersion);
            var unsubscribed = await Change("unsubscribeTopic", left);
            Assert.Empty(unsubscribed.Topics);
            Assert.NotEqual(left.Timestamp, unsubscribed.Timestamp);

            using var response = await alice.GetAsync("/v1/push/subscriptions", ct);
            response.EnsureSuccessStatusCode();
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var row = Assert.Single(body.RootElement.GetProperty("subscriptions").EnumerateArray());
            Assert.Equal(unsubscribed.Timestamp, row.GetProperty("timestamp").GetGuid());
            Assert.Empty(row.GetProperty("topics").EnumerateArray());
            Assert.Empty(row.GetProperty("channels").EnumerateArray());
            Assert.DoesNotContain("membership-device", row.GetRawText());
        });
    }

    [Theory]
    [InlineData(PushDispatchMode.Default)]
    [InlineData(PushDispatchMode.RabbitMqAfter)]
    public async Task An_Authorized_Operator_Can_Pause_And_Resume_One_Exact_Binding(PushDispatchMode mode) {
        await using var pair = await PushProtocolPair.StartAsync();
        var factory = new PushDispatchFactory(mode, workerConfigure: services => {
            pair.Configure(services);
            services.AddSingleton<IPushOwnerResolver, ApplicationOwnerResolver>();
        });
        await factory.RunAsync(async ct => {
            var bindings = await pair.EnrollAsync(factory.ExecutionServices, ct);
            using var owner = Client(factory, "users/alice", "push.subscriptions.get");
            using var operatorClient = Client(factory, "users/application-operator", "push.subscriptions.pause",
                "push.subscriptions.resume", "push.send");
            var listed = Assert.IsType<PushSubscriptionPage<PushSubscriptionInfo>>(await owner.GetFromJsonAsync<
                PushSubscriptionPage<PushSubscriptionInfo>>("/v1/push/subscriptions", SchemataJson.Default, ct));
            var cloud = Assert.Single(listed.Subscriptions, row => row.CanonicalName == bindings[0].Subscription);
            var request = new { Subscription = cloud.CanonicalName, cloud.BindingVersion, cloud.Timestamp };
            using var denied = await owner.PostAsJsonAsync("/v1/push/subscriptions:pause", request, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var paused = await operatorClient.PostAsJsonAsync("/v1/push/subscriptions:pause", request, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, paused.StatusCode);
            var pending = Assert.IsType<PushSubscriptionInfo>(await paused.Content.ReadFromJsonAsync<PushSubscriptionInfo>(SchemataJson.Default, ct));
            Assert.True(pending.Paused);
            Assert.Equal(cloud.BindingVersion, pending.BindingVersion);
            Assert.NotEqual(cloud.Timestamp, pending.Timestamp);

            using var sent = await operatorClient.PostAsJsonAsync("/v1/push/subscriptions:send",
                pair.Request(bindings, "immediate", "payment.authorized"), SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
            pair.AssertProtocolRequests(null);
            using var stale = await operatorClient.PostAsJsonAsync("/v1/push/subscriptions:resume", request, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using var resumed = await operatorClient.PostAsJsonAsync("/v1/push/subscriptions:resume",
                new { Subscription = pending.CanonicalName, pending.BindingVersion, pending.Timestamp }, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
            var body = await resumed.Content.ReadAsStringAsync(ct);
            pair.AssertSafe(body);
            var after = Assert.IsType<PushSubscriptionInfo>(JsonSerializer.Deserialize<PushSubscriptionInfo>(body, SchemataJson.Default));
            Assert.False(after.Paused);
            Assert.Equal(cloud.BindingVersion, after.BindingVersion);
            pair.ClearPosts();
            using var again = await operatorClient.PostAsJsonAsync("/v1/push/subscriptions:send",
                pair.Request(bindings, "immediate", "payment.authorized"), SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            pair.AssertProtocolRequests("payment.authorized");
        });
    }

    private sealed class ApplicationOwnerResolver : IPushOwnerResolver
    {
        private readonly DefaultPushOwnerResolver _owners = new();
        public string? Resolve(System.Security.Claims.ClaimsPrincipal? principal) {
            var owner = _owners.Resolve(principal);
            return owner == "users/application-operator" ? "users/alice" : owner;
        }
    }

    [Fact]
    public async Task Managed_Create_Requires_Membership_Approval_And_Only_Returns_Safe_Fields() {
        using var factory = new Factory(services => {
            services.AddKeyedSingleton<IPushRegistrationValidator>("fcm", Mock.Of<IPushRegistrationValidator>());
            var memberships = new Mock<IPushSubscriptionMembershipPolicy>();
            memberships.Setup(p => p.AuthorizeJoinAsync(It.IsAny<System.Security.Claims.ClaimsPrincipal?>(),
                    "users/alice", "fcm", It.IsAny<IReadOnlyList<string>>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
                .Callback((System.Security.Claims.ClaimsPrincipal? _, string _, string _, IReadOnlyList<string> channels,
                           IReadOnlyList<string> _, CancellationToken _) => {
                    if (channels.Contains("private")) throw new PermissionDeniedException();
                    Assert.Equal(["ops"], channels);
                });
            services.AddSingleton(memberships.Object);
        });
        using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get");

        using var denied = await alice.PostAsync("/v1/push/subscriptions", Json(
            """{"provider":"fcm","provider_key":"browser","registration":{"binding":{"address":"https://example.test/device-secret"},"channels":["private"]}}"""));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var allowed = await alice.PostAsync("/v1/push/subscriptions", Json(
            """{"provider":"fcm","provider_key":"browser","registration":{"binding":{"address":"https://example.test/device-secret"},"channels":["ops","ops"],"topics":["alerts"]}}"""));
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        var body = await allowed.Content.ReadAsStringAsync();
        Assert.DoesNotContain("device-secret", body);
        using var view = JsonDocument.Parse(body);
        Assert.Equal("ops", Assert.Single(view.RootElement.GetProperty("channels").EnumerateArray()).GetString());
        Assert.Equal("alerts", Assert.Single(view.RootElement.GetProperty("topics").EnumerateArray()).GetString());
        Assert.NotEqual(Guid.Empty, view.RootElement.GetProperty("timestamp").GetGuid());

        using var listed = await alice.GetAsync("/v1/push/subscriptions");
        listed.EnsureSuccessStatusCode();
        using var list = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        Assert.Equal(view.RootElement.GetProperty("uid").GetGuid(),
            Assert.Single(list.RootElement.GetProperty("subscriptions").EnumerateArray()).GetProperty("uid").GetGuid());
    }

    [Fact]
    public async Task Derive_Owner_On_The_Server_Expose_BindingVersion_And_Never_Return_Credentials() {
        using var factory = new Factory();
        var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get", "push.subscriptions.delete");
        var create = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"device-secret","metadata":{"topic":"news"}}"""));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadAsStringAsync();
        Assert.Contains("fcm", created);
        Assert.DoesNotContain("device-secret", created);
        Assert.DoesNotContain("news", created);
        using var createdDoc = JsonDocument.Parse(created);
        Assert.False(createdDoc.RootElement.TryGetProperty("metadata", out _));
        var uid      = createdDoc.RootElement.GetProperty("uid").GetGuid();
        var version1 = createdDoc.RootElement.GetProperty("binding_version").GetGuid();
        Assert.NotEqual(Guid.Empty, version1);

        var listed = await alice.GetAsync("/v1/push/subscriptions?provider=fcm");
        listed.EnsureSuccessStatusCode();
        var listBody = await listed.Content.ReadAsStringAsync();
        Assert.Contains("fcm", listBody);
        Assert.DoesNotContain("device-secret", listBody);
        using var listDoc = JsonDocument.Parse(listBody);
        Assert.Equal(version1, Assert.Single(listDoc.RootElement.GetProperty("subscriptions").EnumerateArray()).GetProperty("binding_version").GetGuid());

        var bob = Client(factory, "users/bob", "push.subscriptions.get");
        var bobList = await bob.GetAsync("/v1/push/subscriptions");
        bobList.EnsureSuccessStatusCode();
        Assert.DoesNotContain("fcm", await bobList.Content.ReadAsStringAsync());

        var revoke = new DeletePushSubscriptionRequest(createdDoc.RootElement.GetProperty("canonical_name").GetString(), version1,
            createdDoc.RootElement.GetProperty("timestamp").GetGuid());
        var bobDelete = await bob.SendAsync(new(HttpMethod.Delete, "/v1/push/subscriptions") {
            Content = JsonContent.Create(revoke, options: SchemataJson.Default),
        });
        Assert.Equal(HttpStatusCode.Forbidden, bobDelete.StatusCode);

        var deleted = await alice.SendAsync(new(HttpMethod.Delete, "/v1/push/subscriptions") {
            Content = JsonContent.Create(revoke, options: SchemataJson.Default),
        });
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        // Restore through HTTP -> same UID, rotated binding_version, safe projection only.
        var restoredResp = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"device-secret","metadata":{"topic":"updated"}}"""));
        Assert.Equal(HttpStatusCode.Created, restoredResp.StatusCode);
        var restoredBody = await restoredResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("device-secret", restoredBody);
        Assert.DoesNotContain("updated", restoredBody);
        using var restoredDoc = JsonDocument.Parse(restoredBody);
        Assert.Equal(uid, restoredDoc.RootElement.GetProperty("uid").GetGuid());
        var version2 = restoredDoc.RootElement.GetProperty("binding_version").GetGuid();
        Assert.NotEqual(Guid.Empty, version2);
        Assert.NotEqual(version1, version2);
    }

    [Fact]
    public async Task Personal_Subscription_Policy_Denies_Unopted_Providers_Disallowed_Metadata_And_Revoked_Restores() {
        var allowRestore = true;
        using var factory = new Factory(services => {
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy>(
                "fcm",
                new PersonalSubscriptionPolicy((_, _, _) => allowRestore));
        });

        using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.delete");

        // 1. Provider with installed transport + Send policy ("partner") has NO personal subscription policy -> 403!
        using (var unopted = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"partner","provider_key":"ep-1"}"""))) {
            Assert.Equal(HttpStatusCode.Forbidden, unopted.StatusCode);
        }

        // 2. Disallowed credential metadata fields -> 403 and zero rows added!
        using (var creds = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"ep-1","metadata":{"p256dh":"secret"}}"""))) {
            Assert.Equal(HttpStatusCode.Forbidden, creds.StatusCode);
        }
        using (var scope = factory.Services.CreateScope()) {
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataPushSubscription>>()
                .CountAsync(q => q.Where(row => row.Owner == "users/alice"), default, new(IgnoreSoftDelete: true)));
        }

        // 3. Create allowed, delete, then policy denies restore -> 403 and persisted row stays deleted with original metadata/version!
        using var created = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"ep-1","metadata":{"label":"initial"}}"""));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var createdDoc = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var uid     = createdDoc.RootElement.GetProperty("uid").GetGuid();
        var version = createdDoc.RootElement.GetProperty("binding_version").GetGuid();

        using var deleted = await alice.SendAsync(new(HttpMethod.Delete, "/v1/push/subscriptions") {
            Content = JsonContent.Create(new DeletePushSubscriptionRequest(createdDoc.RootElement.GetProperty("canonical_name").GetString(),
                version, createdDoc.RootElement.GetProperty("timestamp").GetGuid()), options: SchemataJson.Default),
        });
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        allowRestore = false;
        using var deniedRestore = await alice.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"ep-1","metadata":{"label":"hacked"}}"""));
        Assert.Equal(HttpStatusCode.Forbidden, deniedRestore.StatusCode);

        using (var scope = factory.Services.CreateScope()) {
            var row = await scope.ServiceProvider.GetRequiredService<IRepository<SchemataPushSubscription>>()
                                 .SingleOrDefaultAsync(q => q.Where(x => x.Uid == uid), default, new(IgnoreSoftDelete: true, IgnoreCache: true));
            Assert.NotNull(row);
            Assert.NotNull(row.DeleteTime);
            Assert.Equal(version, row.BindingVersion);
            Assert.Equal("initial", row.Metadata?["label"]);
        }
    }

    [Theory]
    [InlineData(PushDispatchMode.Default)]
    [InlineData(PushDispatchMode.RabbitMqAfter)]
    [Trait("Layer", "Integration")]
    public async Task List_Returns_A_Credential_Free_Page_And_Resumes_With_A_New_Size(PushDispatchMode mode) {
        var factory = new PushDispatchFactory(mode, workerConfigure: services =>
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("sms", new PersonalSubscriptionPolicy()));
        await factory.RunAsync(async unusedToken => {
            using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get");
            var expected = new string[3];
            for (var i = 0; i < expected.Length; i++) {
                var body = $$$"""{"provider":"fcm","provider_key":"device-secret-{{{i}}}","metadata":{"credential":"metadata-secret"}}""";
                using var created = await alice.PostAsync("/v1/push/subscriptions", Json(body));
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
                using var resource = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
                expected[i] = resource.RootElement.GetProperty("uid").GetString()!;
            }
            using var bob = Client(factory, "users/bob", "push.subscriptions.create", "push.subscriptions.get");
            for (var i = 0; i < 2; i++) {
                using var otherProvider = await alice.PostAsync("/v1/push/subscriptions",
                    Json($$"""{"provider":"sms","provider_key":"unlisted-{{i}}"}"""));
                using var otherOwner = await bob.PostAsync("/v1/push/subscriptions",
                    Json($$"""{"provider":"fcm","provider_key":"device-secret-{{i}}"}"""));
                Assert.Equal(HttpStatusCode.Created, otherProvider.StatusCode);
                Assert.Equal(HttpStatusCode.Created, otherOwner.StatusCode);
            }

            using var first = await alice.GetAsync("/v1/push/subscriptions?provider=fcm&page_size=1");
            first.EnsureSuccessStatusCode();
            var bodyText = await first.Content.ReadAsStringAsync();
            Assert.DoesNotContain("device-secret", bodyText);
            Assert.DoesNotContain("metadata-secret", bodyText);
            using var page = JsonDocument.Parse(bodyText);
            var head = Assert.Single(page.RootElement.GetProperty("subscriptions").EnumerateArray());
            Assert.Equal("fcm", head.GetProperty("provider").GetString());
            var token = Assert.IsType<string>(page.RootElement.GetProperty("next_page_token").GetString());
            Assert.NotEmpty(token);

            await Reject(bob, "fcm", token, HttpStatusCode.BadRequest);
            await Reject(alice, "sms", token, HttpStatusCode.BadRequest);
            await Reject(alice, "fcm", token + "!", HttpStatusCode.BadRequest);
            using var revoked = Client(factory, "users/alice", "push.subscriptions.create");
            await Reject(revoked, "fcm", token, HttpStatusCode.Forbidden);

            using var last = await alice.GetAsync($"/v1/push/subscriptions?provider=fcm&page_size=2&page_token={Uri.EscapeDataString(token)}");
            last.EnsureSuccessStatusCode();
            using var finalPage = JsonDocument.Parse(await last.Content.ReadAsStringAsync());
            var tail = finalPage.RootElement.GetProperty("subscriptions").EnumerateArray().ToArray();
            Assert.Equal(2, tail.Length);
            Assert.Equal(expected.Order(), tail.Select(row => row.GetProperty("uid").GetString()!).Append(head.GetProperty("uid").GetString()!).Order());
            if (finalPage.RootElement.TryGetProperty("next_page_token", out var next) && next.ValueKind != JsonValueKind.Null) {
                Assert.Equal(string.Empty, next.GetString());
            }

            static async Task Reject(HttpClient client, string provider, string token, HttpStatusCode status) {
                using var response = await client.GetAsync($"/v1/push/subscriptions?provider={provider}&page_token={Uri.EscapeDataString(token)}");
                Assert.Equal(status, response.StatusCode);
            }
        });
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Reject_A_Negative_Page_Size_Over_Http() {
        using var factory = new Factory();
        using var owner = Client(factory, "users/alice", "push.subscriptions.get");
        using var response = await owner.GetAsync("/v1/push/subscriptions?page_size=-1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(PushDispatchMode.Default)]
    [InlineData(PushDispatchMode.RabbitMqAfter)]
    [Trait("Layer", "Integration")]
    public async Task Delete_Reports_A_Veto_And_Leaves_The_Address_Visible_To_Its_Owner(PushDispatchMode mode) {
        var factory = new PushDispatchFactory(mode, workerConfigure: services =>
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<SchemataPushSubscription>, BlockRemove>()));
        await factory.RunAsync(async unusedToken => {
            using var owner = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.delete");
            using var retained = await owner.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"retained"}"""));
            using var removable = await owner.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"removable"}"""));
            Assert.Equal(HttpStatusCode.Created, retained.StatusCode);
            Assert.Equal(HttpStatusCode.Created, removable.StatusCode);

            var keep = Assert.IsType<PushSubscriptionInfo>(await retained.Content.ReadFromJsonAsync<PushSubscriptionInfo>(SchemataJson.Default));
            var remove = Assert.IsType<PushSubscriptionInfo>(await removable.Content.ReadFromJsonAsync<PushSubscriptionInfo>(SchemataJson.Default));
            using var vetoed = await Delete(new(keep.CanonicalName, keep.BindingVersion, keep.Timestamp));
            Assert.Equal(HttpStatusCode.PreconditionFailed, vetoed.StatusCode);
            using var stale = await Delete(new(remove.CanonicalName, Guid.NewGuid(), remove.Timestamp));
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using var applied = await Delete(new(remove.CanonicalName, remove.BindingVersion, remove.Timestamp));
            Assert.Equal(HttpStatusCode.NoContent, applied.StatusCode);
            using var missing = await Delete(new(remove.CanonicalName, remove.BindingVersion, remove.Timestamp));
            Assert.Equal(HttpStatusCode.NoContent, missing.StatusCode);

            using var scope = factory.ExecutionServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PushDbContext>();
            var rows = await db.SchemataPushSubscriptions.AsNoTracking().ToArrayAsync();
            Assert.Null(Assert.Single(rows, row => row.ProviderKey == "retained").DeleteTime);
            Assert.NotNull(Assert.Single(rows, row => row.ProviderKey == "removable").DeleteTime);

            using var caller = factory.Services.CreateScope();
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var manager = caller.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var keys = new List<string?>();
            await foreach (var row in manager.GetForOwnerAsync("users/alice", "fcm", guard.Token)) keys.Add(row.ProviderKey);
            Assert.Equal("retained", Assert.Single(keys));

            async Task<HttpResponseMessage> Delete(DeletePushSubscriptionRequest target) {
                using var request = new HttpRequestMessage(HttpMethod.Delete, "/v1/push/subscriptions") {
                    Content = JsonContent.Create(target, options: SchemataJson.Default),
                };
                return await owner.SendAsync(request);
            }
        });
    }

    [Fact]
    public async Task Return_NoContent_When_Subscription_Create_Is_Not_Applied() {
        using var factory = new Factory();
        var client        = Client(factory, "users/alice", "push.subscriptions.create");

        var response = await client.PostAsync("/v1/push/subscriptions",
            Json("""{"provider":"blocked","provider_key":"device-secret"}"""));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Worker_Requires_The_Explicitly_Resolved_Send_Permission_Over_Http() {
        const string permission = "schemata-push-subscription.push.send";
        var factory = new PushDispatchFactory(PushDispatchMode.RabbitMqAfter, workerConfigure: services =>
            services.AddScoped<IPermissionResolver>(sp => new SendPermissionResolver(new DefaultPermissionResolver(sp), permission)));
        await factory.RunAsync(async unusedToken => {
            const string payload = """
                {"id":"resolved-send","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
                 "target":{"kind":"broadcast"}}
                """;

            using var shortOnly = Client(factory, "users/operator", PushPolicies.Send);
            using var denied = await shortOnly.PostAsync("/v1/push/subscriptions:send", Json(payload));
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var broker = Assert.IsType<BrokerPair>(factory.Broker);
            Assert.Single(broker.Requests);
            var receiver = Receiver(factory.ExecutionServices, "ok");
            Assert.Empty(receiver.Deliveries);

            using var exactOnly = Client(factory, "users/operator", permission);
            using var accepted = await exactOnly.PostAsync("/v1/push/subscriptions:send", Json(payload));
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.Equal("resolved-send", Assert.Single(receiver.Deliveries).Delivery.NotificationId);
            Assert.Equal(2, broker.Requests.Count);
        });
    }

    private sealed class SendPermissionResolver(IPermissionResolver fallback, string permission) : IPermissionResolver
    {
        public string Resolve(string operation, Type entity) =>
            operation == PushPolicies.Send && entity == typeof(SchemataPushSubscription)
                ? permission
                : fallback.Resolve(operation, entity);
    }

    [Theory]
    [InlineData("immediate", false)]
    [InlineData("queued", false)]
    [InlineData("scheduled", false)]
    [InlineData("immediate", true)]
    [InlineData("queued", true)]
    [InlineData("scheduled", true)]
    public async Task Send_Across_All_Three_Modes_With_And_Without_Scheduler_And_Four_Callers(string mode, bool withScheduler) {
        var now   = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var seq   = 0;

        using var factory = new Factory(services => {
            services.AddSingleton<TimeProvider>(clock);
            if (withScheduler) {
                services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                services.AddSchemataSchedulingRepositoryStore();
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                    new SequenceNameAdvisor(() => $"http-op-{++seq}")));
            }
        });

        if (withScheduler) {
            var reg  = factory.Services.GetRequiredService<IScheduledJobRegistry>();
            var opts = factory.Services.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
            reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
            await factory.Services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>()
                         .StartAsync(CancellationToken.None);
        }

        var dueField = mode == "scheduled" ? $""" "at":"{now.AddMinutes(30):O}", """ : string.Empty;
        var merchantPayload = $$"""
            {
                "id":"payment-17",
                "mode":"{{mode}}",
                {{dueField}}
                "content":{"contract":"test.bytes.v1","media_type":"application/octet-stream","bytes":"AP8="},
                "target":{"kind":"recipient","subject":"merchants/acme"},
                "subject":"payments/payment-17"
            }
            """;

        // Caller 1: anonymous -> 401
        using (var anon = factory.CreateClient())
        using (var resp = await anon.PostAsync("/v1/push/subscriptions:send", Json(merchantPayload))) {
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Caller 2: ordinary subscriber (only subscription permissions) -> 403
        using (var sub  = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get", "push.subscriptions.delete"))
        using (var resp = await sub.PostAsync("/v1/push/subscriptions:send", Json(merchantPayload))) {
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // Caller 3: restricted operator with only push.send (missing merchant policy permission) -> 403
        using (var restricted = Client(factory, "users/operator", "push.send"))
        using (var resp       = await restricted.PostAsync("/v1/push/subscriptions:send", Json(merchantPayload))) {
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // Caller 4: authorized merchant sender -> 200
        using var authorized = Client(factory, "users/merchant-op", "push.send", "merchants.acme.notify");
        using var okResp     = await authorized.PostAsync("/v1/push/subscriptions:send", Json(merchantPayload));
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        using var doc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync());
        if (withScheduler && mode != "immediate") {
            Assert.Equal("accepted", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal(mode, doc.RootElement.GetProperty("requested").GetString());
            Assert.Equal(mode, doc.RootElement.GetProperty("actual").GetString());
            var op = doc.RootElement.GetProperty("operation");
            Assert.Equal("payments/payment-17", op.GetProperty("metadata").GetProperty("subject").GetString());
            var executions = factory.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
            if (mode == "scheduled") {
                await executions.DispatchPendingAsync(CancellationToken.None);
                Assert.Empty(Receiver(factory, "partner").Deliveries);
                clock.Advance(TimeSpan.FromMinutes(30));
            }
            await executions.DispatchPendingAsync(CancellationToken.None);
            Assert.Equal("pushSubscriptions/wire-partner", Assert.Single(Receiver(factory, "partner").Deliveries).Delivery.Endpoint.Reference);
        } else {
            Assert.Equal("executed", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal(mode, doc.RootElement.GetProperty("requested").GetString());
            Assert.Equal("immediate", doc.RootElement.GetProperty("actual").GetString());
            if (mode == "immediate") {
                Assert.True(!doc.RootElement.TryGetProperty("fallback_reason", out var fr) || fr.ValueKind == JsonValueKind.Null);
            } else {
                Assert.Equal("scheduler_unavailable", doc.RootElement.GetProperty("fallback_reason").GetString());
            }

            var attempt = Assert.Single(Receiver(factory, "partner").Deliveries);
            Assert.Equal(new byte[] { 0, 255 }, attempt.Delivery.Content.Bytes.ToArray());
            Assert.Equal("pushSubscriptions/wire-partner", attempt.Delivery.Endpoint.Reference);
        }
    }

    [Fact]
    public async Task Reject_Invalid_Control_Inputs_Unknown_Custom_Kind_And_Denied_Audiences() {
        using var factory = new Factory();
        using var op      = Client(factory, "users/alice", "push.send");

        var invalidPayloads = new[] {
            // Missing target
            """{"id":"n1","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="}}""",
            // Unspecified mode
            """{"id":"n2","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},"target":{"kind":"broadcast"}}""",
            // Unknown custom kind
            """{"id":"n3","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},"target":{"kind":"custom","custom_kind":"unregistered"}}""",
            // Negative TTL
            """{"id":"n4","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},"target":{"kind":"broadcast"},"options":{"time_to_live":"-00:00:01"}}""",
            // Scheduled without at
            """{"id":"n5","mode":"scheduled","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},"target":{"kind":"broadcast"}}""",
        };

        foreach (var body in invalidPayloads) {
            using var resp = await op.PostAsync("/v1/push/subscriptions:send", Json(body));
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }

        // Cross-user fixed target denied by policy -> 403
        using (var crossUser = await op.PostAsync("/v1/push/subscriptions:send", Json($$$"""
            {"id":"n6","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"fixed","endpoints":[{"subscription":"pushSubscriptions/bob-device-1","binding_version":"{{{Guid.NewGuid()}}}"}]}}
            """))) {
            Assert.Equal(HttpStatusCode.Forbidden, crossUser.StatusCode);
        }

        // Unauthorized custom params denied by policy -> 403
        using (var badCustom = await op.PostAsync("/v1/push/subscriptions:send", Json("""
            {"id":"n7","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"custom","custom_kind":"webhook","params":{"forbidden":"https://evil.test"}}}
            """))) {
            Assert.Equal(HttpStatusCode.Forbidden, badCustom.StatusCode);
        }

        Assert.Empty(Receiver(factory, "ok").Deliveries);
    }

    [Fact]
    public async Task Queued_With_Failing_Or_Canceling_Scheduler_Never_Falls_Back_And_Expired_Frozen_Ttl_Records_Expired_Without_Sending() {
        // 1. Failing scheduler -> error response, zero sends, zero warnings.
        var warnings = new WarningCounter();
        using (var failFactory = new Factory(services => {
            services.AddSingleton<ILogger<SendPushHandler>>(warnings);
            services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("scheduler init failed"));
        })) {
            using var failClient = Client(failFactory, "users/operator", "push.send");
            using var resp = await failClient.PostAsync("/v1/push/subscriptions:send", Json("""
                {"id":"n-fail","mode":"queued","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
                 "target":{"kind":"broadcast"}}
                """));
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
            Assert.Empty(Receiver(failFactory, "ok").Deliveries);
            Assert.Equal(0, warnings.Count);
        }

        // 2. Canceling caller after scheduler submission starts -> cancellation, zero sends, zero warnings.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelWarnings = new WarningCounter();
        var blockingScheduler = new BlockingScheduler(entered, tokenCanceled);
        using (var cancelFactory = new Factory(services => {
            services.AddSingleton<ILogger<SendPushHandler>>(cancelWarnings);
            services.AddSingleton<IScheduler>(blockingScheduler);
        })) {
            using var cancelClient = Client(cancelFactory, "users/operator", "push.send");
            using var cts = new CancellationTokenSource();
            var task = cancelClient.PostAsync("/v1/push/subscriptions:send", Json("""
                {"id":"n-cancel","mode":"queued","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
                 "target":{"kind":"broadcast"}}
                """), cts.Token);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.True(await tokenCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(Receiver(cancelFactory, "ok").Deliveries);
            Assert.Equal(0, cancelWarnings.Count);
        }

        // 3. Queued with frozen TTL: advance clock past SubmittedAt + TTL before job runs -> Operation.Response.Output shows Expired, Attempt=null, zero sends!
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero));
        var seq   = 0;
        using var ttlFactory = new Factory(services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
            services.AddSchemataSchedulingRepositoryStore();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                new SequenceNameAdvisor(() => $"ttl-op-{++seq}")));
        });
        var reg  = ttlFactory.Services.GetRequiredService<IScheduledJobRegistry>();
        var opts = ttlFactory.Services.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
        reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
        await ttlFactory.Services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>()
                        .StartAsync(CancellationToken.None);

        using var ttlClient = Client(ttlFactory, "users/operator", "push.send");
        using var queued = await ttlClient.PostAsync("/v1/push/subscriptions:send", Json("""
            {"id":"n-ttl","mode":"queued","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"broadcast"},
             "options":{"time_to_live":"00:00:30"}}
            """));
        Assert.Equal(HttpStatusCode.OK, queued.StatusCode);
        using var queuedDoc = JsonDocument.Parse(await queued.Content.ReadAsStringAsync());
        var opName = queuedDoc.RootElement.GetProperty("operation").GetProperty("name").GetString()!;

        // Advance clock past frozen deadline before executing the queued job.
        clock.Advance(TimeSpan.FromSeconds(31));
        await ttlFactory.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
                                 .DispatchPendingAsync(CancellationToken.None);

        var op = await ttlFactory.Services.GetRequiredService<IOperationService>().GetAsync(opName, CancellationToken.None);
        Assert.NotNull(op);
        Assert.True(op.Done);
        var hostJson = ttlFactory.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var report = Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(op.Response!.Output!, hostJson));
        Assert.Equal(new[] { "pushSubscriptions/wire-later", "pushSubscriptions/wire-ok" },
            report.Outcomes.Select(outcome => outcome.Endpoint.Reference).Order(StringComparer.Ordinal));
        Assert.All(report.Outcomes, outcome => {
            Assert.Equal(TransportStatus.Expired, outcome.Result.Status);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
        });
        Assert.Empty(Receiver(ttlFactory, "ok").Deliveries);
        Assert.Empty(Receiver(ttlFactory, "later").Deliveries);
    }

    [Theory]
    [InlineData(PushDispatchMode.Default)]
    [InlineData(PushDispatchMode.RabbitMqAfter)]
    [Trait("Layer", "Integration")]
    public async Task Conflicting_Fixed_Binding_Versions_Do_Not_Create_A_Scheduled_Execution(PushDispatchMode mode) {
        var now = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var factory = new PushDispatchFactory(mode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)),
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                services.AddSchemataSchedulingRepositoryStore();
            });
        await factory.RunAsync(async ct => {
            using var client = Client(factory, "users/operator", "push.send");
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
            guard.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await client.PostAsync("/v1/push/subscriptions:send", Json($$"""
                {"id":"fixed-conflict","mode":"scheduled","at":"{{now.AddHours(1):O}}","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
                 "target":{"kind":"fixed","endpoints":[
                    {"subscription":"pushSubscriptions/device-1","binding_version":"{{Guid.NewGuid()}}"},
                    {"subscription":"pushSubscriptions/device-1","binding_version":"{{Guid.NewGuid()}}"}]
                 }
                }
                """), guard.Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            if (factory.IsRemote) Assert.Single(factory.Broker!.Requests);
            Assert.Empty(Receiver(factory.ExecutionServices, "ok").Deliveries);
            using var scope = factory.ExecutionServices.CreateScope();
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>().CountAsync(q => q));
        });
    }


    [Fact]
    public async Task Unprotected_And_NamedScheme_Hosts_Honor_Security_OptIn() {
        var payload = """
            {"id":"n-sec","mode":"immediate","content":{"contract":"push.json.v1","media_type":"application/json","bytes":"eyJ0aXRsZSI6ImhpIn0="},
             "target":{"kind":"broadcast"}}
            """;

        using (var unprotected = new Factory().WithWebHostBuilder(b => b.UseEnvironment("Unprotected")))
        using (var anon        = unprotected.CreateClient())
        using (var resp        = await anon.PostAsync("/v1/push/subscriptions:send", Json(payload))) {
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (var named = new Factory().WithWebHostBuilder(b => b.UseEnvironment("NamedScheme"))) {
            using (var anon = named.CreateClient())
            using (var chal = await anon.PostAsync("/v1/push/subscriptions:send", Json(payload))) {
                Assert.Equal(HttpStatusCode.Unauthorized, chal.StatusCode);
            }

            using (var auth = Client(named, "users/operator", "push.send"))
            using (var sent = await auth.PostAsync("/v1/push/subscriptions:send", Json(payload))) {
                Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
            }
        }
    }

    [Fact]
    public async Task Denial_Error_Reports_Exact_Push_Policy_Permission_Under_UseSecurity_And_Custom_Access_Provider_Works() {
        using (var factory      = new Factory())
        using (var deniedClient = Client(factory, "users/reader"))
        using (var denied       = await deniedClient.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"device-secret"}"""))) {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var body = await denied.Content.ReadAsStringAsync();
            Assert.Contains("push.subscriptions.create", body, StringComparison.Ordinal);
            Assert.DoesNotContain("schemata-push-subscription", body, StringComparison.Ordinal);
        }

        using (var customFactory = new Factory(services =>
            services.AddScoped<Schemata.Security.Skeleton.IAccessProvider<SchemataPushSubscription, CreatePushControlRequest>>(
                _ => new AllowCreatePushAccessProvider())))
        using (var noClaims = Client(customFactory, "users/alice"))
        using (var created  = await noClaims.PostAsync("/v1/push/subscriptions", Json("""{"provider":"fcm","provider_key":"device-secret"}"""))) {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
    }

    [Theory]
    [InlineData(PushDispatchMode.Default, "immediate", false)]
    [InlineData(PushDispatchMode.Default, "queued", false)]
    [InlineData(PushDispatchMode.Default, "scheduled", false)]
    [InlineData(PushDispatchMode.Default, "immediate", true)]
    [InlineData(PushDispatchMode.Default, "queued", true)]
    [InlineData(PushDispatchMode.Default, "scheduled", true)]
    [InlineData(PushDispatchMode.RabbitMqAfter, "immediate", false)]
    [InlineData(PushDispatchMode.RabbitMqAfter, "queued", false)]
    [InlineData(PushDispatchMode.RabbitMqAfter, "scheduled", false)]
    [InlineData(PushDispatchMode.RabbitMqAfter, "immediate", true)]
    [InlineData(PushDispatchMode.RabbitMqAfter, "queued", true)]
    [InlineData(PushDispatchMode.RabbitMqAfter, "scheduled", true)]
    public async Task Dispatch_All_Three_Modes_And_Asymmetric_Scheduling_Across_Hosts(
        PushDispatchMode dispatchMode,
        string           mode,
        bool             workerHasScheduler
    ) {
        var now   = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new ControllableTime(now);
        var seq   = 0;

        var factory = new PushDispatchFactory(
            dispatchMode,
            clientConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                if (dispatchMode != PushDispatchMode.Default && !workerHasScheduler) {
                    // Scheduling installed on client ONLY: worker lacks scheduling so Queued/Scheduled must still fall back.
                    services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                    services.AddSchemataSchedulingRepositoryStore();
                }
            },
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                if (workerHasScheduler) {
                    services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                    services.AddSchemataSchedulingRepositoryStore();
                    services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                        new SequenceNameAdvisor(() => $"http-remote-op-{++seq}")));
                }
            });
        await factory.RunAsync(async ct => {

            if (workerHasScheduler) {
                var reg  = factory.ExecutionServices.GetRequiredService<IScheduledJobRegistry>();
                var opts = factory.ExecutionServices.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
                reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
                var scheduler = factory.ExecutionServices.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
                factory.Own(scheduler.StopAsync);
                await scheduler.StartAsync(ct);
            }

            var dueField = mode == "scheduled" ? $""" "at":"{now.AddMinutes(30):O}", """ : string.Empty;
            var merchantPayload = $$"""
                {
                    "id":"payment-remote-17",
                    "mode":"{{mode}}",
                    {{dueField}}
                    "content":{"contract":"test.bytes.v1","media_type":"application/octet-stream","bytes":"AP8="},
                    "target":{"kind":"recipient","subject":"merchants/acme"},
                    "subject":"payments/payment-remote-17"
                }
                """;

            using (var anon = factory.CreateClient())
            using (var resp = await anon.PostAsync("/v1/push/subscriptions:send", Json(merchantPayload), ct)) {
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }

            using (var restricted = Client(factory, "users/operator", "push.send"))
            using (var resp       = await restricted.PostAsync("/v1/push/subscriptions:send", Json(merchantPayload), ct)) {
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            }

            using var authorized = Client(factory, "users/merchant-op", "push.send", "merchants.acme.notify");
            var before = factory.Broker?.Requests.Count ?? 0;
            using var okResp = await authorized.PostAsync("/v1/push/subscriptions:send", Json(merchantPayload), ct);
            Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
            if (factory.Broker is { } broker) {
                var tag = Assert.Single(broker.Requests.Skip(before)).DeliveryTag;
                Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            }

            using var doc = JsonDocument.Parse(await okResp.Content.ReadAsStringAsync(ct));
            if (workerHasScheduler && mode != "immediate") {
                Assert.Equal("accepted", doc.RootElement.GetProperty("kind").GetString());
                Assert.Equal(mode, doc.RootElement.GetProperty("requested").GetString());
                Assert.Equal(mode, doc.RootElement.GetProperty("actual").GetString());
                var opName = doc.RootElement.GetProperty("operation").GetProperty("name").GetString()!;
                Assert.Equal("payments/payment-remote-17",
                    doc.RootElement.GetProperty("operation").GetProperty("metadata").GetProperty("subject").GetString());

                using var verifyScope = factory.ExecutionServices.CreateScope();
                var execRepo = verifyScope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                var row      = await execRepo.SingleOrDefaultAsync(q => q.Where(x => x.CanonicalName == opName), ct, new(IgnoreCache: true));
                Assert.NotNull(row);
                Assert.Empty(Receiver(factory.ExecutionServices, "partner").Deliveries);
            } else {
                Assert.Equal("executed", doc.RootElement.GetProperty("kind").GetString());
                Assert.Equal(mode, doc.RootElement.GetProperty("requested").GetString());
                Assert.Equal("immediate", doc.RootElement.GetProperty("actual").GetString());
                if (mode == "immediate") {
                    Assert.True(!doc.RootElement.TryGetProperty("fallback_reason", out var fr) || fr.ValueKind == JsonValueKind.Null);
                } else {
                    Assert.Equal("scheduler_unavailable", doc.RootElement.GetProperty("fallback_reason").GetString());
                }

                var attempt = Assert.Single(Receiver(factory.ExecutionServices, "partner").Deliveries);
                Assert.Equal(new byte[] { 0, 255 }, attempt.Delivery.Content.Bytes.ToArray());
                Assert.Equal("pushSubscriptions/wire-partner", attempt.Delivery.Endpoint.Reference);
            }

            if (factory.IsRemote) Assert.Empty(Receiver(factory.Services, "partner").Deliveries);
        });
    }

    [Theory]
    [InlineData(PushDispatchMode.RabbitMqAfter)]
    public async Task Remote_Scheduler_Failures_Cancellation_And_Lost_Reply_Never_Resend_Or_Fall_Back(PushDispatchMode dispatchMode) {
        var now = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
        const string queuedBody = """
            {"id":"n-fail-remote","mode":"queued","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
             "target":{"kind":"broadcast"}}
            """;

        // 1. Registered worker scheduler whose construction fails -> error, 0 warnings, 0 sends, 1 RPC.
        var ctorWarnings = new WarningCounter();
        var ctorFail = new PushDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddSingleton<ILogger<SendPushHandler>>(ctorWarnings);
                services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("scheduler init failed"));
            });
        await ctorFail.RunAsync(async ct => {
            using var client = Client(ctorFail, "users/operator", "push.send");
            using var resp   = await client.PostAsync("/v1/push/subscriptions:send", Json(queuedBody), ct);
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
            Assert.Equal(0, ctorWarnings.Count);
            Assert.Empty(Receiver(ctorFail.ExecutionServices, "ok").Deliveries);
            Assert.Empty(Receiver(ctorFail.Services, "ok").Deliveries);
            Assert.Single(ctorFail.Broker!.Requests);
        });

        // 2. Explicit submission rejection -> domain error preserved, 0 warnings, 0 sends, 1 RPC, 1 submission attempt.
        var rejectWarnings  = new WarningCounter();
        var rejectScheduler = new RejectingScheduler(() => new FailedPreconditionException(args: new Dictionary<string, string?> { ["reason"] = "queue_closed" }));
        var rejectFactory = new PushDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddSingleton<ILogger<SendPushHandler>>(rejectWarnings);
                services.AddSingleton<IScheduler>(rejectScheduler);
            });
        await rejectFactory.RunAsync(async ct => {
            using var client = Client(rejectFactory, "users/operator", "push.send");
            using var resp   = await client.PostAsync("/v1/push/subscriptions:send", Json(queuedBody), ct);
            Assert.Equal(HttpStatusCode.PreconditionFailed, resp.StatusCode);
            Assert.Equal(0, rejectWarnings.Count);
            Assert.Equal(1, rejectScheduler.Submissions);
            Assert.Empty(Receiver(rejectFactory.ExecutionServices, "ok").Deliveries);
            var broker = Assert.IsType<BrokerPair>(rejectFactory.Broker);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
        });

        // 3a. Remote cancellation during submission -> failure (never PushAccepted or immediate fallback), 0 warnings, 0 sends, 1 RPC, 1 submission.
        var remoteCancelWarnings  = new WarningCounter();
        var remoteCancelScheduler = new RejectingScheduler(() => new OperationCanceledException("worker canceled submission"));
        var remoteCancelFactory = new PushDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddSingleton<ILogger<SendPushHandler>>(remoteCancelWarnings);
                services.AddSingleton<IScheduler>(remoteCancelScheduler);
            },
            autoForward: false);
        await remoteCancelFactory.RunAsync(async ct => {
            using var client = Client(remoteCancelFactory, "users/operator", "push.send");
            var broker = Assert.IsType<BrokerPair>(remoteCancelFactory.Broker);
            var call = client.PostAsync("/v1/push/subscriptions:send", Json(queuedBody), ct);
            await broker.DeliverAsync(ct);
            await broker.ReplyAsync(ct);
            using var resp = await call;
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
            Assert.Equal(0, remoteCancelWarnings.Count);
            Assert.Equal(1, remoteCancelScheduler.Submissions);
            Assert.Empty(Receiver(remoteCancelFactory.ExecutionServices, "ok").Deliveries);
            Assert.Equal(Assert.Single(broker.Requests).DeliveryTag, Assert.Single(broker.Rejections));
            Assert.Empty(broker.Acknowledgements);
        });

        // 3b. Explicit caller cancellation ends only the local wait; no fallback, no resend, no second submission.
        var entered            = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker      = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var localCancelWarn    = new WarningCounter();
        var gatedScheduler     = new GatedScheduler(entered, releaseWorker);
        var cancelClock        = new ControllableTime(now);
        var cancelFactory = new PushDispatchFactory(
            dispatchMode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(cancelClock)),
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(cancelClock));
                services.AddSingleton<ILogger<SendPushHandler>>(localCancelWarn);
                services.AddSingleton<IScheduler>(gatedScheduler);
            });
        await cancelFactory.RunAsync(async ct => {
            using var client = Client(cancelFactory, "users/operator", "push.send");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var pending = client.PostAsync("/v1/push/subscriptions:send", Json(queuedBody), cts.Token);
            try {
                await entered.Task.WaitAsync(BrokerPair.Timeout, ct);
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(BrokerPair.Timeout, ct));
            } finally {
                releaseWorker.TrySetResult();
            }

            var broker = Assert.IsType<BrokerPair>(cancelFactory.Broker);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            Assert.Equal(0, localCancelWarn.Count);
            Assert.Equal(1, gatedScheduler.Submissions);
            Assert.Empty(Receiver(cancelFactory.ExecutionServices, "ok").Deliveries);
        });

        var lostClock    = new ControllableTime(now);
        var lostWarnings = new WarningCounter();
        var seq          = 0;
        var lostFactory = new PushDispatchFactory(
            dispatchMode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(lostClock)),
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(lostClock));
                services.AddSingleton<ILogger<SendPushHandler>>(lostWarnings);
                services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                services.AddSchemataSchedulingRepositoryStore();
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                    new SequenceNameAdvisor(() => $"lost-op-{++seq}")));
            },
            rabbitOptions: o => o.RequestTimeoutMs = 2_000,
            autoForward: false);
        await lostFactory.RunAsync(async ct => {
            var reg  = lostFactory.ExecutionServices.GetRequiredService<IScheduledJobRegistry>();
            var opts = lostFactory.ExecutionServices.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
            reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
            var scheduler = lostFactory.ExecutionServices.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
            lostFactory.Own(scheduler.StopAsync);
            await scheduler.StartAsync(ct);

            var broker = Assert.IsType<BrokerPair>(lostFactory.Broker);
            using var httpClient = Client(lostFactory, "users/operator", "push.send");
            var httpTask = httpClient.PostAsync("/v1/push/subscriptions:send", Json("""
                {"id":"n-lost-http","mode":"queued","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
                 "target":{"kind":"broadcast"}}
                """), ct);

            await broker.DeliverAsync(ct).WaitAsync(BrokerPair.Timeout, ct);
            _ = await broker.DropNextReplyAsync(ct).AsTask().WaitAsync(BrokerPair.Timeout, ct);

            var accepted = Assert.Single(await ReadExecutionsAsync());
            Assert.Equal(PushDispatchJob.JobKey, accepted.JobKey);
            Assert.Equal(ExecutionState.Pending, accepted.State);
            Assert.Equal(now.UtcDateTime, accepted.StartTime);

            lostClock.Advance(TimeSpan.FromSeconds(3));
            using var httpResp = await httpTask.WaitAsync(BrokerPair.Timeout, ct);
            Assert.Equal(HttpStatusCode.InternalServerError, httpResp.StatusCode);
            using var error = JsonDocument.Parse(await httpResp.Content.ReadAsStringAsync(ct));
            Assert.Equal("INTERNAL", error.RootElement.GetProperty("error").GetProperty("status").GetString());

            var retained = Assert.Single(await ReadExecutionsAsync());
            Assert.Equal(accepted.Uid, retained.Uid);
            Assert.Equal(ExecutionState.Pending, retained.State);

            async Task<List<SchemataJobExecution>> ReadExecutionsAsync() {
                await using var scope = lostFactory.ExecutionServices.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                return await repository.ListAsync<SchemataJobExecution>(null, ct).ToListAsync(ct);
            }

            Assert.Equal(0, lostWarnings.Count);
            Assert.Empty(Receiver(lostFactory.ExecutionServices, "ok").Deliveries);
            Assert.Empty(Receiver(lostFactory.Services, "ok").Deliveries);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
        });
    }

    [Theory]
    [InlineData(PushDispatchMode.RabbitMqAfter)]
    public async Task Accepted_Remote_Queued_Request_Freezes_Earliest_Deadline_And_Expires_Without_Sending(PushDispatchMode dispatchMode) {
        var now   = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new ControllableTime(now);
        var seq   = 0;
        var contentDeadline = now.AddSeconds(20);

        var factory = new PushDispatchFactory(
            dispatchMode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock)),
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                services.AddKeyedSingleton<IPushContentDeadline>(
                    PushConstants.Content.Bytes,
                    new FixedContentDeadline(contentDeadline));
                services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                services.AddSchemataSchedulingRepositoryStore();
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                    new SequenceNameAdvisor(() => $"remote-ttl-op-{++seq}")));
            });
        await factory.RunAsync(async ct => {

            var reg  = factory.ExecutionServices.GetRequiredService<IScheduledJobRegistry>();
            var opts = factory.ExecutionServices.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
            reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
            var scheduler = factory.ExecutionServices.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
            factory.Own(scheduler.StopAsync);
            await scheduler.StartAsync(ct);

            using var client = Client(factory, "users/operator", "push.send");
            using var queued = await client.PostAsync("/v1/push/subscriptions:send", Json("""
                {"id":"n-remote-ttl","mode":"queued","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
                 "target":{"kind":"broadcast"},
                 "options":{"time_to_live":"00:01:00"}}
                """), ct);
            Assert.Equal(HttpStatusCode.OK, queued.StatusCode);
            var broker = Assert.IsType<BrokerPair>(factory.Broker);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            using var queuedDoc = JsonDocument.Parse(await queued.Content.ReadAsStringAsync(ct));
            var opName = queuedDoc.RootElement.GetProperty("operation").GetProperty("name").GetString()!;

            // Read P4's InitialDelivery.SubmittedAt / ExpiresAt directly from worker execution ArgsJson.
            var hostJson = factory.ExecutionServices.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
            InitialDelivery initial;
            using (var inspectScope = factory.ExecutionServices.CreateScope()) {
                var execRepo = inspectScope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                var row      = await execRepo.SingleOrDefaultAsync(q => q.Where(x => x.CanonicalName == opName), ct, new(IgnoreCache: true));
                Assert.NotNull(row);
                Assert.NotNull(row.ArgsJson);
                initial = Assert.IsType<InitialDelivery>(JsonSerializer.Deserialize<PushDeliveryPlan>(row.ArgsJson, hostJson));
            }

            Assert.Equal(now, initial.SubmittedAt);
            Assert.Equal(contentDeadline, initial.ExpiresAt);

            // Advance the shared controllable clock to the exact frozen ExpiresAt before manual claim.
            clock.Advance(contentDeadline - now);
            await factory.ExecutionServices.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
                         .DispatchPendingAsync(ct);

            var op = await factory.ExecutionServices.GetRequiredService<IOperationService>().GetAsync(opName, ct);
            Assert.NotNull(op);
            Assert.True(op.Done);
            var report = Assert.IsType<PushReport>(JsonSerializer.Deserialize<PushReport>(op.Response!.Output!, hostJson));
            Assert.Equal(new[] { "pushSubscriptions/wire-later", "pushSubscriptions/wire-ok" },
                report.Outcomes.Select(outcome => outcome.Endpoint.Reference).Order(StringComparer.Ordinal));
            Assert.All(report.Outcomes, outcome => {
                Assert.Equal(TransportStatus.Expired, outcome.Result.Status);
                Assert.Null(outcome.Attempt);
                Assert.Null(outcome.StartedAt);
            });
            foreach (var provider in new[] { "ok", "later" }) {
                Assert.Empty(Receiver(factory.ExecutionServices, provider).Deliveries);
                Assert.Empty(Receiver(factory.Services, provider).Deliveries);
            }

            using (var afterScope = factory.ExecutionServices.CreateScope()) {
                var allRows = await afterScope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>()
                                              .ListAsync<SchemataJobExecution>(null, ct)
                                              .ToListAsync(ct);
                Assert.Single(allRows);
            }
        });
    }

    [Fact]
    public async Task Explicit_Application_Dispatcher_Override_Stays_Active_When_RabbitMq_Is_Registered() {
        var customDispatcher = new InterceptingDispatcher();
        var factory = new PushDispatchFactory(
            PushDispatchMode.RabbitMqAfter,
            clientConfigure: services => services.Replace(ServiceDescriptor.Scoped<IRequestDispatcher>(_ => customDispatcher)));
        await factory.RunAsync(async ct => {
            using var client = Client(factory, "users/operator", "push.send");
            using var resp   = await client.PostAsync("/v1/push/subscriptions:send", Json("""
                {"id":"n-override","mode":"immediate","content":{"contract":"push.bytes.v1","media_type":"application/octet-stream","bytes":"AQ=="},
                 "target":{"kind":"broadcast"}}
                """), ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var executed = Assert.IsType<PushExecuted>(await resp.Content.ReadFromJsonAsync<PushResult>(SchemataJson.Default, ct));
            Assert.Equal("application-dispatch", executed.Report.NotificationId);
            Assert.Equal(PushSummary.Unmatched, executed.Report.Summary);
            Assert.Equal("n-override", Assert.Single(customDispatcher.Requests));
            Assert.Empty(factory.Broker!.Requests);
            Assert.Empty(Receiver(factory.ExecutionServices, "ok").Deliveries);
        });
    }

    private sealed class AllowCreatePushAccessProvider
        : Schemata.Security.Skeleton.IAccessProvider<SchemataPushSubscription, CreatePushControlRequest>
    {
        public Task<Schemata.Security.Skeleton.AccessDecision> HasAccessAsync(
            SchemataPushSubscription?                               entity,
            Schemata.Security.Skeleton.AccessContext<CreatePushControlRequest> context,
            System.Security.Claims.ClaimsPrincipal?                 principal,
            CancellationToken                                       ct = default
        ) => Task.FromResult(Schemata.Security.Skeleton.AccessDecision.Allowed);
    }

    private sealed class BlockCreate : IRepositoryAddAdvisor<SchemataPushSubscription>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription entity, MutationOptions options, CancellationToken ct
        ) => Task.FromResult(entity.Provider == "blocked" ? AdviseResult.Block : AdviseResult.Continue);
    }

    private sealed class BlockRemove : IRepositoryRemoveAdvisor<SchemataPushSubscription>
    {
        public int Order => AdviceRemoveSoftDelete.DefaultOrder - 1;

        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription entity, MutationOptions options, CancellationToken ct
        ) => Task.FromResult(entity.ProviderKey == "retained" ? AdviseResult.Block : AdviseResult.Continue);
    }

    private sealed class SequenceNameAdvisor(Func<string> next) : IRepositoryAddAdvisor<SchemataJobExecution>
    {
        public int Order => 0;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext ctx, IRepository<SchemataJobExecution> repo, SchemataJobExecution entity,
            MutationOptions options, CancellationToken ct
        ) {
            entity.Name ??= next();
            return Task.FromResult(AdviseResult.Continue);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _now = utcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class WarningCounter : ILogger<SendPushHandler>
    {
        public int Count { get; private set; }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
            if (logLevel == LogLevel.Warning) Count++;
        }
    }

    private sealed class BlockingScheduler(TaskCompletionSource entered, TaskCompletionSource<bool> tokenCanceled) : IScheduler
    {
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, AdviceContext parent, CancellationToken ct, ScheduleRevision? expected = null) => Task.CompletedTask;
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct) where TJobType : class, IScheduledJob =>
            BlockAsync(ct);
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, AdviceContext parent, CancellationToken ct) where TJobType : class, IScheduledJob =>
            BlockAsync(ct);

        private async Task<SchemataJobExecution> BlockAsync(CancellationToken ct) {
            entered.TrySetResult();
            try {
                await Task.Delay(Timeout.Infinite, ct);
            } catch (OperationCanceledException) {
                tokenCanceled.TrySetResult(true);
                throw;
            }
            return new SchemataJobExecution();
        }
    }

    private static RecordingTransport Receiver(WebApplicationFactory<Program> factory, string name) =>
        Receiver(factory.Services, name);

    private static RecordingTransport Receiver(IServiceProvider services, string name) =>
        (RecordingTransport)services.GetRequiredKeyedService<IPushTransport>(name);

    private sealed class RejectingScheduler(Func<Exception> exceptionFactory) : IScheduler
    {
        public int Submissions { get; private set; }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, AdviceContext parent, CancellationToken ct, ScheduleRevision? expected = null) => Task.CompletedTask;
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct) where TJobType : class, IScheduledJob {
            Submissions++;
            return Task.FromException<SchemataJobExecution>(exceptionFactory());
        }
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, AdviceContext parent, CancellationToken ct) where TJobType : class, IScheduledJob {
            Submissions++;
            return Task.FromException<SchemataJobExecution>(exceptionFactory());
        }
    }

    private sealed class GatedScheduler(TaskCompletionSource entered, TaskCompletionSource release) : IScheduler
    {
        public int Submissions { get; private set; }
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, CancellationToken ct) => Task.CompletedTask;
        public Task UnscheduleAsync(string job, AdviceContext parent, CancellationToken ct, ScheduleRevision? expected = null) => Task.CompletedTask;
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct) where TJobType : class, IScheduledJob => GateAsync();
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, AdviceContext parent, CancellationToken ct) where TJobType : class, IScheduledJob => GateAsync();

        private async Task<SchemataJobExecution> GateAsync() {
            Submissions++;
            entered.TrySetResult();
            await release.Task;
            return new SchemataJobExecution { Name = "gated", CanonicalName = "operations/gated", State = ExecutionState.Pending };
        }
    }

    private sealed class FixedContentDeadline(DateTimeOffset expiresAt) : IPushContentDeadline
    {
        public DateTimeOffset? GetExpiresAt(PushContent content) => expiresAt;
    }

    private sealed class InterceptingDispatcher : IRequestDispatcher
    {
        public List<string?> Requests { get; } = [];

        public Task<TResponse> SendAsync<TRequest, TResponse>(TRequest request, CancellationToken ct = default)
            where TRequest : IRequest<TResponse> {
            if (request is SendPushControlRequest control) {
                Requests.Add(control.Request.Id);
                const string id = "application-dispatch";
                var report = new PushReport(id, PushSummary.Unmatched, []);
                object result = new PushExecuted(id, PushMode.Immediate, report);
                return Task.FromResult((TResponse)result);
            }

            throw new NotSupportedException(typeof(TRequest).Name);
        }
    }

    private static HttpClient Client(WebApplicationFactory<Program> factory, string owner, params string[] permissions) {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Owner", owner);
        if (permissions.Length > 0) client.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", permissions));
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
