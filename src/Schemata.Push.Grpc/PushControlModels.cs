using System;
using System.Collections.Generic;
using System.Linq;
using ProtoBuf;
using ProtoBuf.WellKnownTypes;
using Schemata.Abstractions.Resource;
using Schemata.Core.Linking;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Grpc;

/// <summary>Wire view of one subscription with provider credentials omitted.</summary>
[ProtoContract]
public sealed class PushSubscriptionView
{
    [ProtoMember(1)]
    public string Uid { get; set; } = string.Empty;

    [ProtoMember(2)]
    public string CanonicalName { get; set; } = string.Empty;

    [ProtoMember(3)]
    public string Provider { get; set; } = string.Empty;

    [ProtoMember(4)]
    public DateTime? CreateTime { get; set; }

    [ProtoMember(5)]
    public DateTime? UpdateTime { get; set; }

    [ProtoMember(6)]
    public string BindingVersion { get; set; } = string.Empty;

    [ProtoMember(7)]
    public string Timestamp { get; set; } = string.Empty;

    [ProtoMember(8)]
    public string[] Channels { get; set; } = [];

    [ProtoMember(9)]
    public string[] Topics { get; set; } = [];

    [ProtoMember(10)]
    public bool Paused { get; set; }

    internal static PushSubscriptionView From(PushSubscriptionInfo subscription) => new() {
        Uid            = subscription.Uid.ToString(),
        CanonicalName  = subscription.CanonicalName ?? string.Empty,
        Provider       = subscription.Provider ?? string.Empty,
        CreateTime     = subscription.CreateTime,
        UpdateTime     = subscription.UpdateTime,
        BindingVersion = subscription.BindingVersion.ToString(),
        Timestamp      = subscription.Timestamp.ToString(),
        Channels       = subscription.Channels,
        Topics         = subscription.Topics,
        Paused         = subscription.Paused,
    };
}

/// <summary>Wire request creating a subscription; the owner is derived from the caller.</summary>
[ProtoContract]
public sealed class CreatePushSubscriptionCommand
{
    [ProtoMember(1)]
    public string Provider { get; set; } = string.Empty;

    [ProtoMember(2)]
    public string ProviderKey { get; set; } = string.Empty;

    [ProtoMember(3)]
    public Dictionary<string, string> Metadata { get; set; } = new();

    [ProtoMember(4)]
    public PushSubscriptionRegistrationMessage? Registration { get; set; }
}

/// <summary>Input-only material for a managed Push subscription.</summary>
[ProtoContract]
public sealed class PushSubscriptionRegistrationMessage
{
    [ProtoMember(1)]
    public string Address { get; set; } = string.Empty;

    [ProtoMember(2)]
    public Dictionary<string, string> Credentials { get; set; } = new();

    [ProtoMember(3)]
    public string[] Channels { get; set; } = [];

    [ProtoMember(4)]
    public string[] Topics { get; set; } = [];

    internal PushSubscriptionRegistration ToRegistration() => new(
        new(Address, Credentials.ToDictionary(pair => pair.Key, pair => (string?)pair.Value)), Channels, Topics);
}

/// <summary>Wire request listing the calling owner's subscriptions.</summary>
[ProtoContract]
public sealed class ListPushSubscriptionsQuery : ILinkRequest
{
    [ProtoMember(1)]
    public string? Provider { get; set; }

    [ProtoMember(2)]
    public int PageSize { get; set; }

    [ProtoMember(3)]
    public string? PageToken { get; set; }

    string? ILinkRequest.GetInput(string name) => name == "provider" ? Provider : null;
}

/// <summary>Wire response listing subscriptions without credentials.</summary>
[ProtoContract]
public sealed class ListPushSubscriptionsResult : IPushLinkResult
{
    [ProtoMember(1)]
    public List<PushSubscriptionView> Subscriptions { get; set; } = [];

    [ProtoMember(2)]
    public string? NextPageToken { get; set; }

    IEnumerable<string> IPushLinkResult.GetLinkProviders() => Subscriptions.Select(subscription => subscription.Provider);
}

/// <summary>Revokes one exact binding. Fields 1 and 2 are reserved for the former addressing identity.</summary>
[ProtoContract]
public sealed class DeletePushSubscriptionCommand
{
    [ProtoMember(3)]
    public string Subscription { get; set; } = string.Empty;

    [ProtoMember(4)]
    public string BindingVersion { get; set; } = string.Empty;

    [ProtoMember(5)]
    public string Timestamp { get; set; } = string.Empty;
}

[ProtoContract]
public sealed class ChangePushSubscriptionCommand
{
    [ProtoMember(1)]
    public string Subscription { get; set; } = string.Empty;

    [ProtoMember(2)]
    public string BindingVersion { get; set; } = string.Empty;

    [ProtoMember(3)]
    public string Timestamp { get; set; } = string.Empty;

    [ProtoMember(4)]
    public PushSubscriptionRegistrationMessage? Registration { get; set; }

    [ProtoMember(5)]
    public Dictionary<string, string> Metadata { get; set; } = new();
}

/// <summary>Arguments shared by the four subscription membership RPCs.</summary>
[ProtoContract]
public sealed class ChangePushMembershipCommand
{
    [ProtoMember(1)]
    public string Subscription { get; set; } = string.Empty;

    [ProtoMember(2)]
    public string BindingVersion { get; set; } = string.Empty;

    [ProtoMember(3)]
    public string Timestamp { get; set; } = string.Empty;

    [ProtoMember(4)]
    public string Value { get; set; } = string.Empty;
}

/// <summary>Wire response confirming removal; carries no payload.</summary>
[ProtoContract]
public sealed class DeletePushSubscriptionResult;

/// <summary>Nonzero wire enum distinguishing missing mode from supplied delivery modes.</summary>
public enum PushWireMode
{
    Unspecified = 0,
    Immediate   = 1,
    Queued      = 2,
    Scheduled   = 3,
}

/// <summary>Selects the dispatch target shape; fields of the chosen shape must be set.</summary>
public enum PushTargetKind
{
    Unspecified = 0,
    Broadcast   = 1,
    Topic       = 2,
    Channel     = 3,
    Recipient   = 4,
    Custom      = 5,
    Fixed       = 6,
}

/// <summary>Wire DTO carrying closed versioned push content over gRPC.</summary>
[ProtoContract]
public sealed class PushContentMessage
{
    [ProtoMember(1)]
    public string Contract { get; set; } = string.Empty;

    [ProtoMember(2)]
    public string MediaType { get; set; } = string.Empty;

    [ProtoMember(3)]
    public byte[]? Bytes { get; set; }
}

/// <summary>Wire DTO identifying one version-bound push endpoint.</summary>
[ProtoContract]
public sealed class PushEndpointMessage
{
    [ProtoMember(1)]
    public string Provider { get; set; } = string.Empty;

    [ProtoMember(2)]
    public string Reference { get; set; } = string.Empty;

    [ProtoMember(3)]
    public string Version { get; set; } = string.Empty;

    internal static PushEndpointMessage From(PushEndpoint endpoint) => new() {
        Provider  = endpoint.Provider,
        Reference = endpoint.Reference,
        Version   = endpoint.Version.ToString(),
    };
}

/// <summary>Wire DTO selecting a logical audience or fixed list of version-bound endpoints.</summary>
[ProtoContract]
public sealed class PushTargetMessage
{
    [ProtoMember(1)]
    public PushTargetKind Kind { get; set; }

    [ProtoMember(2)]
    public string? Topic { get; set; }

    [ProtoMember(3)]
    public string? Channel { get; set; }

    [ProtoMember(4)]
    public string? Subject { get; set; }

    [ProtoMember(5)]
    public string? CustomKind { get; set; }

    [ProtoMember(6)]
    public List<PushParameter> Params { get; set; } = [];

    [ProtoMember(8)]
    public List<SubscriptionRefMessage> Endpoints { get; set; } = [];
}

/// <summary>Input-only versioned subscription reference.</summary>
[ProtoContract]
public sealed class SubscriptionRefMessage
{
    [ProtoMember(1)]
    public string? Subscription { get; set; }

    [ProtoMember(2)]
    public string? BindingVersion { get; set; }
}

/// <summary>Custom target parameter, distinguishing an omitted value from an empty string.</summary>
[ProtoContract]
public sealed class PushParameter
{
    [ProtoMember(1)]
    public string Key { get; set; } = string.Empty;

    [ProtoMember(2)]
    public string? Value { get; set; }
}

/// <summary>Wire request for unified push submission over gRPC.</summary>
[ProtoContract]
public sealed class SendPushCommand
{
    [ProtoMember(1)]
    public string? Id { get; set; }

    [ProtoMember(2)]
    public PushWireMode Mode { get; set; }

    [ProtoMember(3)]
    public DateTime? At { get; set; }

    [ProtoMember(5)]
    public PushContentMessage? Content { get; set; }

    [ProtoMember(6)]
    public PushTargetMessage? Target { get; set; }

    [ProtoMember(7)]
    public SendPushOptions? Options { get; set; }

    [ProtoMember(8)]
    public string? Subject { get; set; }

    [ProtoMember(10)]
    public string? Source { get; set; }

    [ProtoMember(11)]
    public DateTime? OccurredAt { get; set; }
}

public sealed class SendPushOptions
{
    internal bool      InvalidDuration { get; set; }
    internal Duration? RawDuration     { get; set; }

    public PushPriority? Priority { get; set; }

    public TimeSpan? TimeToLive { get; set; }

    public string? CollapseKey { get; set; }

    public string? DedupId { get; set; }
}

/// <summary>Wire DTO projecting <see cref="OperationStatus" />.</summary>
[ProtoContract]
public sealed class PushOperationStatusMessage
{
    [ProtoMember(1)]
    public int Code { get; set; }

    [ProtoMember(2)]
    public string? Message { get; set; }

    internal static PushOperationStatusMessage From(OperationStatus status) => new() {
        Code    = status.Code,
        Message = status.Message,
    };
}

/// <summary>Wire DTO projecting <see cref="OperationResponse" />.</summary>
[ProtoContract]
public sealed class PushOperationResponseMessage
{
    [ProtoMember(1)]
    public string? Output { get; set; }

    internal static PushOperationResponseMessage From(OperationResponse response) => new() {
        Output = response.Output,
    };
}

/// <summary>Wire DTO projecting <see cref="OperationMetadata" />.</summary>
[ProtoContract]
public sealed class PushOperationMetadataMessage
{
    [ProtoMember(1)]
    public string? Method { get; set; }

    [ProtoMember(2)]
    public string? Job { get; set; }

    [ProtoMember(3)]
    public string? Subject { get; set; }

    [ProtoMember(4)]
    public DateTime StartTime { get; set; }

    [ProtoMember(5)]
    public DateTime? EndTime { get; set; }

    internal static PushOperationMetadataMessage From(OperationMetadata metadata) => new() {
        Method    = metadata.Method,
        Job       = metadata.Job,
        Subject   = metadata.Subject,
        StartTime = DateTime.SpecifyKind(metadata.StartTime, DateTimeKind.Utc),
        EndTime   = metadata.EndTime is { } end ? DateTime.SpecifyKind(end, DateTimeKind.Utc) : null,
    };
}

/// <summary>Wire DTO projecting <see cref="Operation" /> for accepted push jobs and retries.</summary>
[ProtoContract]
public sealed class PushOperationMessage
{
    [ProtoMember(1)]
    public string? Name { get; set; }

    [ProtoMember(2)]
    public string? CanonicalName { get; set; }

    [ProtoMember(3)]
    public bool Done { get; set; }

    [ProtoMember(4)]
    public PushOperationStatusMessage? Error { get; set; }

    [ProtoMember(5)]
    public PushOperationResponseMessage? Response { get; set; }

    [ProtoMember(6)]
    public PushOperationMetadataMessage? Metadata { get; set; }

    internal static PushOperationMessage From(Operation operation) => new() {
        Name          = operation.Name,
        CanonicalName = operation.CanonicalName,
        Done          = operation.Done,
        Error         = operation.Error is { } error ? PushOperationStatusMessage.From(error) : null,
        Response      = operation.Response is { } response ? PushOperationResponseMessage.From(response) : null,
        Metadata      = operation.Metadata is { } metadata ? PushOperationMetadataMessage.From(metadata) : null,
    };
}

/// <summary>Single-layer per-endpoint delivery outcome over gRPC.</summary>
[ProtoContract]
public sealed class TransportOutcome
{
    [ProtoMember(1)]
    public string DeliveryId { get; set; } = string.Empty;

    [ProtoMember(2)]
    public PushEndpointMessage? Endpoint { get; set; }

    [ProtoMember(3)]
    public int? Attempt { get; set; }

    [ProtoMember(4)]
    public DateTime? StartedAt { get; set; }

    [ProtoMember(5)]
    public TransportStatus Status { get; set; }

    [ProtoMember(6)]
    public string? Reason { get; set; }

    [ProtoMember(7)]
    public string? Receipt { get; set; }

    [ProtoMember(8)]
    public DateTime? RetryAt { get; set; }

    [ProtoMember(9)]
    public PushOperationMessage? Retry { get; set; }

    [ProtoMember(10)]
    public string? RetryReason { get; set; }

    internal static TransportOutcome From(DeliveryOutcome outcome) => new() {
        DeliveryId  = outcome.DeliveryId,
        Endpoint    = PushEndpointMessage.From(outcome.Endpoint),
        Attempt     = outcome.Attempt,
        StartedAt   = outcome.StartedAt?.UtcDateTime,
        Status      = outcome.Result.Status,
        Reason      = outcome.Result.Reason,
        Receipt     = outcome.Result.Receipt,
        RetryAt     = outcome.Result.RetryAt?.UtcDateTime,
        Retry       = outcome.Retry is { } retry ? PushOperationMessage.From(retry) : null,
        RetryReason = outcome.RetryReason,
    };
}

/// <summary>Wire DTO projecting <see cref="PushReport" />.</summary>
[ProtoContract]
public sealed class PushReportMessage
{
    [ProtoMember(1)]
    public string NotificationId { get; set; } = string.Empty;

    [ProtoMember(2)]
    public PushSummary Summary { get; set; }

    [ProtoMember(3)]
    public List<TransportOutcome> Outcomes { get; set; } = [];

    internal static PushReportMessage From(PushReport report) {
        var message = new PushReportMessage {
            NotificationId = report.NotificationId,
            Summary        = report.Summary,
        };
        foreach (var outcome in report.Outcomes) {
            message.Outcomes.Add(TransportOutcome.From(outcome));
        }

        return message;
    }
}

/// <summary>Wire response carrying mutually exclusive <see cref="Report" /> or <see cref="Operation" />.</summary>
[ProtoContract]
public sealed class SendPushResult
{
    [ProtoMember(1)]
    public string NotificationId { get; set; } = string.Empty;

    [ProtoMember(2)]
    public PushWireMode Requested { get; set; }

    [ProtoMember(3)]
    public PushWireMode Actual { get; set; }

    [ProtoMember(4)]
    public string? FallbackReason { get; set; }

    [ProtoMember(5)]
    public PushReportMessage? Report { get; set; }

    [ProtoMember(6)]
    public PushOperationMessage? Operation { get; set; }
}
