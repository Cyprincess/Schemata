#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Security.Claims;
using System.Text.Json;
using Schemata.Common;
using Schemata.Core.Json;
using Schemata.Dispatch;
using Schemata.Insight.Skeleton.Models;
using Schemata.Insight.Skeleton.Queries;

namespace Schemata.Insight.Foundation;

public static class InsightWireJson
{
    internal static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions() {
        var options = new JsonSerializerOptions(SchemataJson.CreateWireOptions());
        options.Converters.Add(JsonStringNumberConverter.Instance);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    /// <summary>Reconstructs query rows and their values using the response schema.</summary>
    public static QueryInsightResponse DecodeResponse(JsonElement body) {
        if (body.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException("Expected a JSON object for Insight query response.");
        }

        var schema = ImmutableArray<FieldDescriptor>.Empty;
        if (body.TryGetProperty("schema", out var schemaElement) && schemaElement.ValueKind != JsonValueKind.Null) {
            try {
                var parsed = schemaElement.Deserialize<FieldDescriptor[]>(InsightWireJson.Options);
                if (parsed is not null) {
                    schema = [.. parsed];
                }
            } catch (JsonException ex) {
                throw new InvalidDataException("Failed to decode Insight response schema.", ex);
            }
        }

        var rows = new List<IReadOnlyDictionary<string, object?>>();
        if (body.TryGetProperty("rows", out var rowsElement) && rowsElement.ValueKind != JsonValueKind.Null) {
            if (rowsElement.ValueKind != JsonValueKind.Array) {
                throw new InvalidDataException("Insight response 'rows' must be a JSON array.");
            }

            foreach (var rowElement in rowsElement.EnumerateArray()) {
                if (rowElement.ValueKind != JsonValueKind.Object) {
                    throw new InvalidDataException("Each Insight response row must be a JSON object.");
                }

                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var property in rowElement.EnumerateObject()) {
                    var descriptor = InsightValueModel.FindField(schema, property.Name);
                    row[property.Name] = InsightValueModel.Decode(property.Value, descriptor);
                }

                rows.Add(row);
            }
        }

        string? nextPageToken = null;
        if (body.TryGetProperty("next_page_token", out var tokenElement) && tokenElement.ValueKind != JsonValueKind.Null) {
            nextPageToken = tokenElement.GetString();
        }

        int? totalSize = null;
        if (body.TryGetProperty("total_size", out var totalElement) && totalElement.ValueKind != JsonValueKind.Null) {
            totalSize = totalElement.GetInt32();
        }

        var unreachable = new List<string>();
        if (body.TryGetProperty("unreachable", out var unreachableElement) && unreachableElement.ValueKind == JsonValueKind.Array) {
            foreach (var item in unreachableElement.EnumerateArray()) {
                if (item.GetString() is { } name) {
                    unreachable.Add(name);
                }
            }
        }

        return new QueryInsightResponse {
            Rows          = rows,
            Schema        = schema,
            NextPageToken = nextPageToken,
            TotalSize     = totalSize,
            Unreachable   = unreachable,
        };
    }
}

internal sealed class QueryInsightRequestCodec : IRequestCodec<QueryInsightRequest, QueryInsightResponse>
{
    public JsonElement EncodeRequest(QueryInsightRequest request) {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToElement(request, InsightWireJson.Options);
    }

    public QueryInsightRequest DecodeRequest(JsonElement body, ClaimsPrincipal? principal) {
        QueryInsightRequest? decoded;
        try {
            decoded = body.Deserialize<QueryInsightRequest>(InsightWireJson.Options);
        } catch (JsonException ex) {
            throw new InvalidDataException("Failed to decode Insight query request.", ex);
        }

        if (decoded is null) {
            throw new InvalidDataException("Decoded Insight query request cannot be null.");
        }

        decoded.Principal = principal;
        return decoded;
    }

    public JsonElement EncodeResponse(QueryInsightResponse response) {
        ArgumentNullException.ThrowIfNull(response);
        return JsonSerializer.SerializeToElement(InsightValueModel.EncodeResponse(response), InsightWireJson.Options);
    }

    public QueryInsightResponse DecodeResponse(JsonElement body) => InsightWireJson.DecodeResponse(body);
}
