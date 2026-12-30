using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Advisors;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Push.Foundation.Handlers;

/// <summary>
///     Validates notification submission, freezes delivery deadlines, selects scheduled or immediate
///     execution, and falls back to immediate delivery only when <see cref="IScheduler" /> is absent.
/// </summary>
public sealed class SendPushHandler(
    IRequestExecutor         executor,
    TimeProvider?            time   = null,
    ILogger<SendPushHandler>? logger = null
) : IRequestHandler<SendPushRequest, PushResult>
{
    private const int MaxNotificationIdLength = 256;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<PushResult> HandleAsync(
        SendPushRequest   request,
        AdviceContext     context,
        CancellationToken ct = default
    ) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        var services = context.ServiceProvider;
        var notification = request.Notification
            ?? throw Invalid("notification");

        ValidateNotificationId(notification.Id);
        ValidateModeAndSchedule(request.Mode, request.At);
        ValidateContent(notification.Content, services);
        var catalog = services.GetRequiredService<PushProviderCatalog>();
        var target = NormalizeTarget(notification.Target, catalog.SubscriptionNames);
        ValidateOptions(notification.Options);
        if (!ReferenceEquals(notification.Target, target)) {
            notification = notification with { Target = target };
            request = request with { Notification = notification };
        }

        var audiencePolicy = services.GetService<IPushAudiencePolicy>();
        if (target is BroadcastTarget && audiencePolicy is null) {
            throw new PermissionDeniedException();
        }
        if (audiencePolicy is not null) {
            await audiencePolicy.AuthorizeAsync(request, ct);
        }

        var providers = await AuthorizeProvidersAsync(request, catalog.Names, services, ct);
        ImmutableArray<PushEndpoint> fixedEndpoints = [];
        if (target is FixedTarget fixedTarget && !providers.IsEmpty) {
            fixedEndpoints = await services.GetRequiredService<ISubscriptionTargets>().ResolveAsync(fixedTarget, providers, ct);
            var selected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var endpoint in fixedEndpoints) selected.Add(endpoint.Provider);
            providers = providers.Where(selected.Contains).ToImmutableArray();
        }

        var (expires, deadlines) = FreezeDeadlines(request, providers, services);
        var now = _time.GetUtcNow();
        EnsureNotAlreadyExpired(expires, deadlines, providers, request.Mode, request.At, now);

        var initial = new InitialDelivery(notification, request.Mode, request.SubmittedAt, expires, deadlines, providers, fixedEndpoints);

        ct.ThrowIfCancellationRequested();
        var requested = request.Mode;
        if (requested != PushMode.Immediate) {
            var scheduler = services.GetService<IScheduler>();
            if (scheduler is not null) {
                var due = request.At ?? _time.GetUtcNow();
                var fire = PushDispatchJob.PrepareSubmission(initial, due, notification.Subject, services);
                ct.ThrowIfCancellationRequested();
                var operation = await PushDispatchJob.SubmitAsync(scheduler, fire, context, ct);
                return new PushAccepted(notification.Id, requested, operation);
            }

            ct.ThrowIfCancellationRequested();
            logger?.LogWarning(
                PushConstants.SchedulerUnavailable,
                "Sending {NotificationId} immediately: {Mode} requested for {At}, scheduler unavailable.",
                notification.Id,
                requested,
                request.At);
        }

        var report = await executor.ExecuteAsync<DeliverPushRequest, PushReport>(
            new(initial with { Mode = PushMode.Immediate }, notification.Subject),
            context,
            ct);
        return new PushExecuted(
            notification.Id,
            requested,
            report,
            requested == PushMode.Immediate ? null : "scheduler_unavailable");
    }

    private static void ValidateNotificationId(string? id) {
        if (string.IsNullOrWhiteSpace(id) || id.Length > MaxNotificationIdLength) {
            throw Invalid("id");
        }

        foreach (var c in id) {
            if (char.IsControl(c)) {
                throw Invalid("id");
            }
        }
    }

    private static void ValidateModeAndSchedule(PushMode mode, DateTimeOffset? at) {
        if (!Enum.IsDefined(mode)) {
            throw Invalid("mode");
        }

        if (mode == PushMode.Scheduled && at is null) {
            throw Invalid("at");
        }

        if (mode != PushMode.Scheduled && at is not null) {
            throw Invalid("at");
        }
    }

    private static async ValueTask<ImmutableArray<string>> AuthorizeProvidersAsync(
        SendPushRequest request, ImmutableArray<string> providers, IServiceProvider services, CancellationToken ct
    ) {
        var custom = request.Notification.Target as CustomTarget;
        var principal = request.ControlPrincipal;
        if (custom is null && principal is null) return providers;

        var probe = services.GetRequiredService<IServiceProviderIsKeyedService>();
        var allowed = ImmutableArray.CreateBuilder<string>();
        var supported = false;
        PermissionDeniedException? denied = null;
        foreach (var provider in providers) {
            if (custom is not null && !probe.IsKeyedService(typeof(IPushTargetResolver), (provider, custom.CustomKind))) continue;
            supported = true;
            if (principal is not null) {
                var policy = services.GetKeyedService<IPushControlPolicy>(provider);
                if (policy is null) continue;
                try {
                    await policy.AuthorizeAsync(principal, request, ct);
                } catch (PermissionDeniedException error) {
                    denied ??= error;
                    continue;
                }
            }

            allowed.Add(provider);
        }

        if (custom is not null && !supported) throw Invalid("target.custom_kind");
        if (principal is not null && allowed.Count == 0) throw denied ?? new PermissionDeniedException();
        return allowed.ToImmutable();
    }

    private static void ValidateContent(PushContent? content, IServiceProvider services) {
        if (content is null) {
            throw Invalid("content");
        }

        if (string.IsNullOrWhiteSpace(content.Contract)) {
            throw Invalid("content.contract");
        }

        if (string.IsNullOrWhiteSpace(content.MediaType)) {
            throw Invalid("content.media_type");
        }
    }

    internal static PushTarget NormalizeTarget(PushTarget? target, ResourceNameDescriptor subscriptionNames) {
        switch (target) {
            case BroadcastTarget:
            case CustomTarget { CustomKind: var kind, Params: not null } when !string.IsNullOrWhiteSpace(kind):
                return target;
            case RecipientTarget recipient when !string.IsNullOrWhiteSpace(recipient.Subject):
                return ValidateTopic(recipient, recipient.Topic);
            case TopicTarget topic:
                return !string.IsNullOrWhiteSpace(topic.Topic) ? topic : throw Invalid("target.topic");
            case ChannelTarget channel when !string.IsNullOrWhiteSpace(channel.Channel):
                return ValidateTopic(channel, channel.Topic);
            case FixedTarget fixedTarget when !fixedTarget.Endpoints.IsDefaultOrEmpty:
                ValidateTopic(fixedTarget, fixedTarget.Topic);
                var versions = new Dictionary<string, Guid>(StringComparer.Ordinal);
                ImmutableArray<SubscriptionRef>.Builder? unique = null;
                for (var i = 0; i < fixedTarget.Endpoints.Length; i++) {
                    var endpoint = fixedTarget.Endpoints[i];
                    if (endpoint is null || string.IsNullOrWhiteSpace(endpoint.Subscription)
                     || subscriptionNames.ParseCanonicalName(endpoint.Subscription) is null
                     || endpoint.BindingVersion == Guid.Empty) {
                        throw Invalid("target.endpoints");
                    }

                    if (versions.TryAdd(endpoint.Subscription, endpoint.BindingVersion)) {
                        unique?.Add(endpoint);
                    } else {
                        if (versions[endpoint.Subscription] != endpoint.BindingVersion) throw Invalid("target.endpoints");
                        if (unique is null) {
                            unique = ImmutableArray.CreateBuilder<SubscriptionRef>(fixedTarget.Endpoints.Length);
                            for (var n = 0; n < i; n++) unique.Add(fixedTarget.Endpoints[n]);
                        }
                    }
                }

                return unique is null ? fixedTarget : fixedTarget with { Endpoints = unique.ToImmutable() };
            case FixedTarget:
                throw Invalid("target.endpoints");
            default:
                throw Invalid("target");
        }
    }

    private static PushTarget ValidateTopic(PushTarget target, string? topic) {
        return topic is null || !string.IsNullOrWhiteSpace(topic) ? target : throw Invalid("target.topic");
    }

    private static void ValidateOptions(PushOptions? options) {
        if (options is null) {
            throw Invalid("options");
        }

        if (!Enum.IsDefined(options.Priority)) {
            throw Invalid("options.priority");
        }

        if (options.TimeToLive is { } ttl && ttl < TimeSpan.Zero) {
            throw Invalid("options.time_to_live");
        }
    }

    private static (DateTimeOffset? Expires, ImmutableArray<ProviderExpiry> Deadlines) FreezeDeadlines(
        SendPushRequest        request,
        ImmutableArray<string> providers,
        IServiceProvider       services
    ) {
        DateTimeOffset? expires = null;
        if (request.Notification.Options.TimeToLive is { } lifetime) {
            try {
                expires = request.SubmittedAt + lifetime;
            } catch (ArgumentOutOfRangeException) {
                throw Invalid("options.time_to_live");
            }
        }

        var content = request.Notification.Content;
        var contentDeadline = services.GetKeyedService<IPushContentDeadline>(content.Contract)
                                      ?.GetExpiresAt(content);
        if (contentDeadline is { } limit && (expires is null || limit < expires.Value)) {
            expires = limit;
        }

        var deadlines = ImmutableArray.CreateBuilder<ProviderExpiry>();
        foreach (var provider in providers) {
            var providerLifetime = services.GetKeyedService<IPushLifetime>(provider);
            if (providerLifetime is null) {
                continue;
            }

            DateTimeOffset? until;
            try {
                until = providerLifetime.GetExpiry(request.SubmittedAt, request.Notification.Options);
            } catch (ArgumentOutOfRangeException) {
                throw Invalid("options.time_to_live");
            }

            if (until is { } providerExpiry) {
                deadlines.Add(new(provider, providerExpiry));
            }
        }

        return (expires, deadlines.ToImmutable());
    }

    private static void EnsureNotAlreadyExpired(
        DateTimeOffset?                expires,
        ImmutableArray<ProviderExpiry> deadlines,
        ImmutableArray<string>         providers,
        PushMode                       mode,
        DateTimeOffset?                at,
        DateTimeOffset                 now
    ) {
        var checkTime = mode == PushMode.Scheduled && at is { } due && due > now ? due : now;

        if (expires is { } limit && (now >= limit || (at is { } scheduled && scheduled >= limit) || checkTime >= limit)) {
            throw new FailedPreconditionException(args: new Dictionary<string, string?> {
                ["reason"] = "expired",
            });
        }

        if (deadlines.Length == providers.Length && deadlines.Length > 0) {
            var allExpired = true;
            foreach (var item in deadlines) {
                if (now < item.ExpiresAt && (at is null || at.Value < item.ExpiresAt) && checkTime < item.ExpiresAt) {
                    allExpired = false;
                    break;
                }
            }

            if (allExpired) {
                throw new FailedPreconditionException(args: new Dictionary<string, string?> {
                    ["reason"] = "expired",
                });
            }
        }
    }

    private static InvalidArgumentException Invalid(string field) {
        return new(args: new Dictionary<string, string?> { ["field"] = field });
    }
}
