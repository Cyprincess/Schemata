using System;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Schemata.Abstractions.Exceptions;
using static Schemata.Abstractions.SchemataConstants;

namespace Schemata.Dispatch.RabbitMq.Runtime;

internal static class DefaultRequestFailureCodec
{
    private static readonly JsonElement EmptyObject = JsonSerializer.SerializeToElement(new { });

    public static RequestFailure InternalFailure { get; } =
        new(RequestFailureKinds.Internal, 500, ErrorCodes.Internal, EmptyObject);

    public static RequestFailure UnknownFailure { get; } =
        new(RequestFailureKinds.Unknown, 500, ErrorCodes.Unknown, EmptyObject);

    public static RequestFailure CancelledFailure { get; } =
        new(RequestFailureKinds.Cancelled, 499, ErrorCodes.Cancelled, EmptyObject);

    public static RequestFailure Project(Exception error, IServiceProvider scope) {
        foreach (var codec in scope.GetServices<IRequestFailureCodec>()) {
            if (codec.Encode(error) is { } projected) {
                return projected;
            }
        }

        return error switch {
            OperationCanceledException => CancelledFailure,
            SchemataException schemata => PublicRequestFailure.Encode(schemata),
            _                          => InternalFailure,
        };
    }

    public static Exception Reconstruct(RequestFailure failure, IServiceProvider scope) {
        foreach (var codec in scope.GetServices<IRequestFailureCodec>()) {
            if (codec.Decode(failure) is { } reconstructed) {
                return reconstructed;
            }
        }

        if (PublicRequestFailure.Decode(failure) is { } error) {
            return error;
        }

        var message = failure.Kind switch {
            RequestFailureKinds.Cancelled => "Remote request was cancelled on the worker.",
            RequestFailureKinds.Internal  => "Remote request failed with an internal error.",
            RequestFailureKinds.Unknown   => "Remote request execution outcome is unknown.",
            _                             => "Remote request returned an unrecognized failure.",
        };
        return new RequestDispatchException(DispatchOutcome.Unknown, message);
    }
}
