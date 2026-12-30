#nullable enable
using System;
using System.Globalization;
using Google.Protobuf;
using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Transport.Grpc.Proto;

namespace Schemata.Transport.Grpc;

internal sealed class GrpcRateLimitRejection : IPostConfigureOptions<RateLimiterOptions>
{
    public void PostConfigure(string? name, RateLimiterOptions options) {
        if (options.OnRejected is not { } reject) return;

        options.OnRejected = async (context, ct) => {
            var http = context.HttpContext;
            try {
                await reject(context, ct);
            } catch (QuotaExceededException error) when (!http.Response.HasStarted
                    && http.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>() is not null) {
                var status = RpcStatusBuilder.Build(error, http);
                var response = http.Response;
                // Endpoint middleware exits before the RPC, so send a trailers-only gRPC response.
                response.StatusCode = StatusCodes.Status200OK;
                response.ContentType = "application/grpc";
                response.Headers["grpc-status"] = status.Code.ToString(CultureInfo.InvariantCulture);
                response.Headers["grpc-message"] = Uri.EscapeDataString(status.Message);
                response.Headers[RpcStatusBuilder.DetailsTrailer] = Convert.ToBase64String(status.ToByteArray());
            }
        };
    }
}
