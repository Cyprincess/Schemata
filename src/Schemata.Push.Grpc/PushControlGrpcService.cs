using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Grpc.Core;
using ProtoBuf.Grpc;
using Schemata.Abstractions;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Grpc;

public sealed class PushControlGrpcService(IRequestDispatcher dispatcher, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async ValueTask<PushSubscriptionView> CreateAsync(CreatePushSubscriptionCommand request, CallContext context = default) {
        var result = await dispatcher.SendAsync<CreatePushControlRequest, PushSubscriptionInfo?>(
            new(Caller(context), request.Provider, request.ProviderKey,
                request.Metadata.ToDictionary(pair => pair.Key, pair => (string?)pair.Value),
                request.Registration?.ToRegistration()), context.CancellationToken);
        return result is null ? new() : PushSubscriptionView.From(result);
    }

    public async ValueTask<ListPushSubscriptionsResult> ListAsync(ListPushSubscriptionsQuery request, CallContext context = default) {
        var page = await dispatcher.SendAsync<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>(
            new(Caller(context), request.Provider, request.PageSize, request.PageToken), context.CancellationToken);
        var result = new ListPushSubscriptionsResult { NextPageToken = page.NextPageToken };
        foreach (var subscription in page.Subscriptions) {
            result.Subscriptions.Add(PushSubscriptionView.From(subscription));
        }

        return result;
    }

    public async ValueTask<DeletePushSubscriptionResult> DeleteAsync(DeletePushSubscriptionCommand request, CallContext context = default) {
        Guid.TryParse(request.BindingVersion, out var version);
        Guid.TryParse(request.Timestamp, out var timestamp);
        _ = await dispatcher.SendAsync<DeletePushControlRequest, Unit>(
            new(Caller(context), request.Subscription, version, timestamp), context.CancellationToken);
        return new();
    }

    public ValueTask<PushSubscriptionView> PauseAsync(ChangePushSubscriptionCommand request, CallContext context = default) =>
        ChangeSubscriptionAsync(SubscriptionChange.Pause, request, context);

    public ValueTask<PushSubscriptionView> ResumeAsync(ChangePushSubscriptionCommand request, CallContext context = default) =>
        ChangeSubscriptionAsync(SubscriptionChange.Resume, request, context);

    public ValueTask<PushSubscriptionView> RotateAsync(ChangePushSubscriptionCommand request, CallContext context = default) =>
        ChangeSubscriptionAsync(SubscriptionChange.Rotate, request, context);

    public ValueTask<PushSubscriptionView> RebindAsync(ChangePushSubscriptionCommand request, CallContext context = default) =>
        ChangeSubscriptionAsync(SubscriptionChange.Rebind, request, context);

    private async ValueTask<PushSubscriptionView> ChangeSubscriptionAsync(
        SubscriptionChange change, ChangePushSubscriptionCommand request, CallContext context
    ) {
        Guid.TryParse(request.BindingVersion, out var version);
        Guid.TryParse(request.Timestamp, out var timestamp);
        var input = new PushSubscriptionChangeInput(request.Subscription, version, timestamp, request.Registration?.ToRegistration(),
            request.Metadata.Count == 0 ? null : request.Metadata.ToDictionary(pair => pair.Key, pair => (string?)pair.Value));
        var result = await dispatcher.SendAsync<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>(
            new(change, input) { Principal = Caller(context) }, context.CancellationToken);
        return PushSubscriptionView.From(result);
    }

    public ValueTask<PushSubscriptionView> JoinChannelAsync(ChangePushMembershipCommand request, CallContext context = default) =>
        ChangeMembershipAsync(MembershipChange.JoinChannel, request, context);

    public ValueTask<PushSubscriptionView> LeaveChannelAsync(ChangePushMembershipCommand request, CallContext context = default) =>
        ChangeMembershipAsync(MembershipChange.LeaveChannel, request, context);

    public ValueTask<PushSubscriptionView> SubscribeTopicAsync(ChangePushMembershipCommand request, CallContext context = default) =>
        ChangeMembershipAsync(MembershipChange.SubscribeTopic, request, context);

    public ValueTask<PushSubscriptionView> UnsubscribeTopicAsync(ChangePushMembershipCommand request, CallContext context = default) =>
        ChangeMembershipAsync(MembershipChange.UnsubscribeTopic, request, context);

    private async ValueTask<PushSubscriptionView> ChangeMembershipAsync(
        MembershipChange change, ChangePushMembershipCommand request, CallContext context
    ) {
        Guid.TryParse(request.BindingVersion, out var bindingVersion);
        Guid.TryParse(request.Timestamp, out var timestamp);
        var result = await dispatcher.SendAsync<ChangePushMembershipRequest, PushSubscriptionInfo>(
            new(request.Subscription, bindingVersion, timestamp, change, request.Value) { Principal = Caller(context) },
            context.CancellationToken);
        return PushSubscriptionView.From(result);
    }

    public async ValueTask<SendPushResult> SendAsync(SendPushCommand request, CallContext context = default) {
        if (request.Options is { InvalidDuration: true }) {
            throw new InvalidArgumentException(args: new Dictionary<string, string?> { ["field"] = "options.time_to_live" });
        }

        var wire = new SendPushWireRequest {
            Id        = request.Id,
            Mode      = ToWireMode(request.Mode),
            At        = request.At is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : null,
            Content   = request.Content is { } content
                ? new PushControlContent(content.Contract, content.MediaType, content.Bytes ?? [])
                : null,
            Target    = ToControlTarget(request.Target),
            Options   = request.Options is { } opt
                ? new PushControlOptions(opt.Priority, opt.TimeToLive, opt.CollapseKey, opt.DedupId)
                : null,
            Subject    = request.Subject,
            Source     = request.Source,
            OccurredAt = request.OccurredAt is { } occurred ? new DateTimeOffset(DateTime.SpecifyKind(occurred, DateTimeKind.Utc)) : null,
        };

        var result = await dispatcher.SendAsync<SendPushControlRequest, PushResult>(
            new(Caller(context), wire, _time.GetUtcNow()),
            context.CancellationToken);

        return result switch {
            PushExecuted executed => new SendPushResult {
                NotificationId = executed.NotificationId,
                Requested      = FromPushMode(executed.Requested),
                Actual         = FromPushMode(executed.Actual),
                FallbackReason = executed.FallbackReason,
                Report         = PushReportMessage.From(executed.Report),
                Operation      = null,
            },
            PushAccepted accepted => new SendPushResult {
                NotificationId = accepted.NotificationId,
                Requested      = FromPushMode(accepted.Requested),
                Actual         = FromPushMode(accepted.Actual),
                FallbackReason = null,
                Report         = null,
                Operation      = PushOperationMessage.From(accepted.Operation),
            },
            _ => throw new InvalidOperationException($"Unsupported push result type '{result.GetType().FullName}'."),
        };
    }

    private static string? ToWireMode(PushWireMode mode) => mode switch {
        PushWireMode.Unspecified => null,
        PushWireMode.Immediate   => "immediate",
        PushWireMode.Queued      => "queued",
        PushWireMode.Scheduled   => "scheduled",
        _                        => ((int)mode).ToString(CultureInfo.InvariantCulture),
    };

    private static PushWireMode FromPushMode(PushMode mode) => mode switch {
        PushMode.Immediate => PushWireMode.Immediate,
        PushMode.Queued    => PushWireMode.Queued,
        PushMode.Scheduled => PushWireMode.Scheduled,
        _                  => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported push mode."),
    };

    private static PushControlTarget? ToControlTarget(PushTargetMessage? target) {
        if (target is null) {
            return null;
        }

        var kind = target.Kind switch {
            PushTargetKind.Unspecified => null,
            PushTargetKind.Broadcast   => "broadcast",
            PushTargetKind.Topic       => "topic",
            PushTargetKind.Channel     => "channel",
            PushTargetKind.Recipient   => "recipient",
            PushTargetKind.Custom      => "custom",
            PushTargetKind.Fixed       => "fixed",
            _                          => ((int)target.Kind).ToString(CultureInfo.InvariantCulture),
        };

        List<SubscriptionRef>? endpoints = null;
        if (target.Endpoints.Count > 0) {
            endpoints = new List<SubscriptionRef>(target.Endpoints.Count);
            foreach (var endpoint in target.Endpoints) {
                Guid.TryParse(endpoint.BindingVersion, out var version);
                endpoints.Add(new(endpoint.Subscription ?? string.Empty, version));
            }
        }

        Dictionary<string, string?>? customParams = null;
        if (target.Params.Count > 0) {
            customParams = new(target.Params.Count, StringComparer.Ordinal);
            foreach (var parameter in target.Params) {
                if (!customParams.TryAdd(parameter.Key, parameter.Value)) {
                    throw new InvalidArgumentException(args: new Dictionary<string, string?> { ["field"] = "target.params" });
                }
            }
        }

        return new(kind, target.Topic, target.Channel, target.Subject, target.CustomKind, customParams, endpoints);
    }

    // The server-side push control surface always runs under an HTTP-hosted gRPC call; a call
    // context without a server call context is a programming error, not an anonymous request.
    private static ClaimsPrincipal Caller(CallContext context) {
        return context.ServerCallContext is { } server
            ? server.GetHttpContext().User
            : throw new InvalidOperationException("The push control service requires a server call context.");
    }
}
