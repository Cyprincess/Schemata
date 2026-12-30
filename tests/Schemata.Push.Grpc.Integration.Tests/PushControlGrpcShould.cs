using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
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
using Schemata.Push.CloudEvents;
using Schemata.Push.Foundation;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Grpc.Integration.Tests.Fixtures;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;
using Schemata.Push.StandardWebhooks;
using Schemata.Security.Foundation;
using Schemata.Security.Skeleton;
using Schemata.Scheduling.Foundation;
using Schemata.Scheduling.Foundation.Runtime;
using Schemata.Scheduling.Skeleton;
using Schemata.Scheduling.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Grpc.Integration.Tests;

public sealed class PushControlGrpcShould
{
    private const string ApplicationOwner = "applications/billing";
    private const string ApplicationOperator = "users/application-operator";

    private sealed class Factory(Action<IServiceCollection>? configure = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) {
            builder.UseEnvironment("Testing");
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.ConfigureServices(services => {
                services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryAddAdvisor<SchemataPushSubscription>, BlockCreate>());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryUpdateAdvisor<SchemataPushSubscription>, VetoRestore>());
                services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<SchemataPushSubscription>, BlockRemove>());
                configure?.Invoke(services);
            });
        }
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Immediate, "payment.authorized")]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Immediate, "payment.authorized")]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Queued, "payment.authorized")]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Scheduled, "payment.authorized")]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Scheduled, null)]
    public async Task Send_One_Business_Notification_Through_Both_Protocols_Over_Grpc(
        PushGrpcDispatchMode mode, PushWireMode delivery, string? topic
    ) {
        await using var pair = await PushProtocolPair.StartAsync();
        var factory = new PushGrpcDispatchFactory(mode, clientConfigure: pair.ConfigureClock, workerConfigure: pair.Configure);
        await factory.RunAsync(async ct => {
            var bindings = await pair.EnrollAsync(factory.ExecutionServices, ct);
            using var client = Client(factory, "users/operator", "push.send");
            var request = pair.Request(bindings, delivery.ToString().ToLowerInvariant(), topic);
            var content = Assert.IsType<PushControlContent>(request.Content);
            var target = Assert.IsType<PushControlTarget>(request.Target);
            var result = await client.SendAsync(new SendPushCommand {
                Id = request.Id, Mode = delivery, At = request.At?.UtcDateTime,
                Content = new() { Contract = content.Contract!, MediaType = content.MediaType!, Bytes = content.Bytes },
                Target = new() {
                    Kind = PushTargetKind.Fixed, Topic = target.Topic,
                    Endpoints = target.Endpoints!.Select(endpoint => new SubscriptionRefMessage {
                        Subscription = endpoint.Subscription, BindingVersion = endpoint.BindingVersion.ToString(),
                    }).ToList(),
                },
                Subject = request.Subject, Source = request.Source, OccurredAt = request.OccurredAt?.UtcDateTime,
            }, new CallOptions(cancellationToken: ct));
            pair.AssertSafe(JsonSerializer.Serialize(result));
            if (delivery == PushWireMode.Immediate) {
                Assert.Equal(2, Assert.IsType<PushReportMessage>(result.Report).Outcomes.Count);
            } else {
                var operation = Assert.IsType<PushOperationMessage>(result.Operation);
                Assert.Equal(delivery, result.Actual);
                await pair.DispatchAsync(factory.ExecutionServices, Assert.IsType<string>(operation.CanonicalName), request.Mode!, topic, ct);
            }
            pair.AssertProtocolRequests(topic);
            if (factory.Broker is { } broker) {
                var tag = Assert.Single(broker.Requests).DeliveryTag;
                Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            }
        });
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    public async Task Membership_Actions_Keep_Channel_And_Topic_Separate_Over_Grpc(PushGrpcDispatchMode mode) {
        var factory = new PushGrpcDispatchFactory(mode,
            workerConfigure: services => services.AddSingleton(Mock.Of<IPushSubscriptionMembershipPolicy>()));
        await factory.RunAsync(async ct => {
            using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get",
                "push.subscriptions.joinChannel", "push.subscriptions.leaveChannel",
                "push.subscriptions.subscribeTopic", "push.subscriptions.unsubscribeTopic");
            var options = new CallOptions(cancellationToken: ct);
            var before = await alice.CreateAsync(new() { Provider = "fcm", ProviderKey = "device" }, options);
            ChangePushMembershipCommand Change(PushSubscriptionView current, string stamp) => new() {
                Subscription = current.CanonicalName, BindingVersion = current.BindingVersion, Timestamp = stamp, Value = "ops",
            };

            var malformed = await Assert.ThrowsAsync<RpcException>(() => alice.JoinChannelAsync(Change(before, "not-a-guid"), options));
            Assert.Equal(StatusCode.InvalidArgument, malformed.StatusCode);

            var joined = await alice.JoinChannelAsync(Change(before, before.Timestamp), options);
            var conflict = await Assert.ThrowsAsync<RpcException>(() => alice.SubscribeTopicAsync(Change(joined, before.Timestamp), options));
            Assert.Equal(StatusCode.Aborted, conflict.StatusCode);
            var subscribed = await alice.SubscribeTopicAsync(Change(joined, joined.Timestamp), options);

            using var bob = Client(factory, "users/bob", "push.subscriptions.leaveChannel");
            var hidden = await Assert.ThrowsAsync<RpcException>(() => bob.LeaveChannelAsync(Change(subscribed, subscribed.Timestamp), options));
            Assert.Equal(StatusCode.NotFound, hidden.StatusCode);

            var left = await alice.LeaveChannelAsync(Change(subscribed, subscribed.Timestamp), options);
            Assert.Empty(left.Channels);
            Assert.Equal(["ops"], left.Topics);
            Assert.Equal(before.BindingVersion, left.BindingVersion);
            var unsubscribed = await alice.UnsubscribeTopicAsync(Change(left, left.Timestamp), options);
            Assert.Empty(unsubscribed.Topics);
            Assert.NotEqual(left.Timestamp, unsubscribed.Timestamp);
            var row = Assert.Single((await alice.ListAsync(new(), options)).Subscriptions);
            Assert.Empty(row.Channels);
            Assert.Empty(row.Topics);
            Assert.Equal(unsubscribed.Timestamp, row.Timestamp);
        });
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    public async Task An_Authorized_Operator_Can_Pause_And_Resume_One_Exact_Binding_Over_Grpc(PushGrpcDispatchMode mode) {
        await using var pair = await PushProtocolPair.StartAsync();
        var factory = new PushGrpcDispatchFactory(mode, workerConfigure: services => {
            pair.Configure(services);
            services.AddSingleton<IPushOwnerResolver>(new ApplicationOwnerResolver("users/alice"));
        });
        await factory.RunAsync(async ct => {
            var bindings = await pair.EnrollAsync(factory.ExecutionServices, ct);
            using var owner = Client(factory, "users/alice", "push.subscriptions.get");
            using var operatorClient = Client(factory, "users/application-operator", "push.subscriptions.pause",
                "push.subscriptions.resume", "push.send");
            var options = new CallOptions(cancellationToken: ct);
            var cloud = Assert.Single((await owner.ListAsync(new(), options)).Subscriptions,
                row => row.CanonicalName == bindings[0].Subscription);
            var request = ChangeCommand(cloud);
            var denied = await Assert.ThrowsAsync<RpcException>(() => owner.PauseAsync(request, options));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
            var paused = await operatorClient.PauseAsync(request, options);
            Assert.True(paused.Paused);
            Assert.Equal(cloud.BindingVersion, paused.BindingVersion);
            Assert.NotEqual(cloud.Timestamp, paused.Timestamp);

            var sent = await operatorClient.SendAsync(new() {
                Id = "payment-17", Mode = PushWireMode.Immediate, Source = "/billing",
                Target = new() { Kind = PushTargetKind.Fixed, Topic = "payment.authorized",
                    Endpoints = bindings.Select(endpoint => new SubscriptionRefMessage {
                        Subscription = endpoint.Subscription, BindingVersion = endpoint.BindingVersion.ToString(),
                    }).ToList(),
                },
                Content = new() { Contract = PushConstants.Content.Json, MediaType = PushConstants.MediaTypes.Json, Bytes = "{\"amount\":19}"u8.ToArray() },
            }, options);
            Assert.Equal(2, Assert.IsType<PushReportMessage>(sent.Report).Outcomes.Count);
            pair.AssertProtocolRequests(null);
            var stale = await Assert.ThrowsAsync<RpcException>(() => operatorClient.ResumeAsync(request, options));
            Assert.Equal(StatusCode.Aborted, stale.StatusCode);
            var resumed = await operatorClient.ResumeAsync(ChangeCommand(paused), options);
            pair.AssertSafe(JsonSerializer.Serialize(resumed));
            Assert.False(resumed.Paused);
            Assert.Equal(cloud.BindingVersion, resumed.BindingVersion);
        });
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    public async Task Http_Rotation_And_Grpc_Rebinding_Change_Only_The_Authorized_Revision(PushGrpcDispatchMode mode) {
        await using var pair = await PushProtocolPair.StartAsync();
        var factory = new PushGrpcDispatchFactory(mode, workerConfigure: pair.Configure);
        await factory.RunAsync(async ct => {
            var bindings = await pair.EnrollAsync(factory.ExecutionServices, ct);
            using var rpc = Client(factory, "users/alice", "push.subscriptions.get", "push.subscriptions.rebind");
            using var http = factory.CreateClient();
            http.DefaultRequestHeaders.Add("X-Owner", "users/alice");
            http.DefaultRequestHeaders.Add("X-Permissions", "push.subscriptions.rotate,push.send");
            var options = new CallOptions(cancellationToken: ct);
            var initial = Assert.Single((await rpc.ListAsync(new(), options)).Subscriptions,
                row => row.CanonicalName == bindings[1].Subscription);
            var rotateKey = "rotated-test-webhooks-key!"u8.ToArray();
            var rotateSecret = "whsec_" + Convert.ToBase64String(rotateKey);
            using var rotated = await http.PostAsJsonAsync("/v1/push/subscriptions:rotate", new {
                Subscription = initial.CanonicalName, initial.BindingVersion, initial.Timestamp,
                Registration = new { Binding = new { Address = pair.StandardAddress, Credentials = new { whsec = rotateSecret } } },
            }, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
            var body = await rotated.Content.ReadAsStringAsync(ct);
            Assert.DoesNotContain(rotateSecret, body);
            pair.AssertSafe(body);
            var current = Assert.Single((await rpc.ListAsync(new(), options)).Subscriptions,
                row => row.CanonicalName == initial.CanonicalName);
            Assert.Equal(initial.BindingVersion, current.BindingVersion);
            Assert.NotEqual(initial.Timestamp, current.Timestamp);
            using (var sent = await http.PostAsJsonAsync("/v1/push/subscriptions:send",
                       pair.Request([bindings[1]], "immediate", null), SchemataJson.Default, ct)) {
                Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
                pair.AssertProtocolRequests(null, rotateKey);
            }

            var replacement = ChangeCommand(current);
            replacement.Registration = new() { Address = pair.StandardAddress, Credentials = { ["whsec"] = rotateSecret } };
            var rebound = await rpc.RebindAsync(replacement, options);
            Assert.Equal(initial.CanonicalName, rebound.CanonicalName);
            Assert.NotEqual(initial.BindingVersion, rebound.BindingVersion);
            Assert.DoesNotContain(rotateSecret, JsonSerializer.Serialize(rebound));
            pair.ClearPosts();
            using var stale = await http.PostAsJsonAsync("/v1/push/subscriptions:send",
                pair.Request([bindings[1]], "immediate", null), SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
            using var staleBody = JsonDocument.Parse(await stale.Content.ReadAsStringAsync(ct));
            Assert.Empty(staleBody.RootElement.GetProperty("report").GetProperty("outcomes").EnumerateArray());
            using var currentSend = await http.PostAsJsonAsync("/v1/push/subscriptions:send",
                pair.Request([new(rebound.CanonicalName, Guid.Parse(rebound.BindingVersion))], "immediate", null),
                SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, currentSend.StatusCode);
            pair.AssertProtocolRequests(null, rotateKey);
        });
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    public async Task Http_And_Grpc_Select_The_Same_Explicit_Channel_And_Honor_Operator_Revocation(PushGrpcDispatchMode mode) {
        await using var pair = await PushProtocolPair.StartAsync();
        var factory = new PushGrpcDispatchFactory(mode, workerConfigure: services => {
            pair.Configure(services);
            services.AddSingleton<IPushOwnerResolver>(new ApplicationOwnerResolver(ApplicationOwner));
            services.AddSingleton<IPushSubscriptionMembershipPolicy, ManagedChannelPolicy>();
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy, ApplicationEnrollmentPolicy>(CloudEventsConstants.Provider);
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy, ApplicationEnrollmentPolicy>(StandardWebhookConstants.Provider);
        });
        await factory.RunAsync(async ct => {
            await PushProtocolPair.StartSchedulerAsync(factory.ExecutionServices, ct);
            using var owner = Client(factory, ApplicationOwner, "push.subscriptions.get", "push.send");
            using var delegateRpc = Client(factory, ApplicationOperator, PushPolicies.Create, PushPolicies.JoinChannel, PushPolicies.LeaveChannel);
            using var unrelated = Client(factory, "users/alice", PushPolicies.List);
            using var enrollmentHttp = factory.CreateClient();
            enrollmentHttp.DefaultRequestHeaders.Add("X-Owner", ApplicationOperator);
            enrollmentHttp.DefaultRequestHeaders.Add("X-Permissions", PushPolicies.Create);
            using var http = factory.CreateClient();
            http.DefaultRequestHeaders.Add("X-Owner", ApplicationOwner);
            http.DefaultRequestHeaders.Add("X-Permissions", "push.subscriptions.get,push.send");
            var options = new CallOptions(cancellationToken: ct);

            using var created = await enrollmentHttp.PostAsJsonAsync("/v1/push/subscriptions", new CreatePushSubscriptionRequest {
                Provider = CloudEventsConstants.Provider,
                ProviderKey = "cloud",
                Metadata = new() { [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Http },
                Registration = new(new(pair.CloudAddress)),
            }, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var createdBody = await created.Content.ReadAsStringAsync(ct);
            pair.AssertSafe(createdBody);
            var cloudCreated = Assert.IsType<PushSubscriptionInfo>(JsonSerializer.Deserialize<PushSubscriptionInfo>(createdBody, SchemataJson.Default));
            var standardCreated = await delegateRpc.CreateAsync(new() {
                Provider = StandardWebhookConstants.Provider,
                ProviderKey = "standard",
                Registration = new() { Address = pair.StandardAddress, Credentials = { ["whsec"] = PushProtocolPair.Credential } },
            }, options);
            pair.AssertSafe(JsonSerializer.Serialize(standardCreated));
            var members = (await owner.ListAsync(new(), options)).Subscriptions;
            var cloud = Assert.Single(members, row => row.CanonicalName == cloudCreated.CanonicalName);
            var standard = Assert.Single(members, row => row.CanonicalName == standardCreated.CanonicalName);
            Assert.Equal(cloudCreated.BindingVersion, Guid.Parse(cloud.BindingVersion));
            Assert.Equal(standardCreated.BindingVersion, standard.BindingVersion);
            var bindings = new[] {
                new SubscriptionRef(cloud.CanonicalName, Guid.Parse(cloud.BindingVersion)),
                new SubscriptionRef(standard.CanonicalName, Guid.Parse(standard.BindingVersion)),
            };
            using var before = await http.GetAsync("/v1/push/subscriptions", ct);
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            var beforeBody = await before.Content.ReadAsStringAsync(ct);
            pair.AssertSafe(beforeBody);
            var collection = Assert.IsType<PushSubscriptionPage<PushSubscriptionInfo>>(
                JsonSerializer.Deserialize<PushSubscriptionPage<PushSubscriptionInfo>>(beforeBody, SchemataJson.Default));
            Assert.Equal(bindings.Select(binding => binding.Subscription).Order(), collection.Subscriptions.Select(row => row.CanonicalName).Order());
            var foreign = await unrelated.ListAsync(new(), options);
            Assert.DoesNotContain(foreign.Subscriptions, row => row.CanonicalName == cloud.CanonicalName || row.CanonicalName == standard.CanonicalName);
            var joinedCloud = await delegateRpc.JoinChannelAsync(Membership(cloud), options);
            var joinedStandard = await delegateRpc.JoinChannelAsync(Membership(standard), options);

            var request = pair.Request(bindings, "immediate", "payment.authorized");
            request.Target = new(Kind: "channel", Topic: "payment.authorized", Channel: "ops");
            using var response = await http.PostAsJsonAsync("/v1/push/subscriptions:send", request, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadAsStringAsync(ct);
            pair.AssertSafe(body);
            var httpDispatch = Assert.IsType<PushExecuted>(JsonSerializer.Deserialize<PushResult>(body, SchemataJson.Default));
            var expected = bindings.Select(endpoint => endpoint.Subscription).Order(StringComparer.Ordinal);
            Assert.Equal(expected, httpDispatch.Report.Outcomes.Select(outcome => outcome.Endpoint.Reference).Order(StringComparer.Ordinal));
            pair.AssertProtocolRequests("payment.authorized");
            pair.ClearPosts();

            var command = new SendPushCommand {
                Id = request.Id, Mode = PushWireMode.Immediate, Source = request.Source,
                Subject = request.Subject, OccurredAt = request.OccurredAt?.UtcDateTime,
                Target = new() { Kind = PushTargetKind.Channel, Channel = "ops", Topic = "payment.authorized" },
                Content = new() { Contract = PushConstants.Content.Json, MediaType = PushConstants.MediaTypes.Json, Bytes = "{\"amount\":19}"u8.ToArray() },
            };
            var grpcDispatch = await owner.SendAsync(command, options);
            Assert.Equal(expected, grpcDispatch.Report!.Outcomes.Select(outcome => outcome.Endpoint!.Reference).Order(StringComparer.Ordinal));
            pair.AssertProtocolRequests("payment.authorized");
            pair.ClearPosts();

            var denied = await Assert.ThrowsAsync<RpcException>(() => owner.LeaveChannelAsync(Membership(joinedCloud), options));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
            var left = await delegateRpc.LeaveChannelAsync(Membership(joinedCloud), options);
            Assert.Equal(cloud.BindingVersion, left.BindingVersion);
            Assert.Empty(left.Channels);
            var list = Assert.IsType<PushSubscriptionPage<PushSubscriptionInfo>>(await http.GetFromJsonAsync<
                PushSubscriptionPage<PushSubscriptionInfo>>("/v1/push/subscriptions", SchemataJson.Default, ct));
            Assert.Empty(Assert.Single(list.Subscriptions, row => row.CanonicalName == cloud.CanonicalName).Channels);
            Assert.Equal(["ops"], Assert.Single(list.Subscriptions, row => row.CanonicalName == joinedStandard.CanonicalName).Channels);
            var after = await owner.SendAsync(command, options);
            Assert.Equal(standard.CanonicalName, Assert.Single(after.Report!.Outcomes).Endpoint?.Reference);
            pair.AssertProtocolRequests(null);
            pair.ClearPosts();

            command.Mode = PushWireMode.Queued;
            var noRpcSend = await Assert.ThrowsAsync<RpcException>(() => delegateRpc.SendAsync(command, options));
            Assert.Equal(StatusCode.PermissionDenied, noRpcSend.StatusCode);
            http.DefaultRequestHeaders.Remove("X-Permissions");
            http.DefaultRequestHeaders.Add("X-Permissions", "push.subscriptions.get");
            request.Mode = "queued";
            using var noHttpSend = await http.PostAsJsonAsync("/v1/push/subscriptions:send", request, SchemataJson.Default, ct);
            Assert.Equal(HttpStatusCode.Forbidden, noHttpSend.StatusCode);
            await using var scope = factory.ExecutionServices.CreateAsyncScope();
            var jobs = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
            Assert.Equal(0, await jobs.CountAsync(q => q, ct));
            pair.AssertNoProtocolRequests();
        });

        static ChangePushMembershipCommand Membership(PushSubscriptionView row) => new() {
            Subscription = row.CanonicalName, BindingVersion = row.BindingVersion, Timestamp = row.Timestamp, Value = "ops",
        };
    }

    private sealed class ManagedChannelPolicy : IPushSubscriptionMembershipPolicy
    {
        public ValueTask AuthorizeJoinAsync(System.Security.Claims.ClaimsPrincipal? principal, string owner, string provider,
            IReadOnlyList<string> channels, IReadOnlyList<string> topics, CancellationToken ct = default) =>
            owner == ApplicationOwner && new DefaultPushOwnerResolver().Resolve(principal) == ApplicationOperator
             && channels.SequenceEqual(["ops"]) && topics.Count == 0
                ? ValueTask.CompletedTask : throw new PermissionDeniedException();
    }

    private static ChangePushSubscriptionCommand ChangeCommand(PushSubscriptionView row) => new() {
        Subscription = row.CanonicalName, BindingVersion = row.BindingVersion, Timestamp = row.Timestamp,
    };

    private static DeletePushSubscriptionCommand DeleteCommand(PushSubscriptionView row) => new() {
        Subscription = row.CanonicalName, BindingVersion = row.BindingVersion, Timestamp = row.Timestamp,
    };

    private sealed class ApplicationEnrollmentPolicy : IPushSubscriptionControlPolicy
    {
        public ValueTask AuthorizeCreateAsync(System.Security.Claims.ClaimsPrincipal? principal, string owner, string providerKey,
            IReadOnlyDictionary<string, string?>? metadata, CancellationToken ct = default) =>
            owner == ApplicationOwner && new DefaultPushOwnerResolver().Resolve(principal) == ApplicationOperator
                ? ValueTask.CompletedTask : throw new PermissionDeniedException();
    }

    private sealed class ApplicationOwnerResolver(string delegatedOwner) : IPushOwnerResolver
    {
        private readonly DefaultPushOwnerResolver _owners = new();
        public string? Resolve(System.Security.Claims.ClaimsPrincipal? principal) {
            var owner = _owners.Resolve(principal);
            return owner == ApplicationOperator ? delegatedOwner : owner;
        }
    }

    [Fact]
    public async Task Managed_Create_Persists_Explicit_Memberships_And_Returns_Safe_View() {
        using var factory = new Factory(services => {
            services.AddKeyedSingleton<IPushRegistrationValidator>("fcm", Mock.Of<IPushRegistrationValidator>());
            services.AddSingleton(Mock.Of<IPushSubscriptionMembershipPolicy>());
        });
        using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get");
        var created = await alice.CreateAsync(new() {
            Provider = "fcm", ProviderKey = "browser",
            Registration = new() { Address = "https://example.test/device-secret", Channels = ["ops", "ops"], Topics = ["alerts"] },
        });

        Assert.Equal(["ops"], created.Channels);
        Assert.Equal(["alerts"], created.Topics);
        Assert.True(Guid.TryParse(created.Timestamp, out var timestamp) && timestamp != Guid.Empty);
        var row = Assert.Single((await alice.ListAsync(new())).Subscriptions);
        Assert.Equal(created.CanonicalName, row.CanonicalName);
        Assert.Equal(["ops"], row.Channels);
        Assert.Equal(["alerts"], row.Topics);
        Assert.DoesNotContain("device-secret", JsonSerializer.Serialize(row));
    }

    [Fact]
    public async Task Derive_Owner_On_The_Server_Expose_BindingVersion_And_Never_Return_Credentials() {
        using var factory = new Factory();
        using var alice   = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get", "push.subscriptions.delete");

        var created = await alice.CreateAsync(new CreatePushSubscriptionCommand {
            Provider = "fcm", ProviderKey = "device-secret", Metadata = { ["topic"] = "news" },
        });

        Assert.NotEqual(string.Empty, created.Uid);
        Assert.NotEqual(string.Empty, created.CanonicalName);
        Assert.Equal("fcm", created.Provider);
        Assert.True(Guid.TryParse(created.BindingVersion, out var v1) && v1 != Guid.Empty);
        Assert.NotNull(created.CreateTime);

        var listed = await alice.ListAsync(new() { Provider = "fcm" });
        var row    = Assert.Single(listed.Subscriptions);
        Assert.Equal(created.Uid, row.Uid);
        Assert.Equal(created.BindingVersion, row.BindingVersion);
        Assert.Equal("fcm", row.Provider);

        using var bob = Client(factory, "users/bob", "push.subscriptions.get");
        Assert.Empty((await bob.ListAsync(new())).Subscriptions);

        var denied = await Assert.ThrowsAsync<RpcException>(() => bob.DeleteAsync(DeleteCommand(created)));
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);

        _ = await alice.DeleteAsync(DeleteCommand(created));
        Assert.Empty((await alice.ListAsync(new())).Subscriptions);

        var restored = await alice.CreateAsync(new CreatePushSubscriptionCommand {
            Provider = "fcm", ProviderKey = "device-secret", Metadata = { ["topic"] = "restored" },
        });
        Assert.Equal(created.Uid, restored.Uid);
        Assert.True(Guid.TryParse(restored.BindingVersion, out var v2) && v2 != Guid.Empty && v2 != v1);
    }

    [Fact]
    public async Task Personal_Subscription_Policy_Denies_Unopted_Providers_And_Revoked_Restores_With_PermissionDenied() {
        var allowRestore = true;
        using var factory = new Factory(services => {
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy>(
                "fcm",
                new PersonalSubscriptionPolicy((_, _, _) => allowRestore));
        });
        using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.delete");

        // Unopted provider ("partner" has transport + Send policy, no personal subscription policy) -> PermissionDenied
        var unopted = await Assert.ThrowsAsync<RpcException>(() => alice.CreateAsync(new() { Provider = "partner", ProviderKey = "ep-1" }));
        Assert.Equal(StatusCode.PermissionDenied, unopted.StatusCode);

        // Disallowed credentials in metadata -> PermissionDenied
        var creds = await Assert.ThrowsAsync<RpcException>(() => alice.CreateAsync(new() {
            Provider = "fcm", ProviderKey = "ep-1", Metadata = { ["p256dh"] = "secret" },
        }));
        Assert.Equal(StatusCode.PermissionDenied, creds.StatusCode);

        var created = await alice.CreateAsync(new() { Provider = "fcm", ProviderKey = "ep-1", Metadata = { ["label"] = "orig" } });
        var v1      = Guid.Parse(created.BindingVersion);
        await alice.DeleteAsync(DeleteCommand(created));

        allowRestore = false;
        var denied = await Assert.ThrowsAsync<RpcException>(() => alice.CreateAsync(new() {
            Provider = "fcm", ProviderKey = "ep-1", Metadata = { ["label"] = "hacked" },
        }));
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);

        using var scope = factory.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PushGrpcDbContext>>().CreateDbContextAsync();
        var row = Assert.Single(await db.Subscriptions.AsNoTracking().Where(candidate => candidate.Owner == "users/alice").ToArrayAsync());
        Assert.NotNull(row.DeleteTime);
        Assert.Equal(v1, row.BindingVersion);
        Assert.Equal("orig", row.Metadata?["label"]);
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    [Trait("Layer", "Integration")]
    public async Task Keep_The_Filter_And_Allow_A_New_Page_Size(PushGrpcDispatchMode mode) {
        var factory = new PushGrpcDispatchFactory(mode, workerConfigure: services =>
            services.AddKeyedSingleton<IPushSubscriptionControlPolicy>("sms", new PersonalSubscriptionPolicy()));
        await factory.RunAsync(async ct => {
            using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get");
            var options = new CallOptions(cancellationToken: ct);
            var expected = new string[3];
            for (var i = 0; i < expected.Length; i++) {
                var row = await alice.CreateAsync(new() { Provider = "fcm", ProviderKey = $"device-{i}" }, options);
                expected[i] = row.Uid;
            }

            using var bobCreator = Client(factory, "users/bob", "push.subscriptions.create");
            for (var i = 0; i < 2; i++) {
                var alternateProvider = await alice.CreateAsync(new() { Provider = "sms", ProviderKey = $"device-{i}" }, options);
                var alternateOwner = await bobCreator.CreateAsync(new() { Provider = "fcm", ProviderKey = $"device-{i}" }, options);
                Assert.NotEmpty(alternateProvider.Uid);
                Assert.NotEmpty(alternateOwner.Uid);
            }

            var first = await alice.ListAsync(new() { Provider = "fcm", PageSize = 1 }, options);
            var head = Assert.Single(first.Subscriptions);
            Assert.NotNull(first.NextPageToken);
            Assert.NotEmpty(first.NextPageToken);

            using var bob = Client(factory, "users/bob", "push.subscriptions.get");
            await Reject(bob, "fcm", first.NextPageToken, StatusCode.InvalidArgument);
            await Reject(alice, "sms", first.NextPageToken, StatusCode.InvalidArgument);
            await Reject(alice, "fcm", first.NextPageToken + "!", StatusCode.InvalidArgument);
            using var revoked = Client(factory, "users/alice", "push.subscriptions.create");
            await Reject(revoked, "fcm", first.NextPageToken, StatusCode.PermissionDenied);

            var last = await alice.ListAsync(new() { Provider = "fcm", PageSize = 2, PageToken = first.NextPageToken }, options);
            Assert.Equal(2, last.Subscriptions.Count);
            Assert.Equal(expected.Order(), last.Subscriptions.Select(row => row.Uid).Append(head.Uid).Order());
            Assert.True(string.IsNullOrEmpty(last.NextPageToken));

            async Task Reject(PushRpc client, string provider, string? token, StatusCode status) {
                var error = await Assert.ThrowsAsync<RpcException>(() => client.ListAsync(new() { Provider = provider, PageToken = token }, options));
                Assert.Equal(status, error.StatusCode);
            }
        });
    }

    [Fact]
    [Trait("Layer", "Integration")]
    public async Task Reject_A_Continuation_Past_The_Remaining_Collection() {
        using var factory = new Factory();
        using var alice = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get", "push.subscriptions.delete");
        var deviceA = await alice.CreateAsync(new() { Provider = "fcm", ProviderKey = "device-a" });
        var deviceB = await alice.CreateAsync(new() { Provider = "fcm", ProviderKey = "device-b" });
        var first = await alice.ListAsync(new() { Provider = "fcm", PageSize = 1 });
        Assert.Single(first.Subscriptions);
        Assert.NotNull(first.NextPageToken);
        Assert.NotEmpty(first.NextPageToken);

        _ = await alice.DeleteAsync(DeleteCommand(deviceA));
        _ = await alice.DeleteAsync(DeleteCommand(deviceB));

        var error = await Assert.ThrowsAsync<RpcException>(() => alice.ListAsync(new() {
            Provider = "fcm", PageToken = first.NextPageToken,
        }));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    [Trait("Layer", "Integration")]
    public async Task Delete_Reports_A_Veto_And_Leaves_The_Address_Visible_To_Its_Owner(PushGrpcDispatchMode mode) {
        var factory = new PushGrpcDispatchFactory(mode, workerConfigure: services =>
            services.TryAddEnumerable(ServiceDescriptor.Scoped<IRepositoryRemoveAdvisor<SchemataPushSubscription>, BlockRemove>()));
        await factory.RunAsync(async ct => {
            using var owner = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.delete");
            var options = new CallOptions(cancellationToken: ct);
            var retained = await owner.CreateAsync(new() { Provider = "fcm", ProviderKey = "retained" }, options);
            var removable = await owner.CreateAsync(new() { Provider = "fcm", ProviderKey = "removable" }, options);

            var error = await Assert.ThrowsAsync<RpcException>(() => owner.DeleteAsync(DeleteCommand(retained), options));
            Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
            var stale = DeleteCommand(removable);
            stale.BindingVersion = Guid.NewGuid().ToString();
            var conflict = await Assert.ThrowsAsync<RpcException>(() => owner.DeleteAsync(stale, options));
            Assert.Equal(StatusCode.Aborted, conflict.StatusCode);
            _ = await owner.DeleteAsync(DeleteCommand(removable), options);
            _ = await owner.DeleteAsync(DeleteCommand(removable), options);

            using var scope = factory.ExecutionServices.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PushGrpcDbContext>();
            var rows = await db.Subscriptions.AsNoTracking().ToArrayAsync(ct);
            Assert.Null(Assert.Single(rows, row => row.ProviderKey == "retained").DeleteTime);
            Assert.NotNull(Assert.Single(rows, row => row.ProviderKey == "removable").DeleteTime);

            using var caller = factory.Services.CreateScope();
            using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
            guard.CancelAfter(TimeSpan.FromSeconds(10));
            var manager = caller.ServiceProvider.GetRequiredService<IPushSubscriptionManager>();
            var keys = new List<string?>();
            await foreach (var row in manager.GetForOwnerAsync("users/alice", "fcm", guard.Token)) keys.Add(row.ProviderKey);
            Assert.Equal("retained", Assert.Single(keys));
        });
    }

    [Fact]
    public async Task Return_An_Empty_View_When_Subscription_Create_Is_Not_Applied() {
        using var factory = new Factory();
        using var client  = Client(factory, "users/alice", "push.subscriptions.create");

        var created = await client.CreateAsync(new() { Provider = "blocked", ProviderKey = "device-secret" });

        Assert.Equal(string.Empty, created.Uid);
        Assert.Equal(string.Empty, created.CanonicalName);
        Assert.Equal(string.Empty, created.Provider);
        Assert.Equal(string.Empty, created.BindingVersion);
        Assert.Null(created.CreateTime);
        Assert.Null(created.UpdateTime);
    }

    [Theory]
    [InlineData("blocked", false)]
    [InlineData("handled", false)]
    [InlineData("restore-blocked", true)]
    [InlineData("restore-handled", true)]
    public async Task Both_Transports_Keep_Create_And_Restore_No_Write_Outcomes(string provider, bool restore) {
        using var factory = new Factory();
        using var rpc     = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.delete");
        using var http    = factory.CreateClient();
        http.DefaultRequestHeaders.Add("X-Owner", "users/alice");
        http.DefaultRequestHeaders.Add("X-Permissions", "push.subscriptions.create");
        const string key = "no-write-key";

        string?   uid        = null;
        DateTime? deleteTime = null;
        Guid      version    = Guid.Empty;
        if (restore) {
            var created = await rpc.CreateAsync(new() { Provider = provider, ProviderKey = key, Metadata = { ["state"] = "original" } });
            Assert.NotEmpty(created.Uid);
            uid     = created.Uid;
            version = Guid.Parse(created.BindingVersion);
            await rpc.DeleteAsync(DeleteCommand(created));
            var retained = Assert.Single(await ReadRows());
            deleteTime = retained.DeleteTime;
            Assert.NotNull(deleteTime);
        }

        using var rejected = await http.PostAsJsonAsync(PushConstants.Routes.SubscriptionsPath,
            new { provider, provider_key = key, metadata = new { state = "replacement" } });
        Assert.Equal(HttpStatusCode.NoContent, rejected.StatusCode);
        Assert.Equal(string.Empty, await rejected.Content.ReadAsStringAsync());

        var rpcView = await rpc.CreateAsync(new() { Provider = provider, ProviderKey = key, Metadata = { ["state"] = "replacement" } });
        Assert.Equal(string.Empty, rpcView.Uid);
        Assert.Equal(string.Empty, rpcView.CanonicalName);
        Assert.Equal(string.Empty, rpcView.Provider);
        Assert.Null(rpcView.CreateTime);

        var rows = await ReadRows();
        if (restore) {
            var row = Assert.Single(rows);
            Assert.Equal(Guid.Parse(uid!), row.Uid);
            Assert.Equal(deleteTime, row.DeleteTime);
            Assert.Equal(version, row.BindingVersion);
            Assert.Equal("original", row.Metadata?["state"]);
        } else {
            Assert.Empty(rows);
        }

        async Task<SchemataPushSubscription[]> ReadRows() {
            using var scope = factory.Services.CreateScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<PushGrpcDbContext>>().CreateDbContextAsync();
            return await db.Subscriptions.AsNoTracking().Where(row => row.Owner == "users/alice").ToArrayAsync();
        }
    }

    [Fact]
    public async Task Worker_Requires_The_Explicitly_Resolved_Send_Permission_Over_Grpc() {
        const string permission = "schemata-push-subscription.push.send";
        var factory = new PushGrpcDispatchFactory(PushGrpcDispatchMode.RabbitMqAfter, workerConfigure: services =>
            services.AddScoped<IPermissionResolver>(sp => new SendPermissionResolver(new DefaultPermissionResolver(sp), permission)));
        await factory.RunAsync(async ct => {
            var command = new SendPushCommand {
                Id = "resolved-send", Mode = PushWireMode.Immediate,
                Content = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
                Target = new() { Kind = PushTargetKind.Broadcast },
            };

            using var shortOnly = Client(factory, "users/operator", PushPolicies.Send);
            var options = new CallOptions(cancellationToken: ct);
            var denied = await Assert.ThrowsAsync<RpcException>(() => shortOnly.SendAsync(command, options));
            Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
            var broker = Assert.IsType<BrokerPair>(factory.Broker);
            Assert.Single(broker.Requests);
            var receiver = Receiver(factory.ExecutionServices, "ok");
            Assert.Empty(receiver.Deliveries);

            using var exactOnly = Client(factory, "users/operator", permission);
            var result = await exactOnly.SendAsync(command, options);
            var outcomes = Assert.IsType<PushReportMessage>(result.Report).Outcomes;
            Assert.Equal(2, outcomes.Count);
            Assert.Equal(TransportStatus.Accepted, Assert.Single(outcomes,
                outcome => outcome.Endpoint?.Reference == "pushSubscriptions/wire-ok").Status);
            Assert.Equal(TransportStatus.TransientFailure, Assert.Single(outcomes,
                outcome => outcome.Endpoint?.Reference == "pushSubscriptions/wire-later").Status);
            Assert.Equal("resolved-send", Assert.Single(receiver.Deliveries).Delivery.NotificationId);
            Assert.Equal("resolved-send", Assert.Single(Receiver(factory.ExecutionServices, "later").Deliveries).Delivery.NotificationId);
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
    [InlineData(PushWireMode.Immediate, false)]
    [InlineData(PushWireMode.Queued, false)]
    [InlineData(PushWireMode.Scheduled, false)]
    [InlineData(PushWireMode.Immediate, true)]
    [InlineData(PushWireMode.Queued, true)]
    [InlineData(PushWireMode.Scheduled, true)]
    public async Task Send_Across_All_Three_Modes_With_And_Without_Scheduler_And_Four_Callers(PushWireMode mode, bool withScheduler) {
        var now   = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var seq   = 0;

        using var factory = new Factory(services => {
            services.AddSingleton<TimeProvider>(clock);
            if (withScheduler) {
                services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                services.AddSchemataSchedulingRepositoryStore();
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                    new SequenceNameAdvisor(() => $"grpc-op-{++seq}")));
            }
        });

        if (withScheduler) {
            var reg  = factory.Services.GetRequiredService<IScheduledJobRegistry>();
            var opts = factory.Services.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
            reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
            await factory.Services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>()
                         .StartAsync(CancellationToken.None);
        }

        var cmd = new SendPushCommand {
            Id        = "payment-17",
            Mode      = mode,
            At        = mode == PushWireMode.Scheduled ? now.AddMinutes(30).UtcDateTime : null,
            Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [0, 255] },
            Target    = new() { Kind = PushTargetKind.Recipient, Subject = "merchants/acme" },
            Subject   = "payments/payment-17",
        };

        using (var anon = Client(factory, null)) {
            var err = await Assert.ThrowsAsync<RpcException>(() => anon.SendAsync(cmd));
            Assert.Equal(StatusCode.Unauthenticated, err.StatusCode);
        }

        using (var sub = Client(factory, "users/alice", "push.subscriptions.create", "push.subscriptions.get")) {
            var err = await Assert.ThrowsAsync<RpcException>(() => sub.SendAsync(cmd));
            Assert.Equal(StatusCode.PermissionDenied, err.StatusCode);
        }

        using (var restricted = Client(factory, "users/operator", "push.send")) {
            var err = await Assert.ThrowsAsync<RpcException>(() => restricted.SendAsync(cmd));
            Assert.Equal(StatusCode.PermissionDenied, err.StatusCode);
        }

        using var authorized = Client(factory, "users/merchant-op", "push.send", "merchants.acme.notify");
        var result = await authorized.SendAsync(cmd);

        Assert.Equal("payment-17", result.NotificationId);
        Assert.Equal(mode, result.Requested);
        if (withScheduler && mode != PushWireMode.Immediate) {
            Assert.Equal(mode, result.Actual);
            Assert.Null(result.Report);
            Assert.NotNull(result.Operation);
            Assert.Equal("payments/payment-17", result.Operation.Metadata?.Subject);
            var executions = factory.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>();
            if (mode == PushWireMode.Scheduled) {
                await executions.DispatchPendingAsync(CancellationToken.None);
                Assert.Empty(Receiver(factory, "partner").Deliveries);
                clock.Advance(TimeSpan.FromMinutes(30));
            }
            await executions.DispatchPendingAsync(CancellationToken.None);
            Assert.Equal("pushSubscriptions/wire-partner", Assert.Single(Receiver(factory, "partner").Deliveries).Delivery.Endpoint.Reference);
        } else {
            Assert.Equal(PushWireMode.Immediate, result.Actual);
            Assert.Null(result.Operation);
            Assert.NotNull(result.Report);
            Assert.Equal(mode == PushWireMode.Immediate ? null : "scheduler_unavailable", result.FallbackReason);
            var outcome = Assert.Single(result.Report.Outcomes);
            Assert.Equal(TransportStatus.Accepted, outcome.Status);
            Assert.Equal("pushSubscriptions/wire-partner", outcome.Endpoint!.Reference);
        }
    }

    [Fact]
    public async Task Report_Per_Endpoint_Outcomes_Separately_On_Send() {
        using var factory   = new Factory();
        using var operation = Client(factory, "users/operator", "push.send");

        var result = await operation.SendAsync(new() {
            Id        = "multi-1",
            Mode      = PushWireMode.Immediate,
            Content   = new() { Contract = PushConstants.Content.Json, MediaType = PushConstants.MediaTypes.Json, Bytes = "{\"title\":\"hi\"}"u8.ToArray() },
            Target    = new() { Kind = PushTargetKind.Broadcast },
        });

        Assert.Null(result.Operation);
        Assert.NotNull(result.Report);
        Assert.Equal(PushSummary.PartialFailure, result.Report.Summary);
        Assert.Equal(2, result.Report.Outcomes.Count);
        var ok = Assert.Single(result.Report.Outcomes, o => o.Endpoint!.Provider == "ok");
        Assert.Equal(TransportStatus.Accepted, ok.Status);
        Assert.Equal("rcpt-ok", ok.Receipt);
        var later = Assert.Single(result.Report.Outcomes, o => o.Endpoint!.Provider == "later");
        Assert.Equal(TransportStatus.TransientFailure, later.Status);
        Assert.Equal("backend_unavailable", later.Reason);
    }

    [Fact]
    public async Task Queued_With_Failing_Or_Canceling_Scheduler_Never_Falls_Back_And_Frozen_Ttl_Expiry_Skips_Sending() {
        var warnings = new WarningCounter();
        using (var failFactory = new Factory(services => {
            services.AddSingleton<ILogger<SendPushHandler>>(warnings);
            services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("scheduler init failed"));
        })) {
            using var failClient = Client(failFactory, "users/operator", "push.send");
            var err = await Assert.ThrowsAsync<RpcException>(() => failClient.SendAsync(new() {
                Id        = "g-fail",
                Mode      = PushWireMode.Queued,
                Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
                Target    = new() { Kind = PushTargetKind.Broadcast },
            }));
            Assert.Equal(StatusCode.Internal, err.StatusCode);
            Assert.Empty(Receiver(failFactory, "ok").Deliveries);
            Assert.Equal(0, warnings.Count);
        }

        var entered       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenCanceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelWarn    = new WarningCounter();
        using (var cancelFactory = new Factory(services => {
            services.AddSingleton<ILogger<SendPushHandler>>(cancelWarn);
            services.AddSingleton<IScheduler>(new BlockingScheduler(entered, tokenCanceled));
        })) {
            using var cancelClient = Client(cancelFactory, "users/operator", "push.send");
            using var cts = new CancellationTokenSource();
            var task = cancelClient.SendAsync(new() {
                Id        = "g-cancel",
                Mode      = PushWireMode.Queued,
                Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
                Target    = new() { Kind = PushTargetKind.Broadcast },
            }, new CallOptions(cancellationToken: cts.Token));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cts.Cancel();
            var err = await Assert.ThrowsAsync<RpcException>(() => task);
            Assert.Equal(StatusCode.Cancelled, err.StatusCode);
            Assert.True(await tokenCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(Receiver(cancelFactory, "ok").Deliveries);
            Assert.Equal(0, cancelWarn.Count);
        }

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero));
        var seq   = 0;
        using var ttlFactory = new Factory(services => {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
            services.AddSchemataSchedulingRepositoryStore();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                new SequenceNameAdvisor(() => $"grpc-ttl-{++seq}")));
        });
        var reg  = ttlFactory.Services.GetRequiredService<IScheduledJobRegistry>();
        var opts = ttlFactory.Services.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
        reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
        await ttlFactory.Services.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>()
                        .StartAsync(CancellationToken.None);

        using var ttlOp = Client(ttlFactory, "users/operator", "push.send");
        var accepted = await ttlOp.SendAsync(new() {
            Id        = "g-ttl",
            Mode      = PushWireMode.Queued,
            Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target    = new() { Kind = PushTargetKind.Broadcast },
            Options   = new() { TimeToLive = TimeSpan.FromSeconds(30) },
        });
        Assert.NotNull(accepted.Operation);
        clock.Advance(TimeSpan.FromSeconds(31));
        await ttlFactory.Services.GetRequiredService<JobExecutionDispatcher<SchemataJob, SchemataJobExecution>>()
                                 .DispatchPendingAsync(CancellationToken.None);

        var op = await ttlFactory.Services.GetRequiredService<IOperationService>()
                                 .GetAsync(accepted.Operation.CanonicalName!, CancellationToken.None);
        Assert.NotNull(op);
        Assert.True(op.Done);
        var hostJson = ttlFactory.Services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        var report   = JsonSerializer.Deserialize<PushReport>(op.Response!.Output!, hostJson)!;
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
    [InlineData(PushGrpcDispatchMode.Default)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    [Trait("Layer", "Integration")]
    public async Task Conflicting_Fixed_Binding_Versions_Do_Not_Create_A_Scheduled_Execution(PushGrpcDispatchMode mode) {
        var now = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new MutableTimeProvider(now);
        var factory = new PushGrpcDispatchFactory(mode,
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
            var error = await Assert.ThrowsAsync<RpcException>(() => client.SendAsync(new() {
                Id = "fixed-conflict",
                Mode = PushWireMode.Scheduled,
                At = now.AddHours(1).UtcDateTime,
                Content = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
                Target = new() { Kind = PushTargetKind.Fixed, Endpoints = [
                    new() { Subscription = "pushSubscriptions/device-1", BindingVersion = Guid.NewGuid().ToString() },
                    new() { Subscription = "pushSubscriptions/device-1", BindingVersion = Guid.NewGuid().ToString() },
                ] },
            }, new CallOptions(cancellationToken: guard.Token)));
            Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
            if (factory.IsRemote) Assert.Single(factory.Broker!.Requests);
            Assert.Empty(Receiver(factory.ExecutionServices, "ok").Deliveries);
            using var scope = factory.ExecutionServices.CreateScope();
            Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>().CountAsync(q => q));
        });
    }


    [Fact]
    public async Task Unprotected_And_NamedScheme_Hosts_Honor_Security_OptIn() {
        var cmd = new SendPushCommand {
            Id        = "sec-1",
            Mode      = PushWireMode.Immediate,
            Content   = new() { Contract = PushConstants.Content.Json, MediaType = PushConstants.MediaTypes.Json, Bytes = "{\"title\":\"hi\"}"u8.ToArray() },
            Target    = new() { Kind = PushTargetKind.Broadcast },
        };

        using (var unprotected = new Factory().WithWebHostBuilder(b => b.UseEnvironment("Unprotected")))
        using (var anon        = Client(unprotected, null)) {
            var res = await anon.SendAsync(cmd);
            Assert.Equal(2, res.Report!.Outcomes.Count);
        }

        using (var named = new Factory().WithWebHostBuilder(b => b.UseEnvironment("NamedScheme"))) {
            using (var anon = Client(named, null)) {
                var err = await Assert.ThrowsAsync<RpcException>(() => anon.SendAsync(cmd));
                Assert.Equal(StatusCode.Unauthenticated, err.StatusCode);
            }

            using (var auth = Client(named, "users/operator", "push.send")) {
                var res = await auth.SendAsync(cmd);
                Assert.Equal(2, res.Report!.Outcomes.Count);
            }
        }
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Immediate, false)]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Queued, false)]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Scheduled, false)]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Immediate, true)]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Queued, true)]
    [InlineData(PushGrpcDispatchMode.Default, PushWireMode.Scheduled, true)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Immediate, false)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Queued, false)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Scheduled, false)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Immediate, true)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Queued, true)]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter, PushWireMode.Scheduled, true)]
    public async Task Dispatch_All_Three_Modes_And_Asymmetric_Scheduling_Across_Hosts_Over_Grpc(
        PushGrpcDispatchMode dispatchMode,
        PushWireMode         mode,
        bool                 workerHasScheduler
    ) {
        var now   = new DateTimeOffset(2026, 9, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new ControllableTime(now);
        var seq   = 0;

        var factory = new PushGrpcDispatchFactory(
            dispatchMode,
            clientConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                if (dispatchMode != PushGrpcDispatchMode.Default && !workerHasScheduler) {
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
                        new SequenceNameAdvisor(() => $"grpc-remote-op-{++seq}")));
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

            var cmd = new SendPushCommand {
                Id        = "payment-grpc-remote-17",
                Mode      = mode,
                At        = mode == PushWireMode.Scheduled ? now.AddMinutes(30).UtcDateTime : null,
                Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [0, 255] },
                Target    = new() { Kind = PushTargetKind.Recipient, Subject = "merchants/acme" },
                Subject   = "payments/payment-grpc-remote-17",
            };

            var options = new CallOptions(cancellationToken: ct);
            using (var anon = Client(factory, null)) {
                var err = await Assert.ThrowsAsync<RpcException>(() => anon.SendAsync(cmd, options));
                Assert.Equal(StatusCode.Unauthenticated, err.StatusCode);
            }

            using (var restricted = Client(factory, "users/operator", "push.send")) {
                var err = await Assert.ThrowsAsync<RpcException>(() => restricted.SendAsync(cmd, options));
                Assert.Equal(StatusCode.PermissionDenied, err.StatusCode);
            }

            using var authorized = Client(factory, "users/merchant-op", "push.send", "merchants.acme.notify");
            var before = factory.Broker?.Requests.Count ?? 0;
            var result = await authorized.SendAsync(cmd, options);
            if (factory.Broker is { } broker) {
                var tag = Assert.Single(broker.Requests.Skip(before)).DeliveryTag;
                Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            }

            Assert.Equal("payment-grpc-remote-17", result.NotificationId);
            Assert.Equal(mode, result.Requested);
            if (workerHasScheduler && mode != PushWireMode.Immediate) {
                Assert.Equal(mode, result.Actual);
                Assert.Null(result.Report);
                Assert.NotNull(result.Operation);
                Assert.Equal("payments/payment-grpc-remote-17", result.Operation.Metadata?.Subject);

                using var verifyScope = factory.ExecutionServices.CreateScope();
                var execRepo = verifyScope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                var row      = await execRepo.SingleOrDefaultAsync(q => q.Where(x => x.CanonicalName == result.Operation.CanonicalName), ct, new(IgnoreCache: true));
                Assert.NotNull(row);
                Assert.Empty(Receiver(factory.ExecutionServices, "partner").Deliveries);
            } else {
                Assert.Equal(PushWireMode.Immediate, result.Actual);
                Assert.Null(result.Operation);
                Assert.NotNull(result.Report);
                Assert.Equal(mode == PushWireMode.Immediate ? null : "scheduler_unavailable", result.FallbackReason);
                var attempt = Assert.Single(Receiver(factory.ExecutionServices, "partner").Deliveries);
                Assert.Equal(new byte[] { 0, 255 }, attempt.Delivery.Content.Bytes.ToArray());
                Assert.Equal("pushSubscriptions/wire-partner", attempt.Delivery.Endpoint.Reference);
            }

            if (factory.IsRemote) Assert.Empty(Receiver(factory.Services, "partner").Deliveries);
        });
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    public async Task Remote_Grpc_Scheduler_Failures_Cancellation_And_Lost_Reply_Never_Resend_Or_Fall_Back(PushGrpcDispatchMode dispatchMode) {
        var now = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
        var queuedCmd = new SendPushCommand {
            Id        = "g-fail-remote",
            Mode      = PushWireMode.Queued,
            Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
            Target    = new() { Kind = PushTargetKind.Broadcast },
        };

        // 1. Registered worker scheduler whose construction fails -> Internal, 0 warnings, 0 sends, 1 RPC.
        var ctorWarnings = new WarningCounter();
        var ctorFail = new PushGrpcDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddSingleton<ILogger<SendPushHandler>>(ctorWarnings);
                services.AddScoped<IScheduler>(_ => throw new InvalidOperationException("scheduler init failed"));
            });
        await ctorFail.RunAsync(async ct => {
            using var client = Client(ctorFail, "users/operator", "push.send");
            var err = await Assert.ThrowsAsync<RpcException>(() => client.SendAsync(queuedCmd, new CallOptions(cancellationToken: ct)));
            Assert.Equal(StatusCode.Internal, err.StatusCode);
            Assert.Equal(0, ctorWarnings.Count);
            Assert.Empty(Receiver(ctorFail.ExecutionServices, "ok").Deliveries);
            Assert.Single(ctorFail.Broker!.Requests);
        });

        // 2. Explicit submission rejection -> FailedPrecondition, 0 warnings, 0 sends, 1 RPC, 1 submission.
        var rejectWarnings  = new WarningCounter();
        var rejectScheduler = new RejectingScheduler(() => new FailedPreconditionException(args: new Dictionary<string, string?> { ["reason"] = "queue_closed" }));
        var rejectFactory = new PushGrpcDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddSingleton<ILogger<SendPushHandler>>(rejectWarnings);
                services.AddSingleton<IScheduler>(rejectScheduler);
            });
        await rejectFactory.RunAsync(async ct => {
            using var client = Client(rejectFactory, "users/operator", "push.send");
            var err = await Assert.ThrowsAsync<RpcException>(() => client.SendAsync(queuedCmd, new CallOptions(cancellationToken: ct)));
            Assert.Equal(StatusCode.FailedPrecondition, err.StatusCode);
            Assert.Equal(0, rejectWarnings.Count);
            Assert.Equal(1, rejectScheduler.Submissions);
            Assert.Empty(Receiver(rejectFactory.ExecutionServices, "ok").Deliveries);
            var broker = Assert.IsType<BrokerPair>(rejectFactory.Broker);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
        });

        // 3a. Remote cancellation during submission -> failure (not Accepted or immediate report), 0 warnings, 0 sends, 1 RPC.
        var remoteCancelWarn      = new WarningCounter();
        var remoteCancelScheduler = new RejectingScheduler(() => new OperationCanceledException("worker canceled"));
        var remoteCancelFactory = new PushGrpcDispatchFactory(
            dispatchMode,
            workerConfigure: services => {
                services.AddSingleton<ILogger<SendPushHandler>>(remoteCancelWarn);
                services.AddSingleton<IScheduler>(remoteCancelScheduler);
            },
            autoForward: false);
        await remoteCancelFactory.RunAsync(async ct => {
            using var client = Client(remoteCancelFactory, "users/operator", "push.send");
            var broker = Assert.IsType<BrokerPair>(remoteCancelFactory.Broker);
            var call = client.SendAsync(queuedCmd, new CallOptions(cancellationToken: ct));
            await broker.DeliverAsync(ct);
            await broker.ReplyAsync(ct);
            var err = await Assert.ThrowsAsync<RpcException>(() => call);
            Assert.Equal(StatusCode.Internal, err.StatusCode);
            Assert.Equal(0, remoteCancelWarn.Count);
            Assert.Equal(1, remoteCancelScheduler.Submissions);
            Assert.Empty(Receiver(remoteCancelFactory.ExecutionServices, "ok").Deliveries);
            Assert.Equal(Assert.Single(broker.Requests).DeliveryTag, Assert.Single(broker.Rejections));
            Assert.Empty(broker.Acknowledgements);
        });

        // 3b. Explicit caller cancellation ends only the local wait.
        var entered       = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelWarn    = new WarningCounter();
        var gated         = new GatedScheduler(entered, releaseWorker);
        var cancelClock   = new ControllableTime(now);
        var cancelFactory = new PushGrpcDispatchFactory(
            dispatchMode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(cancelClock)),
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(cancelClock));
                services.AddSingleton<ILogger<SendPushHandler>>(cancelWarn);
                services.AddSingleton<IScheduler>(gated);
            });
        await cancelFactory.RunAsync(async ct => {
            using var client = Client(cancelFactory, "users/operator", "push.send");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var task = client.SendAsync(queuedCmd, new CallOptions(cancellationToken: cts.Token));
            try {
                await entered.Task.WaitAsync(BrokerPair.Timeout, ct);
                cts.Cancel();
                var err = await Assert.ThrowsAsync<RpcException>(() => task.WaitAsync(BrokerPair.Timeout, ct));
                Assert.Equal(StatusCode.Cancelled, err.StatusCode);
            } finally {
                releaseWorker.TrySetResult();
            }

            var broker = Assert.IsType<BrokerPair>(cancelFactory.Broker);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            Assert.Equal(0, cancelWarn.Count);
            Assert.Equal(1, gated.Submissions);
            Assert.Empty(Receiver(cancelFactory.ExecutionServices, "ok").Deliveries);
        });

        // 4. Lost reply after durable acceptance: drop reply after reading execution row, advance clock -> error, row persists, 0 sends, 0 warnings, 1 RPC.
        var lostClock = new ControllableTime(now);
        var lostWarn  = new WarningCounter();
        var seq       = 0;
        var lostFactory = new PushGrpcDispatchFactory(
            dispatchMode,
            clientConfigure: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(lostClock)),
            workerConfigure: services => {
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(lostClock));
                services.AddSingleton<ILogger<SendPushHandler>>(lostWarn);
                services.AddSchedulingExecution<SchemataJob, SchemataJobExecution>();
                services.AddSchemataSchedulingRepositoryStore();
                services.TryAddEnumerable(ServiceDescriptor.Singleton<IRepositoryAddAdvisor<SchemataJobExecution>>(
                    new SequenceNameAdvisor(() => $"grpc-lost-op-{++seq}")));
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

            var broker = lostFactory.Broker!;
            using var client = Client(lostFactory, "users/operator", "push.send");
            var grpcCall = client.SendAsync(queuedCmd, new CallOptions(cancellationToken: ct));

            await broker.DeliverAsync(ct).WaitAsync(BrokerPair.Timeout, ct);
            _ = await broker.DropNextReplyAsync(ct).AsTask().WaitAsync(BrokerPair.Timeout, ct);

            var accepted = await ReadExecutionAsync();
            Assert.Equal(PushDispatchJob.JobKey, accepted.JobKey);
            Assert.Equal(ExecutionState.Pending, accepted.State);
            Assert.Equal(now.UtcDateTime, accepted.StartTime);

            lostClock.Advance(TimeSpan.FromSeconds(3));
            var err = await Assert.ThrowsAsync<RpcException>(() => grpcCall.WaitAsync(BrokerPair.Timeout, ct));
            Assert.Equal(StatusCode.Internal, err.StatusCode);

            var retained = await ReadExecutionAsync();
            Assert.Equal(accepted.Uid, retained.Uid);
            Assert.Equal(ExecutionState.Pending, retained.State);

            async Task<SchemataJobExecution> ReadExecutionAsync() {
                await using var scope = lostFactory.ExecutionServices.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetRequiredService<IRepository<SchemataJobExecution>>();
                return Assert.Single(await repository.ListAsync<SchemataJobExecution>(null, ct).ToListAsync(ct));
            }

            Assert.Equal(0, lostWarn.Count);
            Assert.Empty(Receiver(lostFactory.ExecutionServices, "ok").Deliveries);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
        });
    }

    [Theory]
    [InlineData(PushGrpcDispatchMode.RabbitMqAfter)]
    public async Task Accepted_Remote_Grpc_Queued_Request_Freezes_Earliest_Deadline_And_Expires_Without_Sending(PushGrpcDispatchMode dispatchMode) {
        var now             = new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero);
        var clock           = new ControllableTime(now);
        var seq             = 0;
        var contentDeadline = now.AddSeconds(20);

        var factory = new PushGrpcDispatchFactory(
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
                    new SequenceNameAdvisor(() => $"grpc-remote-ttl-{++seq}")));
            });
        await factory.RunAsync(async ct => {

            var reg  = factory.ExecutionServices.GetRequiredService<IScheduledJobRegistry>();
            var opts = factory.ExecutionServices.GetRequiredService<IOptions<SchemataSchedulingOptions>>().Value;
            reg.RegisterAll(opts.Jobs.Select(j => j.JobType));
            var scheduler = factory.ExecutionServices.GetRequiredService<DefaultScheduler<SchemataJob, SchemataJobExecution>>();
            factory.Own(scheduler.StopAsync);
            await scheduler.StartAsync(ct);

            using var client = Client(factory, "users/operator", "push.send");
            var accepted = await client.SendAsync(new() {
                Id        = "g-remote-ttl",
                Mode      = PushWireMode.Queued,
                Content   = new() { Contract = PushConstants.Content.Bytes, MediaType = PushConstants.MediaTypes.OctetStream, Bytes = [1] },
                Target    = new() { Kind = PushTargetKind.Broadcast },
                Options   = new() { TimeToLive = TimeSpan.FromMinutes(1) },
            }, new CallOptions(cancellationToken: ct));
            var broker = Assert.IsType<BrokerPair>(factory.Broker);
            var tag = Assert.Single(broker.Requests).DeliveryTag;
            Assert.Equal(tag, await broker.WaitForAckAsync(tag, BrokerPair.Timeout, ct));
            Assert.NotNull(accepted.Operation);
            var opName = accepted.Operation.CanonicalName!;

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

    private sealed class BlockCreate : IRepositoryAddAdvisor<SchemataPushSubscription>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription entity, MutationOptions options, CancellationToken ct
        ) => Task.FromResult(entity.Provider switch {
            "blocked" => AdviseResult.Block,
            "handled" => AdviseResult.Handle,
            _         => AdviseResult.Continue,
        });
    }

    private sealed class VetoRestore : IRepositoryUpdateAdvisor<SchemataPushSubscription>
    {
        public int Order => int.MaxValue;
        public Task<AdviseResult> AdviseAsync(
            AdviceContext context, IRepository<SchemataPushSubscription> repository,
            SchemataPushSubscription entity, MutationOptions options, CancellationToken ct
        ) => Task.FromResult(entity.DeleteTime is not null ? AdviseResult.Continue : entity.Provider switch {
            "restore-blocked" => AdviseResult.Block,
            "restore-handled" => AdviseResult.Handle,
            _                 => AdviseResult.Continue,
        });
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
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, CancellationToken ct) where TJobType : class, IScheduledJob => BlockAsync(ct);
        public Task<SchemataJobExecution> TriggerAsync<TJobType>(JobContext context, AdviceContext parent, CancellationToken ct) where TJobType : class, IScheduledJob => BlockAsync(ct);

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

    private static PushRpc Client(WebApplicationFactory<Program> factory, string? owner, params string[] permissions) {
        var http = factory.CreateClient(new() { BaseAddress = new("http://localhost") });
        if (owner is not null) http.DefaultRequestHeaders.Add("X-Owner", owner);
        if (permissions.Length > 0) http.DefaultRequestHeaders.Add("X-Permissions", string.Join(",", permissions));
        var model = factory.Services.GetRequiredService<PushGrpcModel>();
        return new(GrpcChannel.ForAddress(http.BaseAddress!, new() { HttpClient = http }), model);
    }
}
