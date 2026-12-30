#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Exceptions;
using Schemata.Common;
using Schemata.Common.Json;
using Schemata.Core.Building;
using Schemata.Dispatch;
using Schemata.Flow.Foundation.Commands;
using Schemata.Flow.Foundation.Handlers;
using Schemata.Flow.Skeleton;
using Schemata.Flow.Skeleton.Entities;
using Schemata.Flow.Skeleton.Models;
using Schemata.Flow.Skeleton.Runtime;
using Schemata.Resource.Skeleton.Commands;
using static Schemata.Abstractions.SchemataConstants;
using CompleteProcessCommand = Schemata.Flow.Foundation.Commands.CompleteActivityRequest;
using CorrelateProcessCommand = Schemata.Flow.Foundation.Commands.CorrelateMessageRequest;
using ThrowProcessSignalCommand = Schemata.Flow.Foundation.Commands.ThrowSignalRequest;
using CompleteActivityResourceRequest = Schemata.Flow.Skeleton.Models.CompleteActivityRequest;
using CorrelateMessageResourceRequest = Schemata.Flow.Skeleton.Models.CorrelateMessageRequest;

namespace Schemata.Flow.Foundation;

internal sealed class FlowFailureCodec : IRequestFailureCodec
{
    public RequestFailure? Encode(Exception error) {
        if (error is not FlowTriggerConditionNotMetException refusal) {
            return null;
        }

        var wire = new WireRefusal(FlowConstants.Contracts.TriggerConditionNotMet, refusal.Trigger, refusal.State);
        return new(RequestFailureKinds.Domain, refusal.Code, refusal.Status, JsonSerializer.SerializeToElement(wire, FlowWireJson.Options));
    }

    public Exception? Decode(RequestFailure failure) {
        if (failure.Kind != RequestFailureKinds.Domain || failure.Code != 400 || failure.Status != ErrorCodes.InvalidArgument
         || failure.Details.ValueKind != JsonValueKind.Object
         || !failure.Details.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
         || kind.GetString() != FlowConstants.Contracts.TriggerConditionNotMet) {
            return null;
        }

        try {
            return failure.Details.Deserialize<WireRefusal>(FlowWireJson.Options) is { Trigger: { } trigger } wire
                ? new FlowTriggerConditionNotMetException(trigger, wire.State)
                : null;
        } catch (JsonException) {
            return null;
        }
    }

    private sealed record WireRefusal(string Kind, string? Trigger, string? State);
}

internal static class FlowWireJson
{
    public static readonly JsonSerializerOptions Options = SchemataJson.CreateWireOptions(RequestWireJson.ModifyTypeInfo);

    internal static JsonElement EncodeProcess<TProcess>(SchemataProcess process)
        where TProcess : SchemataProcess, new() {
        ArgumentNullException.ThrowIfNull(process);
        if (process is TProcess concrete) {
            return JsonSerializer.SerializeToElement(concrete, Options);
        }

        return JsonSerializer.SerializeToElement(process, process.GetType(), Options);
    }

    internal static TProcess DecodeProcess<TProcess>(JsonElement body)
        where TProcess : SchemataProcess, new() {
        TProcess? decoded;
        try {
            decoded = body.Deserialize<TProcess>(Options);
        } catch (JsonException ex) {
            throw new InvalidDataException($"Failed to decode Flow process '{typeof(TProcess).Name}'.", ex);
        }

        if (decoded is null) {
            throw new InvalidDataException($"Decoded Flow process '{typeof(TProcess).Name}' cannot be null.");
        }

        return decoded;
    }

    internal static JsonElement EncodeSnapshot<TProcess, TToken, TTransition>(ProcessSnapshot snapshot)
        where TProcess : SchemataProcess, new()
        where TToken : SchemataProcessToken, new()
        where TTransition : SchemataProcessTransition, new() {
        ArgumentNullException.ThrowIfNull(snapshot);
        var process = snapshot.Process is TProcess concreteProcess
            ? JsonSerializer.SerializeToElement(concreteProcess, Options)
            : JsonSerializer.SerializeToElement(snapshot.Process, snapshot.Process.GetType(), Options);

        var tokens = new List<JsonElement>(snapshot.Tokens.Count);
        foreach (var token in snapshot.Tokens) {
            tokens.Add(token is TToken concreteToken
                ? JsonSerializer.SerializeToElement(concreteToken, Options)
                : JsonSerializer.SerializeToElement(token, token.GetType(), Options));
        }

        var transitions = new List<JsonElement>(snapshot.Transitions.Count);
        foreach (var transition in snapshot.Transitions) {
            transitions.Add(transition is TTransition concreteTransition
                ? JsonSerializer.SerializeToElement(concreteTransition, Options)
                : JsonSerializer.SerializeToElement(transition, transition.GetType(), Options));
        }

        var wire = new WireProcessSnapshot(
            process,
            tokens,
            transitions,
            snapshot.CompensationBindings is { Count: > 0 } ? [.. snapshot.CompensationBindings] : []);
        return JsonSerializer.SerializeToElement(wire, Options);
    }

    internal static ProcessSnapshot DecodeSnapshot<TProcess, TToken, TTransition>(JsonElement body)
        where TProcess : SchemataProcess, new()
        where TToken : SchemataProcessToken, new()
        where TTransition : SchemataProcessTransition, new() {
        WireProcessSnapshot? wire;
        try {
            wire = body.Deserialize<WireProcessSnapshot>(Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Flow process snapshot.", ex);
        }

        if (wire is null || wire.Process.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) {
            throw new InvalidDataException("Flow process snapshot requires a process entity.");
        }

        var process = DecodeProcess<TProcess>(wire.Process);
        var tokens  = new List<SchemataProcessToken>(wire.Tokens?.Count ?? 0);
        if (wire.Tokens is not null) {
            foreach (var element in wire.Tokens) {
                TToken? token;
                try {
                    token = element.Deserialize<TToken>(Options);
                } catch (JsonException ex) {
                    throw new InvalidDataException($"Failed to decode Flow token '{typeof(TToken).Name}'.", ex);
                }

                if (token is null) {
                    throw new InvalidDataException("Flow process snapshot contains a null token.");
                }

                tokens.Add(token);
            }
        }

        var transitions = new List<SchemataProcessTransition>(wire.Transitions?.Count ?? 0);
        if (wire.Transitions is not null) {
            foreach (var element in wire.Transitions) {
                TTransition? transition;
                try {
                    transition = element.Deserialize<TTransition>(Options);
                } catch (JsonException ex) {
                    throw new InvalidDataException($"Failed to decode Flow transition '{typeof(TTransition).Name}'.", ex);
                }

                if (transition is null) {
                    throw new InvalidDataException("Flow process snapshot contains a null transition.");
                }

                transitions.Add(transition);
            }
        }

        return new ProcessSnapshot {
            Process              = process,
            Tokens               = tokens,
            Transitions          = transitions,
            CompensationBindings = wire.CompensationBindings ?? [],
        };
    }

    internal static WireFlowPayload EncodePayload(object? payload, bool rawString = true) {
        if (payload is null) return new("absent", null, null, null);

        if (payload is FlowPayload.Typed typed) {
            payload = typed.Value;
            rawString = false;
        }

        if (payload is string text) return new(rawString ? "raw_json" : "literal_string", text, null, null);

        var type = payload.GetType();
        return new("typed", null, type.AssemblyQualifiedName, JsonSerializer.SerializeToElement(payload, type, Options));
    }

    internal static object? DecodePayload(WireFlowPayload? wire, bool rawString = true) => wire switch {
        { Kind: "absent" } => null,
        { Kind: "raw_json", Text: { } text } when rawString => text,
        { Kind: "literal_string", Text: { } text } => rawString ? new FlowPayload.Typed(text) : text,
        { Kind: "typed", TypeIdentity: { Length: > 0 } identity, Data: { } data } => new FlowPayload.JsonPayload(identity, data),
        _ => throw new InvalidDataException("Invalid Flow payload envelope."),
    };

    internal static void EnsureResourceMethodAllowed<TEntity, TRequest, TResponse>(IServiceProvider services, string verb)
        where TEntity : class, ICanonicalName
        where TRequest : IRequest<TResponse> {
        if (services.GetService<ResourceRegistry>() is { } registry
         && registry.TryResolveMethod(typeof(TEntity), typeof(IRequestHandler<TRequest, TResponse>), verb, out _)) {
            return;
        }

        throw new InvalidDataException($"Flow resource method '{verb}' is not registered for '{typeof(TEntity).Name}'.");
    }

    internal sealed record WireProcessSnapshot(
        JsonElement                     Process,
        List<JsonElement>?              Tokens,
        List<JsonElement>?              Transitions,
        List<ProcessCompensationBinding>? CompensationBindings
    );

    internal sealed record WireFlowPayload(string? Kind, string? Text, string? TypeIdentity, JsonElement? Data);

    internal sealed record WireSignalDeliveryResult(
        string?              ProcessCanonicalName,
        SignalDeliveryStatus Status,
        string?              DefinitionName,
        string?              DefinitionVersion,
        [property: JsonConverter(typeof(SignalFailureJsonConverter))] RequestFailure? Failure
    );

    private sealed class SignalFailureJsonConverter : JsonConverter<RequestFailure>
    {
        public override RequestFailure? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            using var item = JsonDocument.ParseValue(ref reader);
            try {
                return item.RootElement.Deserialize<RequestFailure>(options);
            } catch (JsonException) {
                return null;
            }
        }

        public override void Write(Utf8JsonWriter writer, RequestFailure value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, options);
    }
}

internal sealed class ListProcessDefinitionsQueryCodec
    : IRequestCodec<ListProcessDefinitionsQuery, IReadOnlyList<ProcessDefinitionInfo>>
{
    public JsonElement EncodeRequest(ListProcessDefinitionsQuery request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(request, FlowWireJson.Options);
    }

    public ListProcessDefinitionsQuery DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        ListProcessDefinitionsQuery? decoded;
        try {
            decoded = body.Deserialize<ListProcessDefinitionsQuery>(FlowWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode ListProcessDefinitionsQuery.", ex);
        }

        return decoded ?? throw new InvalidDataException("Decoded ListProcessDefinitionsQuery cannot be null.");
    }

    public JsonElement EncodeResponse(IReadOnlyList<ProcessDefinitionInfo> response) {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToElement(response, FlowWireJson.Options);
    }

    public IReadOnlyList<ProcessDefinitionInfo> DecodeResponse(JsonElement body) {
        List<ProcessDefinitionInfo>? decoded;
        try {
            decoded = body.Deserialize<List<ProcessDefinitionInfo>>(FlowWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode ListProcessDefinitionsQuery response.", ex);
        }

        return decoded ?? [];
    }
}

internal sealed class StartProcessMethodRequestCodec<TProcess>(IProcessRegistry registry)
    : IRequestCodec<ResourceMethodRequest<TProcess, StartProcessRequest, SchemataProcess>, SchemataProcess>
    where TProcess : SchemataProcess, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TProcess, StartProcessRequest, SchemataProcess> request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        if (!string.Equals(request.Verb, FlowConstants.Operations.Start, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Flow start contract does not allow verb '{request.Verb}'.");
        }

        var inner = request.Request;
        string       mode;
        string?      sourceKey = null;
        JsonElement? sourceData = null;

        if (inner.Source is not null) {
            var version = inner.Options?.DefinitionVersion ?? "1";
            var registration = registry.GetRegistration(inner.DefinitionName, version)
                ?? throw new InvalidDataException(
                    $"Flow definition '{inner.DefinitionName}' version '{version}' is not registered for source snapshot start.");
            var sourceType = inner.SourceType ?? inner.Source.GetType();
            var candidates = registration.SourceTypes.Values
                                         .Where(d => d.SourceType == sourceType)
                                         .ToList();
            var conventional = FlowSourceDescriptor.DefaultBindingName(sourceType);
            var descriptor = candidates.FirstOrDefault(d => string.Equals(d.BindingName, conventional, StringComparison.Ordinal))
                ?? (candidates.Count == 1 ? candidates[0] : null);
            if (descriptor is null) {
                throw new InvalidDataException(
                    $"Source type '{sourceType.Name}' is not registered for Flow definition '{inner.DefinitionName}'.");
            }

            mode       = "snapshot";
            sourceKey  = descriptor.BindingName;
            sourceData = JsonSerializer.SerializeToElement(inner.Source, descriptor.SourceType, FlowWireJson.Options);
        } else if (!string.IsNullOrEmpty(inner.SourceCanonicalName)) {
            mode = "canonical";
        } else {
            mode = "none";
        }

        var wire = new WireStartEnvelope(
            request.Verb,
            request.Name,
            request.Parent,
            new WireStartRequest(
                inner.DefinitionName,
                mode,
                sourceKey,
                inner.SourceCanonicalName,
                sourceData,
                inner.Options));
        return JsonSerializer.SerializeToElement(wire, FlowWireJson.Options);
    }

    public ResourceMethodRequest<TProcess, StartProcessRequest, SchemataProcess> DecodeRequest(
        JsonElement      body,
        ClaimsPrincipal? principal
    ) {
        WireStartEnvelope? wire;
        try {
            wire = body.Deserialize<WireStartEnvelope>(FlowWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Flow start request.", ex);
        }

        if (wire is null || !string.Equals(wire.Verb, FlowConstants.Operations.Start, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Flow start contract rejected verb '{wire?.Verb}'.");
        }

        var inner = wire.Request
            ?? throw new InvalidDataException("Flow start request requires a payload.");
        if (string.IsNullOrWhiteSpace(inner.DefinitionName)) {
            throw new InvalidDataException("Flow start request requires a definition name.");
        }

        object? source              = null;
        Type?   sourceType          = null;
        var     sourceCanonicalName = inner.SourceCanonicalName;

        switch (inner.Mode) {
            case "none":
                sourceCanonicalName = null;
                break;

            case "canonical":
                if (string.IsNullOrWhiteSpace(sourceCanonicalName)) {
                    throw new InvalidDataException("Flow canonical source start requires a canonical name.");
                }

                break;

            case "snapshot":
                if (string.IsNullOrWhiteSpace(inner.SourceKey) || inner.Source is not { } sourceJson) {
                    throw new InvalidDataException("Flow snapshot source start requires a source key and snapshot body.");
                }

                var version = inner.Options?.DefinitionVersion ?? "1";
                var registration = registry.GetRegistration(inner.DefinitionName, version)
                    ?? throw new InvalidDataException(
                        $"Flow definition '{inner.DefinitionName}' version '{version}' is not registered.");
                if (!registration.SourceTypes.TryGetValue(inner.SourceKey, out var descriptor)) {
                    throw new InvalidDataException(
                        $"Source key '{inner.SourceKey}' is not registered on Flow definition '{inner.DefinitionName}'.");
                }

                try {
                    source = sourceJson.Deserialize(descriptor.SourceType, FlowWireJson.Options);
                } catch (JsonException ex) {
                    throw new InvalidDataException($"Failed to decode Flow source snapshot '{inner.SourceKey}'.", ex);
                }

                if (source is null) {
                    throw new InvalidDataException($"Decoded Flow source snapshot '{inner.SourceKey}' cannot be null.");
                }

                sourceType          = descriptor.SourceType;
                sourceCanonicalName = sourceCanonicalName ?? (source as ICanonicalName)?.CanonicalName;
                break;

            default:
                throw new InvalidDataException($"Unsupported Flow start source mode '{inner.Mode}'.");
        }

        var command = new StartProcessRequest(
            inner.DefinitionName,
            source,
            sourceType,
            sourceCanonicalName,
            inner.Options,
            principal);
        return new ResourceMethodRequest<TProcess, StartProcessRequest, SchemataProcess>(
            FlowConstants.Operations.Start,
            wire.Name,
            command,
            principal,
            wire.Parent) {
            Dispatch = null,
        };
    }

    public JsonElement EncodeResponse(SchemataProcess response) => FlowWireJson.EncodeProcess<TProcess>(response);

    public SchemataProcess DecodeResponse(JsonElement body) => FlowWireJson.DecodeProcess<TProcess>(body);

    private sealed record WireStartRequest(
        string?              DefinitionName,
        string?              Mode,
        string?              SourceKey,
        string?              SourceCanonicalName,
        JsonElement?         Source,
        StartProcessOptions? Options
    );

    private sealed record WireStartEnvelope(
        string?           Verb,
        string?           Name,
        string?           Parent,
        WireStartRequest? Request
    );
}

internal sealed class FlowCommandSnapshotCodec<TEntity, TRequest, TProcess, TToken, TTransition>(
    string               verb,
    Func<TRequest, bool> validate
)
    : IRequestCodec<ResourceMethodRequest<TEntity, TRequest, ProcessSnapshot>, ProcessSnapshot>
    where TEntity : class, ICanonicalName
    where TRequest : class, IRequest<ProcessSnapshot>, IRequestPrincipal
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TEntity, TRequest, ProcessSnapshot> request) =>
        ResourceMethodWireJson.Encode(request, FlowWireJson.Options, ValidateVerb);

    public ResourceMethodRequest<TEntity, TRequest, ProcessSnapshot> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        var decoded = ResourceMethodWireJson.Decode<TEntity, TRequest, ProcessSnapshot>(body, principal, FlowWireJson.Options, ValidateVerb);
        if (!validate(decoded.Request)) {
            throw new InvalidDataException($"Invalid Flow {verb} request.");
        }

        return decoded;
    }

    public JsonElement EncodeResponse(ProcessSnapshot response) =>
        FlowWireJson.EncodeSnapshot<TProcess, TToken, TTransition>(response);

    public ProcessSnapshot DecodeResponse(JsonElement body) =>
        FlowWireJson.DecodeSnapshot<TProcess, TToken, TTransition>(body);

    private void ValidateVerb(string actual) {
        if (!string.Equals(actual, verb, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Flow {verb} contract does not allow verb '{actual}'.");
        }
    }
}

internal sealed class CorrelateMessageMethodRequestCodec<TProcess, TToken, TTransition>
    : IRequestCodec<ResourceMethodRequest<TProcess, CorrelateProcessCommand, ProcessSnapshot>, ProcessSnapshot>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TProcess, CorrelateProcessCommand, ProcessSnapshot> request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        if (!string.Equals(request.Verb, FlowConstants.Operations.Correlate, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Flow correlate contract does not allow verb '{request.Verb}'.");
        }

        var inner = request.Request;
        var payload = FlowWireJson.EncodePayload(inner.Payload);
        var wire = new WireCorrelateEnvelope(
            request.Verb,
            request.Name,
            request.Parent,
            new WireCorrelateRequest(inner.ProcessCanonicalName, inner.MessageName, payload, inner.Token));
        return JsonSerializer.SerializeToElement(wire, FlowWireJson.Options);
    }

    public ResourceMethodRequest<TProcess, CorrelateProcessCommand, ProcessSnapshot> DecodeRequest(
        JsonElement      body,
        ClaimsPrincipal? principal
    ) {
        WireCorrelateEnvelope? wire;
        try {
            wire = body.Deserialize<WireCorrelateEnvelope>(FlowWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Flow correlate request.", ex);
        }

        if (wire is null
         || !string.Equals(wire.Verb, FlowConstants.Operations.Correlate, StringComparison.Ordinal)
         || wire.Request is null
         || string.IsNullOrWhiteSpace(wire.Request.ProcessCanonicalName)
         || string.IsNullOrWhiteSpace(wire.Request.MessageName)) {
            throw new InvalidDataException("Invalid Flow correlate request.");
        }

        var payload = FlowWireJson.DecodePayload(wire.Request.Payload);
        var inner = new CorrelateProcessCommand(
            wire.Request.ProcessCanonicalName,
            wire.Request.MessageName,
            payload,
            wire.Request.Token,
            principal);
        return new ResourceMethodRequest<TProcess, CorrelateProcessCommand, ProcessSnapshot>(
            FlowConstants.Operations.Correlate,
            wire.Name,
            inner,
            principal,
            wire.Parent) {
            Dispatch = null,
        };
    }

    public JsonElement EncodeResponse(ProcessSnapshot response) =>
        FlowWireJson.EncodeSnapshot<TProcess, TToken, TTransition>(response);

    public ProcessSnapshot DecodeResponse(JsonElement body) =>
        FlowWireJson.DecodeSnapshot<TProcess, TToken, TTransition>(body);

    private sealed record WireCorrelateRequest(
        string?                      ProcessCanonicalName,
        string?                      MessageName,
        FlowWireJson.WireFlowPayload? Payload,
        string?                      Token
    );

    private sealed record WireCorrelateEnvelope(string? Verb, string? Name, string? Parent, WireCorrelateRequest? Request);
}

internal sealed class ThrowSignalMethodRequestCodec<TProcess>
    : IRequestCodec<ResourceMethodRequest<TProcess, ThrowProcessSignalCommand, IReadOnlyList<SignalDeliveryResult>>, IReadOnlyList<SignalDeliveryResult>>
    where TProcess : SchemataProcess, new()
{
    public JsonElement EncodeRequest(
        ResourceMethodRequest<TProcess, ThrowProcessSignalCommand, IReadOnlyList<SignalDeliveryResult>> request
    ) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        if (!string.Equals(request.Verb, FlowConstants.Operations.Signal, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Flow signal contract does not allow verb '{request.Verb}'.");
        }

        var inner   = request.Request;
        var payload = FlowWireJson.EncodePayload(inner.Payload);
        var wire = new WireSignalEnvelope(
            request.Verb,
            request.Name,
            request.Parent,
            new WireSignalRequest(inner.SignalName, payload, inner.Token));
        return JsonSerializer.SerializeToElement(wire, FlowWireJson.Options);
    }

    public ResourceMethodRequest<TProcess, ThrowProcessSignalCommand, IReadOnlyList<SignalDeliveryResult>> DecodeRequest(
        JsonElement      body,
        ClaimsPrincipal? principal
    ) {
        WireSignalEnvelope? wire;
        try {
            wire = body.Deserialize<WireSignalEnvelope>(FlowWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Flow signal request.", ex);
        }

        if (wire is null
         || !string.Equals(wire.Verb, FlowConstants.Operations.Signal, StringComparison.Ordinal)
         || wire.Request is null
         || string.IsNullOrWhiteSpace(wire.Request.SignalName)) {
            throw new InvalidDataException("Invalid Flow signal request.");
        }

        var payload = FlowWireJson.DecodePayload(wire.Request.Payload);
        var inner = new ThrowProcessSignalCommand(wire.Request.SignalName, payload, wire.Request.Token, principal);
        return new ResourceMethodRequest<TProcess, ThrowProcessSignalCommand, IReadOnlyList<SignalDeliveryResult>>(
            FlowConstants.Operations.Signal,
            wire.Name,
            inner,
            principal,
            wire.Parent) {
            Dispatch = null,
        };
    }

    public JsonElement EncodeResponse(IReadOnlyList<SignalDeliveryResult> response) {
        ArgumentNullException.ThrowIfNull(response);
        var items = new List<FlowWireJson.WireSignalDeliveryResult>(response.Count);
        foreach (var item in response) {
            RequestFailure? failure = item.Status == SignalDeliveryStatus.Failed
                ? item.Error is SchemataException domain
                    ? PublicRequestFailure.Encode(domain)
                    : new(RequestFailureKinds.Internal, 500, ErrorCodes.Internal, UnitResponseCodec.Encode())
                : null;

            items.Add(new(item.ProcessCanonicalName, item.Status, item.DefinitionName, item.DefinitionVersion, failure));
        }

        return JsonSerializer.SerializeToElement(items, FlowWireJson.Options);
    }

    public IReadOnlyList<SignalDeliveryResult> DecodeResponse(JsonElement body) {
        List<FlowWireJson.WireSignalDeliveryResult>? items;
        try {
            items = body.Deserialize<List<FlowWireJson.WireSignalDeliveryResult>>(FlowWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Flow signal delivery results.", ex);
        }

        if (items is null) {
            return [];
        }

        var results = new List<SignalDeliveryResult>(items.Count);
        foreach (var item in items) {
            if (string.IsNullOrWhiteSpace(item.ProcessCanonicalName)) {
                throw new InvalidDataException("Flow signal delivery result requires ProcessCanonicalName.");
            }

            Exception? error = item.Status == SignalDeliveryStatus.Failed
                ? (item.Failure is { } failure ? PublicRequestFailure.Decode(failure) : null)
                  ?? new SchemataException(500, ErrorCodes.Internal)
                : null;

            results.Add(new(item.ProcessCanonicalName, item.Status, error) {
                DefinitionName = item.DefinitionName,
                DefinitionVersion = item.DefinitionVersion,
            });
        }

        return results;
    }

    private sealed record WireSignalRequest(
        string?                       SignalName,
        FlowWireJson.WireFlowPayload? Payload,
        string?                       Token
    );

    private sealed record WireSignalEnvelope(string? Verb, string? Name, string? Parent, WireSignalRequest? Request);
}

internal sealed class RunEventMethodRequestCodec<TProcess, TToken, TTransition>
    : IRequestCodec<ResourceMethodRequest<TProcess, RunEventRequest, ProcessSnapshot>, ProcessSnapshot>
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TProcess, RunEventRequest, ProcessSnapshot> request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        if (!string.Equals(request.Verb, FlowConstants.Operations.RunEvent, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Flow run-event contract does not allow verb '{request.Verb}'.");
        }

        var inner       = request.Request;
        var wireTrigger = FlowTrigger.Describe(inner.Trigger);
        var payload     = FlowWireJson.EncodePayload(inner.Payload, rawString: false);

        var wire = new WireRunEventEnvelope(
            request.Verb,
            request.Name,
            request.Parent,
            new WireRunEventRequest(inner.ProcessCanonicalName, inner.Token, wireTrigger, payload));
        return JsonSerializer.SerializeToElement(wire, FlowWireJson.Options);
    }

    public ResourceMethodRequest<TProcess, RunEventRequest, ProcessSnapshot> DecodeRequest(
        JsonElement      body,
        ClaimsPrincipal? principal
    ) {
        WireRunEventEnvelope? wire;
        try {
            wire = body.Deserialize<WireRunEventEnvelope>(FlowWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Flow run-event request.", ex);
        }

        if (wire is null
         || !string.Equals(wire.Verb, FlowConstants.Operations.RunEvent, StringComparison.Ordinal)
         || wire.Request is null
         || string.IsNullOrWhiteSpace(wire.Request.ProcessCanonicalName)) {
            throw new InvalidDataException("Invalid Flow run-event request.");
        }

        var trigger = wire.Request.Trigger ?? throw new InvalidDataException("Flow run-event requires a trigger.");
        var payload = FlowWireJson.DecodePayload(wire.Request.Payload, rawString: false);

        var inner = new RunEventRequest(wire.Request.ProcessCanonicalName, wire.Request.Token, trigger, payload) {
            Principal = principal,
        };
        return new ResourceMethodRequest<TProcess, RunEventRequest, ProcessSnapshot>(
            FlowConstants.Operations.RunEvent,
            wire.Name,
            inner,
            principal,
            wire.Parent) {
            Dispatch = null,
        };
    }

    public JsonElement EncodeResponse(ProcessSnapshot response) =>
        FlowWireJson.EncodeSnapshot<TProcess, TToken, TTransition>(response);

    public ProcessSnapshot DecodeResponse(JsonElement body) =>
        FlowWireJson.DecodeSnapshot<TProcess, TToken, TTransition>(body);

    private sealed record WireRunEventRequest(
        string?                       ProcessCanonicalName,
        string?                       Token,
        FlowTrigger?                  Trigger,
        FlowWireJson.WireFlowPayload?  Payload
    );

    private sealed record WireRunEventEnvelope(string? Verb, string? Name, string? Parent, WireRunEventRequest? Request);
}

/// <summary>
///     Closed codecs for Flow's HTTP/gRPC Resource transport envelopes returning
///     <see cref="SchemataProcess" /> or <see cref="ProcessSnapshot" />, preserving concrete entity
///     types and avoiding direct serialization of <see cref="ProcessSnapshot" />'s delegating
///     <see cref="ICanonicalName" /> properties.
/// </summary>
internal sealed class FlowResourceStartCodec<TProcess>(IServiceProvider services)
    : IRequestCodec<ResourceMethodRequest<TProcess, StartProcessInstanceRequest, SchemataProcess>, SchemataProcess>
    where TProcess : SchemataProcess, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TProcess, StartProcessInstanceRequest, SchemataProcess> request) =>
        ResourceMethodWireJson.Encode(request, FlowWireJson.Options, ValidateVerb);

    public ResourceMethodRequest<TProcess, StartProcessInstanceRequest, SchemataProcess> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) =>
        ResourceMethodWireJson.Decode<TProcess, StartProcessInstanceRequest, SchemataProcess>(body, principal, FlowWireJson.Options, ValidateVerb);

    public JsonElement EncodeResponse(SchemataProcess response) => FlowWireJson.EncodeProcess<TProcess>(response);

    public SchemataProcess DecodeResponse(JsonElement body) => FlowWireJson.DecodeProcess<TProcess>(body);

    private void ValidateVerb(string verb) =>
        FlowWireJson.EnsureResourceMethodAllowed<TProcess, StartProcessInstanceRequest, SchemataProcess>(services, verb);
}

internal sealed class FlowResourceSnapshotCodec<TEntity, TRequest, TProcess, TToken, TTransition>(IServiceProvider services)
    : IRequestCodec<ResourceMethodRequest<TEntity, TRequest, ProcessSnapshot>, ProcessSnapshot>
    where TEntity : class, ICanonicalName
    where TRequest : class, IRequest<ProcessSnapshot>, IRequestPrincipal
    where TProcess : SchemataProcess, new()
    where TToken : SchemataProcessToken, new()
    where TTransition : SchemataProcessTransition, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TEntity, TRequest, ProcessSnapshot> request) =>
        ResourceMethodWireJson.Encode(request, FlowWireJson.Options, ValidateVerb);

    public ResourceMethodRequest<TEntity, TRequest, ProcessSnapshot> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) =>
        ResourceMethodWireJson.Decode<TEntity, TRequest, ProcessSnapshot>(body, principal, FlowWireJson.Options, ValidateVerb);

    public JsonElement EncodeResponse(ProcessSnapshot response) =>
        FlowWireJson.EncodeSnapshot<TProcess, TToken, TTransition>(response);

    public ProcessSnapshot DecodeResponse(JsonElement body) =>
        FlowWireJson.DecodeSnapshot<TProcess, TToken, TTransition>(body);

    private void ValidateVerb(string verb) =>
        FlowWireJson.EnsureResourceMethodAllowed<TEntity, TRequest, ProcessSnapshot>(services, verb);
}
