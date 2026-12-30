using System;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Moq;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Entities;
using Xunit;

namespace Schemata.Push.Foundation.Tests;

[Trait("Layer", "Unit")]
public sealed class PushRequestCodecsShould
{
    [Theory]
    [InlineData("text")]
    [InlineData("bytes")]
    [InlineData("empty-bytes")]
    [InlineData("json")]
    [InlineData("json-null")]
    public void Encode_And_Restore_Exact_Content_And_Admission_For_Each_Send_Mode(string kind) {
        using var json = JsonDocument.Parse("""{ "message" : "hello\u0021" }""");
        using var jsonNull = JsonDocument.Parse("null");
        (PushContent content, byte[] expected) = kind switch {
            "text"        => (PushContent.FromBytes(PushConstants.Content.Text, PushConstants.MediaTypes.PlainText, "\"hello\""u8), "\"hello\""u8.ToArray()),
            "bytes"       => (PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, [0, 255, 1]), new byte[] { 0, 255, 1 }),
            "empty-bytes" => (PushContent.FromBytes(PushConstants.Content.Bytes, PushConstants.MediaTypes.OctetStream, []), Array.Empty<byte>()),
            "json-null"   => (PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, "null"u8), "null"u8.ToArray()),
            _             => (PushContent.FromBytes(PushConstants.Content.Json, PushConstants.MediaTypes.Json, json.RootElement.GetRawText() is var _ ? """{ "message" : "hello\u0021" }"""u8 : default), """{ "message" : "hello\u0021" }"""u8.ToArray()),
        };
        var submitted = new DateTimeOffset(2025, 1, 2, 3, 4, 0, TimeSpan.Zero);
        var due = submitted.AddSeconds(5);
        var codec = new SendPushRequestCodec();

        var immediate = RoundTrip(PushMode.Immediate, new BroadcastTarget(), null);
        Assert.IsType<BroadcastTarget>(immediate.Notification.Target);
        var queued = RoundTrip(PushMode.Queued, new TopicTarget("alerts"), null);
        Assert.Equal("alerts", Assert.IsType<TopicTarget>(queued.Notification.Target).Topic);
        var scheduled = RoundTrip(PushMode.Scheduled, new TopicTarget("alerts"), due);
        Assert.Equal("alerts", Assert.IsType<TopicTarget>(scheduled.Notification.Target).Topic);

        SendPushRequest RoundTrip(PushMode mode, PushTarget target, DateTimeOffset? at) {
            var wire = codec.EncodeRequest(new(new PushNotification("request", content, target, PushOptions.Default), mode, submitted, at));
            Assert.Equal(Convert.ToBase64String(expected), wire.GetProperty("notification").GetProperty("content").GetProperty("bytes").GetString());
            var restored = codec.DecodeRequest(wire, null);
            Assert.Equal(expected, restored.Notification.Content.Bytes.ToArray());
            Assert.Equal((mode, submitted, at), (restored.Mode, restored.SubmittedAt, restored.At));
            return restored;
        }
    }

    [Fact]
    public void Preserve_Owner_Provider_Key_And_Metadata_For_Unmanaged_Enrollment() {
        var protection = new PushBindingProtection(new Mock<IDataProtectionProvider>(MockBehavior.Strict).Object);
        var codec = new AddPushSubscriptionRequestCodec<SchemataPushSubscription>(protection);
        var body = codec.EncodeRequest(new("owners/one", "email", "primary", new() { ["locale"] = "en" }));
        var add = codec.DecodeRequest(body, null);

        Assert.Equal(("owners/one", "email", "primary"), (add.Owner, add.Provider, add.ProviderKey));
        Assert.Equal("en", add.Metadata!["locale"]);
    }

    [Fact]
    public void Preserve_The_Requested_Subscription_Page_And_Cursor() {
        var codec = new GetPushSubscriptionsQueryCodec<SchemataPushSubscription>();
        var body = codec.EncodeRequest(new("owners/one", "email", 7, "cursor"));
        var page = codec.DecodeRequest(body, null);

        Assert.Equal(("owners/one", "email", 7, "cursor"), (page.Owner, page.Provider, page.PageSize, page.PageToken));
    }
}
