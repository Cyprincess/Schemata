#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Schemata.Abstractions;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Common.Json;
using Schemata.Dispatch;
using Schemata.Push.Foundation.Commands;
using Schemata.Push.Foundation.Handlers;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Commands;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation;

internal static class PushWireJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    public static readonly JsonElement NullValue   = ParseStatic("null");

    private static JsonSerializerOptions CreateOptions() {
        var options = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            DictionaryKeyPolicy         = null,
        };
        SchemataJson.ConfigureDefaults(options);
        options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
        options.TypeInfoResolver = PolymorphicTypeResolver.Instance
            .WithAddedModifier(RequestWireJson.ModifyTypeInfo)
            .WithAddedModifier(RawJsonConverter.UseStringProperty);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    internal static PushSubscriptionPage<T> DecodePage<T>(JsonElement body) where T : class {
        try {
            var page = body.Deserialize<PushSubscriptionPage<T>>(Options);
            if (page?.Subscriptions is not { } rows || rows.Any(static row => row is null)) {
                throw new InvalidDataException("Invalid subscription page.");
            }

            return page;
        } catch (JsonException ex) {
            throw new InvalidDataException("Invalid subscription page.", ex);
        }
    }

    internal static JsonElement EncodePushResult(PushResult result) {
        ArgumentNullException.ThrowIfNull(result);
        return result switch {
            PushExecuted executed => JsonSerializer.SerializeToElement(
                new WirePushResult(
                    "executed",
                    executed.NotificationId,
                    executed.Requested,
                    EncodeReport(executed.Report),
                    executed.FallbackReason,
                    null),
                Options),
            PushAccepted accepted => JsonSerializer.SerializeToElement(
                new WirePushResult(
                    "accepted",
                    accepted.NotificationId,
                    accepted.Requested,
                    null,
                    null,
                    accepted.Operation),
                Options),
            _ => throw new InvalidDataException($"Unsupported PushResult subtype '{result.GetType().Name}'."),
        };
    }

    internal static PushResult DecodePushResult(JsonElement body) {
        WirePushResult? wire;
        try {
            wire = body.Deserialize<WirePushResult>(Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode PushResult.", ex);
        }

        if (wire is null || string.IsNullOrWhiteSpace(wire.NotificationId)) {
            throw new InvalidDataException("PushResult requires a notification identifier.");
        }

        return wire.Kind switch {
            "executed" when wire.Report is { } report => new PushExecuted(
                wire.NotificationId,
                wire.Requested,
                DecodeReport(report),
                wire.FallbackReason),
            "accepted" when wire.Operation is { } operation => new PushAccepted(
                wire.NotificationId,
                wire.Requested,
                operation),
            _ => throw new InvalidDataException($"Invalid PushResult kind '{wire.Kind}'."),
        };
    }

    private static WirePushReport EncodeReport(PushReport report) {
        var outcomes = new List<WireDeliveryOutcome>(report.Outcomes.Length);
        foreach (var outcome in report.Outcomes) {
            outcomes.Add(new WireDeliveryOutcome(
                outcome.DeliveryId,
                outcome.Endpoint,
                outcome.Attempt,
                outcome.StartedAt,
                new WireTransportResult(
                    outcome.Result.Status,
                    outcome.Result.Reason,
                    outcome.Result.Receipt,
                    outcome.Result.RetryAt,
                    outcome.Result is PushNotSent),
                outcome.Retry,
                outcome.RetryReason));
        }

        return new WirePushReport(report.NotificationId, report.Summary, outcomes);
    }

    private static PushReport DecodeReport(WirePushReport wire) {
        var builder = ImmutableArray.CreateBuilder<DeliveryOutcome>(wire.Outcomes?.Count ?? 0);
        if (wire.Outcomes is not null) {
            foreach (var item in wire.Outcomes) {
                if (item.Endpoint is null || item.Result is null || string.IsNullOrWhiteSpace(item.DeliveryId)) {
                    throw new InvalidDataException("DeliveryOutcome is incomplete.");
                }

                TransportResult transportResult = item.Result.NotSent
                    ? new PushNotSent(item.Result.Status, item.Result.Reason ?? string.Empty, item.Result.RetryAt)
                    : new TransportResult(item.Result.Status, item.Result.Reason, item.Result.Receipt, item.Result.RetryAt);

                builder.Add(new DeliveryOutcome(
                    item.DeliveryId,
                    item.Endpoint,
                    item.Attempt,
                    item.StartedAt,
                    transportResult,
                    item.Retry,
                    item.RetryReason));
            }
        }

        return new PushReport(wire.NotificationId ?? string.Empty, wire.Summary, builder.ToImmutable());
    }

    private static JsonElement ParseStatic(string json) {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private sealed record WireTransportResult(
        TransportStatus Status,
        string?         Reason,
        string?         Receipt,
        DateTimeOffset? RetryAt,
        bool            NotSent
    );

    private sealed record WireDeliveryOutcome(
        string?              DeliveryId,
        PushEndpoint?        Endpoint,
        int?                 Attempt,
        DateTimeOffset?      StartedAt,
        WireTransportResult? Result,
        Operation?           Retry,
        string?              RetryReason
    );

    private sealed record WirePushReport(
        string?                    NotificationId,
        PushSummary                Summary,
        List<WireDeliveryOutcome>? Outcomes
    );

    private sealed record WirePushResult(
        string?         Kind,
        string?         NotificationId,
        PushMode        Requested,
        WirePushReport? Report,
        string?         FallbackReason,
        Operation?      Operation
    );
}

internal sealed class SendPushRequestCodec : IRequestCodec<SendPushRequest, PushResult>
{
    public JsonElement EncodeRequest(SendPushRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        var wire = new WireSend(request.Notification, request.Mode, request.SubmittedAt, request.At);
        return JsonSerializer.SerializeToElement(wire, PushWireJson.Options);
    }

    public SendPushRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        WireSend? wire;
        try {
            wire = body.Deserialize<WireSend>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode SendPushRequest.", ex);
        }

        return wire is not null
            ? new(wire.Notification, wire.Mode, wire.SubmittedAt, wire.At)
            : throw new InvalidDataException("Decoded SendPushRequest cannot be null.");
    }

    public JsonElement EncodeResponse(PushResult response) => PushWireJson.EncodePushResult(response);

    public PushResult DecodeResponse(JsonElement body) => PushWireJson.DecodePushResult(body);

    private sealed record WireSend(PushNotification Notification, PushMode Mode, DateTimeOffset SubmittedAt, DateTimeOffset? At);
}

internal sealed class SendPushControlRequestCodec : IRequestCodec<SendPushControlRequest, PushResult>
{
    public JsonElement EncodeRequest(SendPushControlRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        var wire = new WireSendPushControl(request.Request, request.SubmittedAt);
        return JsonSerializer.SerializeToElement(wire, PushWireJson.Options);
    }

    public SendPushControlRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        WireSendPushControl? wire;
        try {
            wire = body.Deserialize<WireSendPushControl>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode SendPushControlRequest.", ex);
        }

        if (wire is null) {
            throw new InvalidDataException("Decoded SendPushControlRequest cannot be null.");
        }

        return new SendPushControlRequest(
            principal,
            wire.Request ?? throw new InvalidDataException("SendPushControlRequest requires a wire request."),
            wire.SubmittedAt);
    }

    public JsonElement EncodeResponse(PushResult response) => PushWireJson.EncodePushResult(response);

    public PushResult DecodeResponse(JsonElement body) => PushWireJson.DecodePushResult(body);

    private sealed record WireSendPushControl(SendPushWireRequest? Request, DateTimeOffset SubmittedAt);
}

internal sealed class CreatePushControlRequestCodec(PushBindingProtection protection) : IRequestCodec<CreatePushControlRequest, PushSubscriptionInfo?>
{
    public JsonElement EncodeRequest(CreatePushControlRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        var wire = request.Registration is { } registration
            ? new WireCreateControl(request.Provider, request.ProviderKey, null,
                protection.ProtectRequest(PushConstants.Contracts.CreateControl, new ManagedEnrollment(registration, request.Metadata),
                    request.Provider ?? string.Empty, request.ProviderKey ?? string.Empty))
            : new WireCreateControl(request.Provider, request.ProviderKey, request.Metadata, null);
        return JsonSerializer.SerializeToElement(wire, PushWireJson.Options);
    }

    public CreatePushControlRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        WireCreateControl? wire;
        try {
            wire = body.Deserialize<WireCreateControl>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode CreatePushControlRequest.", ex);
        }

        if (wire is null) {
            throw new InvalidDataException("Decoded CreatePushControlRequest cannot be null.");
        }

        var managed = wire.Managed is { } payload
            ? protection.ReadRequest<ManagedEnrollment>(PushConstants.Contracts.CreateControl, payload,
                wire.Provider ?? string.Empty, wire.ProviderKey ?? string.Empty)
            : null;
        return new CreatePushControlRequest(principal, wire.Provider, wire.ProviderKey,
            managed is null ? wire.Metadata : managed.Metadata, managed?.Registration);
    }

    public JsonElement EncodeResponse(PushSubscriptionInfo? response) =>
        response is null ? PushWireJson.NullValue : JsonSerializer.SerializeToElement(response, PushWireJson.Options);

    public PushSubscriptionInfo? DecodeResponse(JsonElement body) {
        if (body.ValueKind == JsonValueKind.Null) {
            return null;
        }

        try {
            return body.Deserialize<PushSubscriptionInfo>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode PushSubscriptionInfo.", ex);
        }
    }

    private sealed record WireCreateControl(string? Provider, string? ProviderKey, Dictionary<string, string?>? Metadata, string? Managed);
}

internal sealed class ListPushControlRequestCodec : IRequestCodec<ListPushControlRequest, PushSubscriptionPage<PushSubscriptionInfo>>
{
    public JsonElement EncodeRequest(ListPushControlRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(new WireListControl(request.Provider, request.PageSize, request.PageToken), PushWireJson.Options);
    }

    public ListPushControlRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        WireListControl? wire;
        try {
            wire = body.Deserialize<WireListControl>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode ListPushControlRequest.", ex);
        }

        if (wire is null) {
            throw new InvalidDataException("Decoded ListPushControlRequest cannot be null.");
        }

        return new ListPushControlRequest(principal, wire.Provider, wire.PageSize, wire.PageToken);
    }

    public JsonElement EncodeResponse(PushSubscriptionPage<PushSubscriptionInfo> response) =>
        JsonSerializer.SerializeToElement(response, PushWireJson.Options);

    public PushSubscriptionPage<PushSubscriptionInfo> DecodeResponse(JsonElement body) =>
        PushWireJson.DecodePage<PushSubscriptionInfo>(body);

    private sealed record WireListControl(string? Provider, int PageSize, string? PageToken);
}

internal sealed class DeletePushControlRequestCodec : IRequestCodec<DeletePushControlRequest, Unit>
{
    public JsonElement EncodeRequest(DeletePushControlRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(new DeletePushSubscriptionRequest(request.Subscription, request.BindingVersion, request.Timestamp),
            PushWireJson.Options);
    }

    public DeletePushControlRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        DeletePushSubscriptionRequest? wire;
        try {
            wire = body.Deserialize<DeletePushSubscriptionRequest>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode DeletePushControlRequest.", ex);
        }

        if (wire is null) {
            throw new InvalidDataException("Decoded DeletePushControlRequest cannot be null.");
        }

        return new DeletePushControlRequest(principal, wire.Subscription, wire.BindingVersion, wire.Timestamp);
    }

    public JsonElement EncodeResponse(Unit response) => UnitResponseCodec.Encode();

    public Unit DecodeResponse(JsonElement body) => UnitResponseCodec.Decode(body);

}

internal sealed class ChangePushSubscriptionControlRequestCodec(PushBindingProtection protection)
    : IRequestCodec<ChangePushSubscriptionControlRequest, PushSubscriptionInfo>
{
    public JsonElement EncodeRequest(ChangePushSubscriptionControlRequest request) {
        var payload = protection.ProtectRequest(PushConstants.Contracts.ChangeSubscriptionControl, request.Input, request.Change.ToString());
        return JsonSerializer.SerializeToElement(new WireChange(request.Change, payload), PushWireJson.Options);
    }

    public ChangePushSubscriptionControlRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireChange>(PushWireJson.Options) ?? throw new InvalidDataException("Missing subscription change.");
        var input = protection.ReadRequest<PushSubscriptionChangeInput>(PushConstants.Contracts.ChangeSubscriptionControl,
            wire.Payload, wire.Change.ToString()) ?? throw new InvalidDataException("Missing protected subscription change.");
        return new(wire.Change, input) { Principal = principal };
    }

    public JsonElement EncodeResponse(PushSubscriptionInfo response) =>
        JsonSerializer.SerializeToElement(response, PushWireJson.Options);

    public PushSubscriptionInfo DecodeResponse(JsonElement body) =>
        body.Deserialize<PushSubscriptionInfo>(PushWireJson.Options) ?? throw new InvalidDataException("Missing changed subscription.");

    private sealed record WireChange(SubscriptionChange Change, string Payload);
}

internal sealed class ChangePushMembershipRequestCodec : IRequestCodec<ChangePushMembershipRequest, PushSubscriptionInfo>
{
    public JsonElement EncodeRequest(ChangePushMembershipRequest request) =>
        JsonSerializer.SerializeToElement(request, PushWireJson.Options);

    public ChangePushMembershipRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var request = body.Deserialize<ChangePushMembershipRequest>(PushWireJson.Options)
            ?? throw new InvalidDataException("Missing membership change.");
        request.Principal = principal;
        return request;
    }

    public JsonElement EncodeResponse(PushSubscriptionInfo response) =>
        JsonSerializer.SerializeToElement(response, PushWireJson.Options);

    public PushSubscriptionInfo DecodeResponse(JsonElement body) =>
        body.Deserialize<PushSubscriptionInfo>(PushWireJson.Options) ?? throw new InvalidDataException("Missing changed subscription.");
}

internal sealed class AddPushSubscriptionRequestCodec<TPushSubscription>(PushBindingProtection protection)
    : IRequestCodec<AddPushSubscriptionRequest, SchemataPushSubscription?>
    where TPushSubscription : SchemataPushSubscription, new()
{
    public JsonElement EncodeRequest(AddPushSubscriptionRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        var wire = request.Registration is { } registration
            ? new WireAddSubscription(request.Owner, request.Provider, request.ProviderKey, null,
                protection.ProtectRequest(PushConstants.Contracts.AddSubscription, new ManagedEnrollment(registration, request.Metadata),
                    request.Owner, request.Provider, request.ProviderKey))
            : new WireAddSubscription(request.Owner, request.Provider, request.ProviderKey, request.Metadata, null);
        return JsonSerializer.SerializeToElement(wire, PushWireJson.Options);
    }

    public AddPushSubscriptionRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        WireAddSubscription? wire;
        try {
            wire = body.Deserialize<WireAddSubscription>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode AddPushSubscriptionRequest.", ex);
        }

        if (wire is null) {
            throw new InvalidDataException("Decoded AddPushSubscriptionRequest cannot be null.");
        }

        var owner = wire.Owner ?? string.Empty;
        var provider = wire.Provider ?? string.Empty;
        var key = wire.ProviderKey ?? string.Empty;
        var managed = wire.Managed is { } payload
            ? protection.ReadRequest<ManagedEnrollment>(PushConstants.Contracts.AddSubscription, payload, owner, provider, key)
            : null;
        return new AddPushSubscriptionRequest(owner, provider, key, managed is null ? wire.Metadata : managed.Metadata, managed?.Registration) {
            Principal = principal,
        };
    }

    public JsonElement EncodeResponse(SchemataPushSubscription? response) {
        if (response is null) {
            return PushWireJson.NullValue;
        }

        if (response is TPushSubscription concrete) {
            return JsonSerializer.SerializeToElement(concrete, PushWireJson.Options);
        }

        return JsonSerializer.SerializeToElement(response, response.GetType(), PushWireJson.Options);
    }

    public SchemataPushSubscription? DecodeResponse(JsonElement body) {
        if (body.ValueKind == JsonValueKind.Null) {
            return null;
        }

        try {
            return body.Deserialize<TPushSubscription>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException(
                $"Failed to decode Push subscription '{typeof(TPushSubscription).Name}'.", ex);
        }
    }

    private sealed record WireAddSubscription(
        string?                      Owner,
        string?                      Provider,
        string?                      ProviderKey,
        Dictionary<string, string?>? Metadata,
        string?                      Managed
    );
}

internal sealed record ManagedEnrollment(PushSubscriptionRegistration Registration, Dictionary<string, string?>? Metadata);

internal sealed class ChangePushSubscriptionRequestCodec(PushBindingProtection protection)
    : IRequestCodec<ChangePushSubscriptionRequest, PushSubscriptionInfo>
{
    public JsonElement EncodeRequest(ChangePushSubscriptionRequest request) {
        var payload = protection.ProtectRequest(PushConstants.Contracts.ChangeSubscription, request.Change,
            request.Owner, request.Reference, request.BindingVersion.ToString("N"), request.Timestamp.ToString("N"));
        return JsonSerializer.SerializeToElement(
            new WireChange(request.Owner, request.Reference, request.BindingVersion, request.Timestamp, payload), PushWireJson.Options);
    }

    public ChangePushSubscriptionRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var wire = body.Deserialize<WireChange>(PushWireJson.Options) ?? throw new InvalidDataException("Missing subscription change.");
        var change = protection.ReadRequest<PushBindingChange>(PushConstants.Contracts.ChangeSubscription, wire.Payload,
            wire.Owner, wire.Reference, wire.BindingVersion.ToString("N"), wire.Timestamp.ToString("N"))
            ?? throw new InvalidDataException("Missing protected subscription change.");
        return new(wire.Owner, wire.Reference, wire.BindingVersion, wire.Timestamp, change) { Principal = principal };
    }

    public JsonElement EncodeResponse(PushSubscriptionInfo response) => JsonSerializer.SerializeToElement(response, PushWireJson.Options);

    public PushSubscriptionInfo DecodeResponse(JsonElement body) =>
        body.Deserialize<PushSubscriptionInfo>(PushWireJson.Options) ?? throw new InvalidDataException("Missing changed subscription.");

    private sealed record WireChange(string Owner, string Reference, Guid BindingVersion, Guid Timestamp, string Payload);
}

internal sealed class GetPushSubscriptionsQueryCodec<TPushSubscription>
    : IRequestCodec<GetPushSubscriptionsQuery, PushSubscriptionPage<SchemataPushSubscription>>
    where TPushSubscription : SchemataPushSubscription, new()
{
    public JsonElement EncodeRequest(GetPushSubscriptionsQuery request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(request, PushWireJson.Options);
    }

    public GetPushSubscriptionsQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        GetPushSubscriptionsQuery? decoded;
        try {
            decoded = body.Deserialize<GetPushSubscriptionsQuery>(PushWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode GetPushSubscriptionsQuery.", ex);
        }

        return decoded ?? throw new InvalidDataException("Decoded GetPushSubscriptionsQuery cannot be null.");
    }

    public JsonElement EncodeResponse(PushSubscriptionPage<SchemataPushSubscription> response) {
        var rows = response.Subscriptions as IEnumerable<TPushSubscription> ?? response.Subscriptions.Cast<TPushSubscription>();
        return JsonSerializer.SerializeToElement(new { Subscriptions = rows, response.NextPageToken }, PushWireJson.Options);
    }

    public PushSubscriptionPage<SchemataPushSubscription> DecodeResponse(JsonElement body) {
        var page = PushWireJson.DecodePage<TPushSubscription>(body);
        return new(page.Subscriptions, page.NextPageToken);
    }
}
