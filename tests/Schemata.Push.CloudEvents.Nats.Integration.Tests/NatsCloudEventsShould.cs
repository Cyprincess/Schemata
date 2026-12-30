using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NATS.Client.Core;
using Schemata.Abstractions.Errors;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton;
using Schemata.Push.Tests.Fixtures;
using Xunit;

namespace Schemata.Push.CloudEvents.Nats.Integration.Tests;

[Trait("Layer", "Integration")]
public sealed class NatsCloudEventsShould
{
    [Theory]
    [InlineData("orders.*")]
    [InlineData("orders.>")]
    [InlineData(".orders")]
    [InlineData("orders.")]
    [InlineData("orders..paid")]
    [InlineData("orders paid")]
    public async Task Reject_Invalid_Subject_At_Enrollment(string subject) {
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseNats());
        var error = await Assert.ThrowsAsync<InvalidArgumentException>(() =>
            host.EnrollAsync(CloudEventsConstants.Provider, "receiver", subject, Metadata()));
        var info = Assert.IsType<ErrorInfoDetail>(Assert.Single(error.Details!));
        Assert.Equal("registration.binding.address", info.Metadata!["field"]);
    }

    [Fact]
    public async Task Reject_A_Managed_Subject_Before_Publish_If_The_Connection_Is_Unavailable() {
        var outcome = await DeliverAsync("orders.paid", null, CancellationToken.None);
        Assert.Equal(TransportStatus.Rejected, outcome.Result.Status);
        Assert.Equal("nats.connection_not_configured", outcome.Result.Reason);
        Assert.Null(outcome.Attempt);
        Assert.Null(outcome.StartedAt);
    }

    [Theory]
    [InlineData(1024, false, false)]
    [InlineData(1024, true, false)]
    [InlineData(32, false, false)]
    [InlineData(1024, false, true)]
    public async Task Issue_One_Structured_Publish_Only_If_The_Submission_Is_Still_Eligible(int maxPayload, bool trace, bool expireAtConnectionLookup) {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var frames = new List<(string Command, string Headers, byte[] Body)>();
        var unexpected = new List<string>();
        var server = Task.Run(async () => {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            using var stream = client.GetStream();
            var info = Encoding.ASCII.GetBytes(
                $$"""INFO {"server_id":"stub","version":"2.10.0","proto":1,"host":"127.0.0.1","port":{{port}},"headers":true,"max_payload":{{maxPayload}}}""" + "\r\n");
            await stream.WriteAsync(info, timeout.Token);
            while (await ReadLineAsync(stream, timeout.Token) is { } line) {
                if (line == "PING") {
                    await stream.WriteAsync("PONG\r\n"u8.ToArray(), timeout.Token);
                    continue;
                }
                if (line.StartsWith("CONNECT ", StringComparison.Ordinal) || line.StartsWith("SUB _INBOX.", StringComparison.Ordinal)) continue;
                var fields = line.Split(' ');
                if (fields is ["PUB", "orders.paid", _] or ["HPUB", "orders.paid", _, _]) {
                    var total = int.Parse(fields[^1], CultureInfo.InvariantCulture);
                    var headerLength = fields.Length == 4 ? int.Parse(fields[2], CultureInfo.InvariantCulture) : 0;
                    var buffer = new byte[total + 2];
                    await stream.ReadExactlyAsync(buffer, timeout.Token);
                    Assert.Equal("\r\n"u8.ToArray(), buffer.AsSpan(total).ToArray());
                    frames.Add((fields[0], Encoding.ASCII.GetString(buffer, 0, headerLength), buffer.AsSpan(headerLength, total - headerLength).ToArray()));
                } else {
                    unexpected.Add(line);
                }
            }
        }, timeout.Token);

        using var parent = new Activity("CloudEvents NATS wire test").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var diagnostics = new ActivityListener {
            ShouldListenTo = static source => source.Name == "NATS.Net",
            Sample = (ref ActivityCreationOptions<ActivityContext> options) =>
                options.Parent.TraceId == parent.TraceId ? ActivitySamplingResult.AllDataAndRecorded : ActivitySamplingResult.None,
        };
        if (trace) ActivitySource.AddActivityListener(diagnostics);
        DeliveryOutcome outcome;
        await using (var connection = new NatsConnection(new NatsOpts {
            Url = $"nats://127.0.0.1:{port}",
            ConnectTimeout = TimeSpan.FromSeconds(3),
        })) {
            await connection.ConnectAsync().AsTask().WaitAsync(timeout.Token);
            outcome = await DeliverAsync("orders.paid", connection, timeout.Token, expireAtConnectionLookup);
            await connection.PingAsync(timeout.Token).AsTask().WaitAsync(timeout.Token);
        }
        await server.WaitAsync(timeout.Token);
        Assert.Empty(unexpected);

        if (expireAtConnectionLookup) {
            Assert.Equal(TransportStatus.Expired, Assert.IsType<PushNotSent>(outcome.Result).Status);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
            Assert.Empty(frames);
            return;
        }

        if (maxPayload < 100) {
            Assert.Equal(TransportStatus.Rejected, outcome.Result.Status);
            Assert.Equal("nats.payload_too_large", outcome.Result.Reason);
            Assert.Null(outcome.Attempt);
            Assert.Null(outcome.StartedAt);
            Assert.Empty(frames);
            return;
        }

        Assert.Equal(TransportStatus.Unknown, outcome.Result.Status);
        Assert.Equal("nats.unconfirmed", outcome.Result.Reason);
        Assert.Equal(1, outcome.Attempt);
        Assert.NotNull(outcome.StartedAt);
        Assert.Null(outcome.Retry);
        var frame = Assert.Single(frames);
        Assert.Equal(trace ? "HPUB" : "PUB", frame.Command);
        if (trace) Assert.Contains("traceparent:", frame.Headers, StringComparison.OrdinalIgnoreCase);
        else Assert.Empty(frame.Headers);
        Assert.Equal("{\"specversion\":\"1.0\",\"id\":\"order-16\",\"source\":\"/orders\",\"type\":\"example.paid\",\"datacontenttype\":\"application/json\",\"data\":{\"city\":\"é\"}}"u8.ToArray(), frame.Body);
        using var json = JsonDocument.Parse(frame.Body);
        Assert.Equal("é", json.RootElement.GetProperty("data").GetProperty("city").GetString());
    }

    private static async Task<DeliveryOutcome> DeliverAsync(string subject, INatsConnection? connection, CancellationToken cancellationToken,
                                                             bool expireAtConnectionLookup = false) {
        var clock = new MutableTime();
        await using var host = await ManagedPushHost.StartAsync(schema => schema.UsePush().AddCloudEvents().UseNats(), services => {
            services.AddSingleton<TimeProvider>(clock);
            if (connection is not null) {
                var connections = new Mock<INatsConnectionProvider>(MockBehavior.Strict);
                connections.Setup(d => d.GetConnection("broker")).Returns(() => {
                    if (expireAtConnectionLookup) clock.Now += TimeSpan.FromSeconds(5);
                    return connection;
                });
                services.AddSingleton(connections.Object);
            }
        });
        var endpoint = await host.EnrollAsync(CloudEventsConstants.Provider, "receiver", subject, Metadata(), ct: cancellationToken);
        await using var scope = host.Services.CreateAsyncScope();
        var push = scope.ServiceProvider.GetRequiredService<IPushService>();
        var result = Assert.IsType<PushExecuted>(await push.SendAsync(new PushNotification(
            "order-16", PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "{\"city\":\"é\"}"u8),
            new FixedTarget([new(endpoint.Reference, endpoint.Version)], "example.paid"),
            PushOptions.Default with { TimeToLive = TimeSpan.FromSeconds(5) }, Source: "/orders"),
            cancellationToken));
        return Assert.Single(result.Report.Outcomes);
    }

    private sealed class MutableTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Dictionary<string, string?> Metadata() => new() {
        [CloudEventsConstants.RegistrationBinding] = CloudEventsConstants.Bindings.Nats,
        [CloudEventsConstants.RegistrationConnection] = "broker",
    };

    private static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct) {
        var bytes = new List<byte>(128);
        var b = new byte[1];
        while (await stream.ReadAsync(b, ct) != 0) {
            if (b[0] == '\n' && bytes.Count > 0 && bytes[^1] == '\r') {
                bytes.RemoveAt(bytes.Count - 1);
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            bytes.Add(b[0]);
        }
        return bytes.Count == 0 ? null : Encoding.UTF8.GetString(bytes.ToArray());
    }
}
