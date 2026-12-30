#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Resource;
using Schemata.Common;
using Schemata.Common.Json;
using Schemata.Core.Building;
using Schemata.Core.Json;
using Schemata.Dispatch;
using Schemata.Insight.Foundation;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;
using Schemata.Report.Foundation.Commands;
using Schemata.Report.Skeleton;
using Schemata.Report.Skeleton.Entities;
using Schemata.Report.Skeleton.Models;
using Schemata.Resource.Skeleton.Commands;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Report.Foundation;

internal static class ReportWireJson
{
    public static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions() {
        var options = new JsonSerializerOptions(SchemataJson.CreateWireOptions(
            RequestWireJson.ModifyTypeInfo,
            RawJsonConverter.UseStringProperty));
        options.Converters.Add(JsonStringNumberConverter.Instance);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}

internal sealed class ReportContractContributor<TReport>(ResourceRegistry? registry = null) : IRequestContractContributor
    where TReport : SchemataReport, new()
{
    public IEnumerable<RequestContract> GetContracts(IServiceProviderIsService installed) {
        if (registry?.HasMethod(typeof(TReport), typeof(IRequestHandler<GenerateReportRequest, Operation>)) == true) {
            yield break;
        }

        yield return new RequestContract<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>(
            ReportConstants.Contracts.Generate);
    }
}

/// <summary>
///     Closed codec for <c>resource.v1.reports.method.run</c>. Projects only the business
///     <see cref="ReportRequest" />, validates the <c>run</c> verb, binds verified identity to both
///     envelope layers, leaves worker execution identity and cancellation callbacks unset, and
///     round-trips inline rows through <see cref="InsightValueModel" />.
/// </summary>
internal sealed class RunReportMethodRequestCodec<TReport>
    : IRequestCodec<ResourceMethodRequest<TReport, RunReportRequest, ReportResult>, ReportResult>
    where TReport : SchemataReport, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TReport, RunReportRequest, ReportResult> request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        ArgumentNullException.ThrowIfNull(request.Request.Request);
        if (!string.Equals(request.Verb, Verbs.Run, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Report run contract does not allow verb '{request.Verb}'.");
        }

        var wire = new WireRunMethodRequest(request.Verb, request.Name, request.Parent, request.Request.Request);
        return JsonSerializer.SerializeToElement(wire, ReportWireJson.Options);
    }

    public ResourceMethodRequest<TReport, RunReportRequest, ReportResult> DecodeRequest(
        JsonElement      body,
        ClaimsPrincipal? principal
    ) {
        WireRunMethodRequest? wire;
        try {
            wire = body.Deserialize<WireRunMethodRequest>(ReportWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Report run request.", ex);
        }

        if (wire is null || !string.Equals(wire.Verb, Verbs.Run, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Report run contract rejected verb '{wire?.Verb}'.");
        }

        if (wire.Request is null) {
            throw new InvalidDataException("Report run request requires a non-null business request.");
        }

        if (wire.Request.Query is { } query) {
            query.Principal = principal;
        }

        var inner = new RunReportRequest(wire.Request, principal);
        return new ResourceMethodRequest<TReport, RunReportRequest, ReportResult>(
            Verbs.Run,
            wire.Name,
            inner,
            principal,
            wire.Parent) {
            Dispatch = null,
        };
    }

    public JsonElement EncodeResponse(ReportResult response) {
        ArgumentNullException.ThrowIfNull(response);
        var encoded = InsightValueModel.EncodeResponse(response.Response ?? new QueryInsightResponse());
        var wire    = new WireReportResult(encoded, response.Snapshot);
        return JsonSerializer.SerializeToElement(wire, ReportWireJson.Options);
    }

    public ReportResult DecodeResponse(JsonElement body) {
        if (body.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Expected a JSON object for Report result.");
        }

        var response = body.TryGetProperty("response", out var responseElement)
                    && responseElement.ValueKind != JsonValueKind.Null
            ? InsightWireJson.DecodeResponse(responseElement)
            : new QueryInsightResponse();

        string? snapshot = null;
        if (body.TryGetProperty("snapshot", out var snapshotElement) && snapshotElement.ValueKind != JsonValueKind.Null) {
            snapshot = snapshotElement.GetString();
        }

        return new ReportResult {
            Response = response,
            Snapshot = snapshot,
        };
    }

    private sealed record WireRunMethodRequest(
        string?        Verb,
        string?        Name,
        string?        Parent,
        ReportRequest? Request
    );

    private sealed record WireReportResult(
        QueryInsightResponse Response,
        string?              Snapshot
    );
}

/// <summary>The standalone Report Generate codec for hosts without a Resource mount.</summary>
internal sealed class GenerateReportMethodRequestCodec<TReport>
    : IRequestCodec<ResourceMethodRequest<TReport, GenerateReportRequest, Operation>, Operation>
    where TReport : SchemataReport, new()
{
    public JsonElement EncodeRequest(ResourceMethodRequest<TReport, GenerateReportRequest, Operation> request) {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Request);
        if (!string.Equals(request.Verb, Verbs.Generate, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Report generate contract does not allow verb '{request.Verb}'.");
        }

        var inner = new WireGenerateRequest(
            request.Request.Name,
            request.Request.Query,
            request.Request.Persist,
            request.Request.Sync);
        var wire = new WireGenerateMethodRequest(request.Verb, request.Name, request.Parent, inner);
        return JsonSerializer.SerializeToElement(wire, ReportWireJson.Options);
    }

    public ResourceMethodRequest<TReport, GenerateReportRequest, Operation> DecodeRequest(
        JsonElement      body,
        ClaimsPrincipal? principal
    ) {
        WireGenerateMethodRequest? wire;
        try {
            wire = body.Deserialize<WireGenerateMethodRequest>(ReportWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Report generate request.", ex);
        }

        if (wire is null || !string.Equals(wire.Verb, Verbs.Generate, StringComparison.Ordinal)) {
            throw new InvalidDataException($"Report generate contract rejected verb '{wire?.Verb}'.");
        }

        if (wire.Request is null) {
            throw new InvalidDataException("Report generate request requires a non-null business request.");
        }

        if (wire.Request.Query is { } query) {
            query.Principal = principal;
        }

        var inner = new GenerateReportRequest {
            Name      = wire.Request.Name,
            Query     = wire.Request.Query,
            Persist   = wire.Request.Persist,
            Sync      = wire.Request.Sync,
            Principal = principal,
        };

        return new ResourceMethodRequest<TReport, GenerateReportRequest, Operation>(
            Verbs.Generate,
            wire.Name,
            inner,
            principal,
            wire.Parent) {
            Dispatch = null,
        };
    }

    public JsonElement EncodeResponse(Operation response) {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToElement(response, ReportWireJson.Options);
    }

    public Operation DecodeResponse(JsonElement body) {
        Operation? decoded;
        try {
            decoded = body.Deserialize<Operation>(ReportWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Report generate operation.", ex);
        }

        if (decoded is null) {
            throw new InvalidDataException("Decoded Report generate operation cannot be null.");
        }

        return decoded;
    }

    private sealed record WireGenerateRequest(
        string?              Name,
        QueryInsightRequest? Query,
        bool                 Persist,
        bool                 Sync
    );

    private sealed record WireGenerateMethodRequest(
        string?              Verb,
        string?              Name,
        string?              Parent,
        WireGenerateRequest? Request
    );
}
