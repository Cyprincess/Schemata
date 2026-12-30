#nullable enable

using System;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Insight.Skeleton.Models;
using Schemata.Report.Skeleton.Models;

namespace Schemata.Report.Foundation;

internal static class ReportOperationResult
{
    internal static string Serialize(ReportResult result, IServiceProvider services) {
        var output = string.IsNullOrWhiteSpace(result.Snapshot)
            ? new ReportOperationOutput { Response = InsightValueModel.EncodeResponse(result.Response) }
            : new ReportOperationOutput { Snapshot = result.Snapshot };
        var options = services.GetRequiredService<IOptions<JsonSerializerOptions>>().Value;
        return JsonSerializer.Serialize(output, options);
    }
}
