#nullable enable

using System;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Schemata.Abstractions;
using Schemata.Common;
using Schemata.Dispatch;
using Schemata.Scheduling.Foundation.Commands;
using Schemata.Scheduling.Skeleton.Commands;
using Schemata.Scheduling.Skeleton.Entities;

namespace Schemata.Scheduling.Foundation;

internal static class SchedulingWireJson
{
    public static readonly JsonSerializerOptions Options = SchemataJson.CreateWireOptions(RequestWireJson.ModifyTypeInfo);
}

internal sealed class TriggerJobRequestCodec<TExecution>
    : IRequestCodec<TriggerJobRequest<TExecution>, TExecution>
    where TExecution : SchemataJobExecution, new()
{
    public JsonElement EncodeRequest(TriggerJobRequest<TExecution> request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Input);
        if (string.IsNullOrWhiteSpace(request.JobKey)) {
            throw new InvalidDataException("TriggerJobRequest requires a non-empty job key.");
        }

        return JsonSerializer.SerializeToElement(request, SchedulingWireJson.Options);
    }

    public TriggerJobRequest<TExecution> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        TriggerJobRequest<TExecution>? decoded;
        try {
            decoded = body.Deserialize<TriggerJobRequest<TExecution>>(SchedulingWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode TriggerJobRequest.", ex);
        }

        if (decoded is null || decoded.Input is null || string.IsNullOrWhiteSpace(decoded.JobKey)) {
            throw new InvalidDataException("TriggerJobRequest requires a non-empty job key and input.");
        }

        return decoded;
    }

    public JsonElement EncodeResponse(TExecution response) {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToElement(response, SchedulingWireJson.Options);
    }

    public TExecution DecodeResponse(JsonElement body) {
        TExecution? decoded;
        try {
            decoded = body.Deserialize<TExecution>(SchedulingWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException($"Failed to decode Scheduling execution '{typeof(TExecution).Name}'.", ex);
        }

        return decoded ?? throw new InvalidDataException($"Decoded Scheduling execution '{typeof(TExecution).Name}' cannot be null.");
    }
}

internal sealed class ScheduleJobRequestCodec<TJob>
    : IRequestCodec<ScheduleJobRequest<TJob>, TJob>
    where TJob : SchemataJob, new()
{
    public JsonElement EncodeRequest(ScheduleJobRequest<TJob> request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Job);
        return JsonSerializer.SerializeToElement(request, SchedulingWireJson.Options);
    }

    public ScheduleJobRequest<TJob> DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        ScheduleJobRequest<TJob>? decoded;
        try {
            decoded = body.Deserialize<ScheduleJobRequest<TJob>>(SchedulingWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode ScheduleJobRequest.", ex);
        }

        if (decoded is null || decoded.Job is null) {
            throw new InvalidDataException("ScheduleJobRequest requires a non-null job.");
        }

        return decoded;
    }

    public JsonElement EncodeResponse(TJob response) {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToElement(response, SchedulingWireJson.Options);
    }

    public TJob DecodeResponse(JsonElement body) {
        TJob? decoded;
        try {
            decoded = body.Deserialize<TJob>(SchedulingWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException($"Failed to decode Scheduling job '{typeof(TJob).Name}'.", ex);
        }

        return decoded ?? throw new InvalidDataException($"Decoded Scheduling job '{typeof(TJob).Name}' cannot be null.");
    }
}

internal sealed class UnscheduleJobRequestCodec : IRequestCodec<UnscheduleJobRequest, Unit>
{
    public JsonElement EncodeRequest(UnscheduleJobRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(request, SchedulingWireJson.Options);
    }

    public UnscheduleJobRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        UnscheduleJobRequest? decoded;
        try {
            decoded = body.Deserialize<UnscheduleJobRequest>(SchedulingWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode UnscheduleJobRequest.", ex);
        }

        if (decoded is null || string.IsNullOrWhiteSpace(decoded.JobCanonicalName)) {
            throw new InvalidDataException("UnscheduleJobRequest requires a non-empty JobCanonicalName.");
        }

        return decoded;
    }

    public JsonElement EncodeResponse(Unit response) => UnitResponseCodec.Encode();

    public Unit DecodeResponse(JsonElement body) => UnitResponseCodec.Decode(body);
}
