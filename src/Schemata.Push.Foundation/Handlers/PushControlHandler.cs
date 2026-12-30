using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation.Handlers;

/// <summary>
///     Shared control-plane handler for HTTP and gRPC subscription management and push sends.
///     Enforces provider-specific control policies before delegating to internal commands via
///     <see cref="IRequestExecutor" /> so each request enters Dispatch exactly once.
/// </summary>
public sealed class PushControlHandler(
    IPushOwnerResolver owners,
    IRequestExecutor   executor
) : IRequestHandler<CreatePushControlRequest, PushSubscriptionInfo?>,
    IRequestHandler<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>,
    IRequestHandler<DeletePushControlRequest, Unit>,
    IRequestHandler<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>,
    IRequestHandler<SendPushControlRequest, PushResult>
{
    public async Task<PushSubscriptionInfo?> HandleAsync(
        CreatePushControlRequest request,
        AdviceContext            context,
        CancellationToken        ct = default
    ) {
        var owner       = Owner(request.Principal);
        var provider    = Required(request.Provider, "provider");
        var providerKey = Required(request.ProviderKey, "provider_key");

        var policy = context.ServiceProvider.GetKeyedService<IPushSubscriptionControlPolicy>(provider)
            ?? throw new PermissionDeniedException();
        await policy.AuthorizeCreateAsync(request.Principal, owner, providerKey, request.Metadata, ct);

        var subscription = await executor.ExecuteAsync<AddPushSubscriptionRequest, SchemataPushSubscription?>(
            new(owner, provider, providerKey, request.Metadata, request.Registration) { Principal = request.Principal },
            context,
            ct);
        return subscription is null ? null : PushSubscriptionInfo.From(subscription);
    }

    public async Task<PushSubscriptionPage<PushSubscriptionInfo>> HandleAsync(
        ListPushControlRequest request,
        AdviceContext          context,
        CancellationToken      ct = default
    ) {
        var owner = Owner(request.Principal);
        var page = await executor.ExecuteAsync<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>(
            new(owner, request.Provider, request.PageSize, request.PageToken), context, ct);
        var result = new List<PushSubscriptionInfo>(page.Subscriptions.Count);
        foreach (var subscription in page.Subscriptions) {
            result.Add(PushSubscriptionInfo.From(subscription));
        }

        return new(result, page.NextPageToken);
    }

    public async Task<Unit> HandleAsync(
        DeletePushControlRequest request,
        AdviceContext            context,
        CancellationToken        ct = default
    ) {
        var owner = Owner(request.Principal);
        return await executor.ExecuteAsync<RemovePushSubscriptionRequest, Unit>(
            new(owner, Required(request.Subscription, "subscription"), request.BindingVersion, request.Timestamp),
            context,
            ct);
    }

    public Task<PushSubscriptionInfo> HandleAsync(
        ChangePushSubscriptionControlRequest request, AdviceContext context, CancellationToken ct = default
    ) {
        var owner = Owner(request.Principal);
        var input = request.Input;
        var reference = Required(input.Subscription, "subscription");
        var change = request.Change switch {
            SubscriptionChange.Pause when input is { Registration: null, Metadata: null } => new PushBindingChange(Paused: true),
            SubscriptionChange.Resume when input is { Registration: null, Metadata: null } => new(Paused: false),
            SubscriptionChange.Rotate when input is { Registration: { Binding: { } binding, Channels: null or [], Topics: null or [] }, Metadata: null } =>
                new(Binding: binding),
            SubscriptionChange.Rebind when input.Registration is { } registration => new(Enrollment: new(registration, input.Metadata)),
            _ => throw Invalid("registration"),
        };
        return executor.ExecuteAsync<ChangePushSubscriptionRequest, PushSubscriptionInfo>(
            new(owner, reference, input.BindingVersion, input.Timestamp, change) { Principal = request.Principal ?? new ClaimsPrincipal() },
            context, ct);
    }

    public async Task<PushResult> HandleAsync(
        SendPushControlRequest request,
        AdviceContext          advice,
        CancellationToken      ct = default
    ) {
        var wire = request.Request ?? throw Invalid("request");

        var notification = new PushNotification(wire.Id ?? string.Empty, ParseContent(wire.Content), BindTarget(wire.Target),
            ParseOptions(wire.Options), wire.Subject, wire.Source, wire.OccurredAt);
        var submission = new SendPushRequest(notification, ParseMode(wire.Mode), request.SubmittedAt, wire.At) {
            ControlPrincipal = request.Principal ?? new ClaimsPrincipal(),
        };

        return await executor.ExecuteAsync<SendPushRequest, PushResult>(submission, advice, ct);
    }

    private string Owner(ClaimsPrincipal? principal) {
        return owners.Resolve(principal) ?? throw new UnauthenticatedException();
    }

    private static string Required(string? value, string field) {
        return !string.IsNullOrWhiteSpace(value) ? value : throw Invalid(field);
    }

    private static PushMode ParseMode(string? mode) {
        return mode switch {
            "immediate" => PushMode.Immediate,
            "queued"    => PushMode.Queued,
            "scheduled" => PushMode.Scheduled,
            _           => throw Invalid("mode"),
        };
    }


    private static PushContent ParseContent(PushControlContent? content) {
        if (content is null) {
            throw Invalid("content");
        }

        if (content.Bytes is null) {
            throw Invalid("content.bytes");
        }

        return PushContent.FromBytes(content.Contract ?? string.Empty, content.MediaType ?? string.Empty, content.Bytes);
    }

    private static PushTarget BindTarget(PushControlTarget? target) {
        if (target is null) throw Invalid("target");

        var hasEndpoints = target.Endpoints is { Count: > 0 };
        var hasCustom = target.CustomKind is not null || target.Params is { Count: > 0 };
        return target.Kind switch {
            "broadcast" when !hasEndpoints && !hasCustom && target is { Topic: null, Channel: null, Subject: null }
                => new BroadcastTarget(),
            "topic" when !hasEndpoints && !hasCustom && target is { Channel: null, Subject: null }
                => new TopicTarget(target.Topic ?? string.Empty),
            "channel" when !hasEndpoints && !hasCustom && target.Subject is null
                => new ChannelTarget(target.Channel ?? string.Empty, target.Topic),
            "recipient" when !hasEndpoints && !hasCustom && target.Channel is null
                => new RecipientTarget(target.Subject ?? string.Empty, target.Topic),
            "fixed" when !hasCustom && target is { Channel: null, Subject: null }
                => new FixedTarget(target.Endpoints is { } endpoints ? [..endpoints] : [], target.Topic),
            "custom" when !hasEndpoints && target is { Topic: null, Channel: null, Subject: null }
                => new CustomTarget(target.CustomKind ?? string.Empty,
                    target.Params is { Count: > 0 } values
                        ? new Dictionary<string, string?>(values, StringComparer.Ordinal)
                        : ImmutableDictionary<string, string?>.Empty),
            _ => throw Invalid("target"),
        };
    }

    private static PushOptions ParseOptions(PushControlOptions? options) {
        if (options is null) {
            return PushOptions.Default;
        }

        return new PushOptions {
            Priority    = options.Priority ?? PushOptions.Default.Priority,
            TimeToLive  = options.TimeToLive,
            CollapseKey = options.CollapseKey,
            DedupId     = options.DedupId,
        };
    }

    private static InvalidArgumentException Invalid(string field) {
        return new(args: new Dictionary<string, string?> { ["field"] = field });
    }
}
