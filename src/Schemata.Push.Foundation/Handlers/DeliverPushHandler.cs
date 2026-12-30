using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schemata.Abstractions.Advisors;
using Schemata.Advice;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Jobs;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Advisors;
using Schemata.Scheduling.Skeleton;

namespace Schemata.Push.Foundation.Handlers;

/// <summary>
///     Expands audiences before the first send, invokes each bound endpoint sequentially with
///     preflight eligibility and content resolution, schedules optional per-target retries, and
///     aggregates the <see cref="PushReport" />.
/// </summary>
public sealed class DeliverPushHandler(
    TimeProvider?                time   = null,
    ILogger<DeliverPushHandler>? logger = null
) : IRequestHandler<DeliverPushRequest, PushReport>
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private readonly record struct DeliveryWork(
        PushDelivery Delivery,
        int          NextAttempt,
        int          PreviousMaxAttempts
    );

    public async Task<PushReport> HandleAsync(
        DeliverPushRequest request,
        AdviceContext      context,
        CancellationToken  ct = default
    ) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        var services = context.ServiceProvider;
        var catalog = services.GetRequiredService<PushProviderCatalog>();
        var (notificationId, items) = await PrepareWorkAsync(request.Plan, services, catalog, ct);
        foreach (var item in items) {
            var provider = item.Delivery.Endpoint.Provider;
            if (catalog.CountTransports(provider) > 1) {
                throw new InvalidOperationException($"Multiple push transports for '{provider}'.");
            }
        }

        var transports = new Dictionary<string, IPushTransport?>(StringComparer.Ordinal);
        IPushDeliveryObserver[] observers = items.Count == 0 ? [] : ResolveObservers(services);

        var outcomes = ImmutableArray.CreateBuilder<DeliveryOutcome>(items.Count);
        try {
            foreach (var item in items) {
                ct.ThrowIfCancellationRequested();
                var (outcome, attempt, retryBaseDelivery, targetResolver) = await DeliverOneAsync(
                    item, transports, catalog, context, ct);
                var index = outcomes.Count;
                outcomes.Add(outcome);
                try {
                    if (!ct.IsCancellationRequested && attempt is not null
                     && outcome.Result.Status == TransportStatus.TransientFailure
                     && request.Plan is RetryDelivery or InitialDelivery { Mode: PushMode.Queued or PushMode.Scheduled }) {
                        outcomes[index] = await TryScheduleRetryAsync(outcome, attempt, retryBaseDelivery,
                            item.PreviousMaxAttempts, targetResolver, request.Subject, context, ct);
                    }
                } finally {
                    await ObserveAsync(outcomes[index], observers, ct.IsCancellationRequested ? CancellationToken.None : ct);
                }
                ct.ThrowIfCancellationRequested();
            }
        } catch (OperationCanceledException error) when (ct.IsCancellationRequested) {
            if (outcomes.Count == 0) {
                throw;
            }

            var partial = outcomes.ToImmutable();
            throw new PushExecutionCanceledException(
                new PushReport(notificationId, Summarize(partial), partial),
                ct,
                error);
        }

        var final = outcomes.ToImmutable();
        return new PushReport(notificationId, Summarize(final), final);
    }

    private static async Task<(string NotificationId, List<DeliveryWork> Items)> PrepareWorkAsync(
        PushDeliveryPlan plan, IServiceProvider services, PushProviderCatalog catalog, CancellationToken ct
    ) {
        switch (plan) {
            case InitialDelivery initial: {
                var notification = initial.Notification;
                var items = new List<DeliveryWork>();
                if (notification.Target is FixedTarget) {
                    foreach (var endpoint in initial.FixedEndpoints) {
                        if (initial.AllowedProviders.Contains(endpoint.Provider)) {
                            items.Add(CreateWork(initial, endpoint, ResolveProviderDeadline(initial, endpoint.Provider)));
                        }
                    }
                    return (notification.Id, items);
                }

                foreach (var provider in initial.AllowedProviders) {
                    ct.ThrowIfCancellationRequested();
                    if (catalog.CountTransports(provider) == 0) continue;

                    var deadline = ResolveProviderDeadline(initial, provider);
                    var resolver = PushProviderCatalog.GetResolver(services, provider, notification.Target);
                    var endpoints = resolver is null
                        ? await services.GetRequiredService<ISubscriptionTargets>().ResolveAsync(notification.Target, provider, ct)
                        : await resolver.ResolveAsync(notification.Target, ct);
                    var versions = new Dictionary<string, Guid>(StringComparer.Ordinal);
                    foreach (var endpoint in endpoints) {
                        if (endpoint is null || !string.Equals(endpoint.Provider, provider, StringComparison.Ordinal)
                         || string.IsNullOrWhiteSpace(endpoint.Reference) || endpoint.Version == Guid.Empty) {
                            throw new InvalidOperationException("Invalid push endpoint returned by the target resolver.");
                        }

                        if (versions.TryAdd(endpoint.Reference, endpoint.Version)) {
                            items.Add(CreateWork(initial, endpoint, deadline));
                        } else if (versions[endpoint.Reference] != endpoint.Version) {
                            throw new InvalidOperationException("Conflicting push endpoint versions returned by the target resolver.");
                        }
                    }
                }

                return (notification.Id, items);
            }

            case RetryDelivery retry:
                return (retry.Delivery.NotificationId, [new(retry.Delivery, retry.NextAttempt, retry.MaxAttempts)]);

            default:
                throw new InvalidOperationException("Unsupported push delivery plan.");
        }
    }

    private static DeliveryWork CreateWork(InitialDelivery initial, PushEndpoint endpoint, DateTimeOffset? deadline) {
        var notification = initial.Notification;
        return new(new PushDelivery(Guid.NewGuid().ToString("N"), notification.Id, endpoint, notification.Content,
            deadline, notification.Options, notification.Subject, notification.Target, notification.Source,
            notification.OccurredAt), 1, int.MaxValue);
    }

    private async Task<(DeliveryOutcome Outcome, PushAttempt? Attempt, PushDelivery RetryBase, IPushTargetResolver? TargetResolver)> DeliverOneAsync(
        DeliveryWork      item,
        Dictionary<string, IPushTransport?> transports,
        PushProviderCatalog catalog,
        AdviceContext     context,
        CancellationToken ct
    ) {
        var services = context.ServiceProvider;
        var delivery = item.Delivery;
        (DeliveryOutcome, PushAttempt?, PushDelivery, IPushTargetResolver?) NotSent(PushNotSent result) =>
            (new(delivery.Id, delivery.Endpoint, null, null, result), null, delivery, null);

        var provider = delivery.Endpoint.Provider;
        if (catalog.CountTransports(provider) == 0) {
            return NotSent(new(TransportStatus.Rejected, "transport_not_registered"));
        }

        if (delivery.RemainingAt(_time.GetUtcNow()) <= TimeSpan.Zero) {
            return NotSent(new(TransportStatus.Expired, PushConstants.TtlElapsed));
        }

        IPushTargetResolver? targetResolver;
        try {
            targetResolver = PushProviderCatalog.GetResolver(services, delivery.Endpoint.Provider, delivery.Audience);
            ct.ThrowIfCancellationRequested();
            var checkStatus = await CheckTargetAsync(delivery, targetResolver, services, ct);
            ct.ThrowIfCancellationRequested();
            if (checkStatus is { } ineligible) {
                return NotSent(CreatePreflightDenial(ineligible, "target_ineligible"));
            }
        } catch (Exception error) {
            ct.ThrowIfCancellationRequested();
            logger?.LogError("Push target check {DeliveryId} failed with {ErrorType}.", delivery.Id, error.GetType().Name);
            return NotSent(new(TransportStatus.Rejected, PushConstants.TargetCheckFailed));
        }

        var effectiveDelivery = delivery;
        var retryBaseDelivery = delivery;
        try {
            var contentResolver = services.GetKeyedService<IPushContentResolver>(delivery.Content.Contract);
            ct.ThrowIfCancellationRequested();
            if (contentResolver is not null) {
                var resolved = await contentResolver.ResolveAsync(delivery.Content, delivery.Endpoint, ct);
                ct.ThrowIfCancellationRequested();
                if (resolved is null || string.IsNullOrWhiteSpace(resolved.Contract) || string.IsNullOrWhiteSpace(resolved.MediaType)) {
                    return NotSent(new(TransportStatus.Rejected, "content_invalid"));
                }

                var chained = services.GetKeyedService<IPushContentResolver>(resolved.Contract);
                ct.ThrowIfCancellationRequested();
                if (chained is not null) {
                    return NotSent(new(TransportStatus.Rejected, "chained_content_reference"));
                }

                var effectiveExpiry = delivery.ExpiresAt;
                var resolvedDeadline = services.GetKeyedService<IPushContentDeadline>(resolved.Contract)?.GetExpiresAt(resolved);
                ct.ThrowIfCancellationRequested();
                if (resolvedDeadline is { } limit && (effectiveExpiry is null || limit < effectiveExpiry.Value)) {
                    effectiveExpiry = limit;
                }

                effectiveDelivery = delivery with { Content = resolved, ExpiresAt = effectiveExpiry };
                if (effectiveExpiry != delivery.ExpiresAt) {
                    retryBaseDelivery = delivery with { ExpiresAt = effectiveExpiry };
                }
            }
        } catch (Exception error) {
            ct.ThrowIfCancellationRequested();
            logger?.LogError("Push content resolve {DeliveryId} failed with {ErrorType}.", delivery.Id, error.GetType().Name);
            return NotSent(new(TransportStatus.Rejected, "content_unavailable"));
        }

        AdviseResult advice;
        try {
            advice = await Advisor.For<IPushDeliveryAdvisor>().RunAsync(context, effectiveDelivery, ct);
        } catch (Exception error) {
            ct.ThrowIfCancellationRequested();
            logger?.LogError("Push delivery policy {DeliveryId} failed with {ErrorType}.", delivery.Id, error.GetType().Name);
            return NotSent(new(TransportStatus.Rejected, PushConstants.PolicyFailed));
        }
        ct.ThrowIfCancellationRequested();
        switch (advice) {
            case AdviseResult.Block:
                return NotSent(new(TransportStatus.Rejected, PushConstants.PolicyDenied));
            case AdviseResult.Handle:
                return NotSent(new(TransportStatus.Skipped, PushConstants.PolicyHandled));
            case AdviseResult.Continue:
                break;
            default:
                return NotSent(new(TransportStatus.Rejected, PushConstants.PolicyFailed));
        }

        if (!transports.TryGetValue(provider, out var transport)) {
            try {
                transport = services.GetKeyedService<IPushTransport>(provider);
            } catch (Exception error) {
                ct.ThrowIfCancellationRequested();
                logger?.LogError("Push transport activation for {Provider} failed with {ErrorType}.", provider, error.GetType().Name);
                transport = null;
            }
            ct.ThrowIfCancellationRequested();
            transports.Add(provider, transport);
        }
        if (transport is null) return NotSent(new(TransportStatus.Rejected, "transport_unavailable"));
        var startedAt = _time.GetUtcNow();
        if (effectiveDelivery.RemainingAt(startedAt) <= TimeSpan.Zero) {
            return NotSent(new(TransportStatus.Expired, PushConstants.TtlElapsed));
        }
        var attempt = new PushAttempt(effectiveDelivery, item.NextAttempt, startedAt);
        TransportResult result;
        try {
            result = await transport.TrySendAsync(attempt, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (Exception error) {
            logger?.LogError("Push attempt {DeliveryId} failed with {ErrorType}.", delivery.Id, error.GetType().Name);
            result = new(TransportStatus.Unknown, "transport_interrupted");
        }

        return result is PushNotSent notSent
            ? NotSent(notSent)
            : (new(delivery.Id, delivery.Endpoint, attempt.Number, attempt.StartedAt, result), attempt, retryBaseDelivery, targetResolver);
    }

    private IPushDeliveryObserver[] ResolveObservers(IServiceProvider services) {
        var ordered = new List<(IPushDeliveryObserver Observer, int Order)>();
        try {
            foreach (var observer in services.GetServices<IPushDeliveryObserver>()) {
                try {
                    ordered.Add((observer, observer.Order));
                } catch (Exception error) {
                    logger?.LogError("Push outcome observer {Observer} order failed with {ErrorType}.",
                        observer.GetType().Name, error.GetType().Name);
                }
            }
        } catch (Exception error) {
            logger?.LogError("Push outcome observer activation failed with {ErrorType}.", error.GetType().Name);
            return [];
        }

        return ordered.OrderBy(entry => entry.Order).Select(entry => entry.Observer).ToArray();
    }

    private async Task ObserveAsync(DeliveryOutcome outcome, IPushDeliveryObserver[] observers, CancellationToken ct) {
        foreach (var observer in observers) {
            try {
                await observer.ObserveAsync(outcome, ct);
            } catch (Exception error) {
                logger?.LogError("Push outcome observer {Observer} failed for {DeliveryId} with {ErrorType}.",
                    observer.GetType().Name, outcome.DeliveryId, error.GetType().Name);
            }
        }
    }

    private async Task<DeliveryOutcome> TryScheduleRetryAsync(
        DeliveryOutcome      outcome,
        PushAttempt          attempt,
        PushDelivery         retryBaseDelivery,
        int                  previousLimit,
        IPushTargetResolver? targetResolver,
        string?              subject,
        AdviceContext        context,
        CancellationToken    ct
    ) {
        var services = context.ServiceProvider;
        PushRetry? retry;
        try {
            var policy = services.GetKeyedService<IPushRetryPolicy>(retryBaseDelivery.Endpoint.Provider)
                ?? services.GetService<IPushRetryPolicy>();
            ct.ThrowIfCancellationRequested();
            retry = policy?.GetRetry(attempt, outcome.Result);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return outcome with { RetryReason = "retry_rejected" };
        }
        ct.ThrowIfCancellationRequested();
        if (retry is null) {
            return outcome;
        }

        var budget = Math.Min(previousLimit, retry.MaxAttempts);
        if (attempt.Number >= budget) {
            return outcome with { RetryReason = "budget_exhausted" };
        }

        var due = retry.NotBefore;
        if (outcome.Result.RetryAt is { } bound && bound > due) {
            due = bound;
        }
        if (due == DateTimeOffset.MaxValue) {
            return outcome with { RetryReason = "retry_time_unavailable" };
        }
        if (retryBaseDelivery.RemainingAt(due) <= TimeSpan.Zero) {
            return outcome with { RetryReason = "expires_before_retry" };
        }

        try {
            if (await CheckTargetAsync(retryBaseDelivery, targetResolver, services, ct) is not null) {
                ct.ThrowIfCancellationRequested();
                return outcome with { RetryReason = "target_ineligible" };
            }
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return outcome with { RetryReason = "target_ineligible" };
        }

        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow();
        if (due < now) due = now;
        if (retryBaseDelivery.RemainingAt(due) <= TimeSpan.Zero) {
            return outcome with { RetryReason = "expires_before_retry" };
        }

        IScheduler? scheduler;
        JobContext fire;
        try {
            scheduler = services.GetService<IScheduler>();
            ct.ThrowIfCancellationRequested();
            if (scheduler is null) {
                return outcome with { RetryReason = "scheduler_unavailable" };
            }

            var next = new RetryDelivery(retryBaseDelivery, attempt.Number + 1, budget);
            fire = PushDispatchJob.PrepareSubmission(next, due, subject, services);
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            return outcome with { RetryReason = "retry_rejected" };
        }

        ct.ThrowIfCancellationRequested();
        if (retryBaseDelivery.RemainingAt(_time.GetUtcNow()) <= TimeSpan.Zero) {
            return outcome with { RetryReason = "expires_before_retry" };
        }

        try {
            return outcome with { Retry = await PushDispatchJob.SubmitAsync(scheduler, fire, context, ct) };
        } catch (Exception) {
            // The trigger may have committed before its response was lost or canceled.
            return outcome with { RetryReason = "retry_unknown" };
        }
    }

    private static ValueTask<TransportStatus?> CheckTargetAsync(
        PushDelivery delivery, IPushTargetResolver? resolver, IServiceProvider services, CancellationToken ct
    ) => resolver is not null
        ? resolver.CheckAsync(delivery.Endpoint, ct)
        : services.GetRequiredService<ISubscriptionTargets>().CheckAsync(delivery.Endpoint, delivery.Audience, ct);

    private static DateTimeOffset? ResolveProviderDeadline(InitialDelivery initial, string provider) {
        var deadline = initial.ExpiresAt;
        if (!initial.Deadlines.IsDefaultOrEmpty) {
            foreach (var entry in initial.Deadlines) {
                if (string.Equals(entry.Provider, provider, StringComparison.Ordinal)
                 && (deadline is null || entry.ExpiresAt < deadline.Value)) {
                    deadline = entry.ExpiresAt;
                }
            }
        }

        return deadline;
    }

    private static PushNotSent CreatePreflightDenial(TransportStatus status, string reason) {
        return status is TransportStatus.Skipped
                      or TransportStatus.Rejected
                      or TransportStatus.Revoked
                      or TransportStatus.Expired
                      or TransportStatus.TransientFailure
            ? new PushNotSent(status, reason)
            : new PushNotSent(TransportStatus.Rejected, reason);
    }

    internal static PushSummary Summarize(ImmutableArray<DeliveryOutcome> outcomes) {
        if (outcomes.IsDefaultOrEmpty) {
            return PushSummary.Unmatched;
        }

        var anyAccepted = false;
        var allAccepted = true;
        foreach (var outcome in outcomes) {
            if (outcome.Result.Status == TransportStatus.Unknown) {
                return PushSummary.Unknown;
            }

            if (outcome.Result.Status == TransportStatus.Accepted) {
                anyAccepted = true;
            } else {
                allAccepted = false;
            }
        }

        if (allAccepted) {
            return PushSummary.AllAccepted;
        }

        return anyAccepted ? PushSummary.PartialFailure : PushSummary.AllFailed;
    }
}
