using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Schemata.Push.Skeleton;

namespace Schemata.Push.Foundation;

/// <summary>Finite egress limits and TLS configuration for <see cref="PushHttpHandler" />.</summary>
public sealed class PushHttpOptions
{
    /// <summary>Maximum allowed outbound request body size in bytes (default 1 MiB).</summary>
    public int MaxRequestBytes { get; set; } = 1024 * 1024;

    /// <summary>Maximum allowed inbound response body size in bytes (default 1 MiB).</summary>
    public int MaxResponseBytes { get; set; } = 1024 * 1024;

    /// <summary>Per-request finite timeout covering connection, headers, and bounded response read.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Maximum concurrent outbound HTTP requests permitted through this handler.</summary>
    public int MaxConcurrentRequests { get; set; } = 64;

    /// <summary>Maximum wait to acquire a concurrency slot before failing pre-send (default immediate rejection).</summary>
    public TimeSpan ConcurrencyAcquireTimeout { get; set; } = TimeSpan.Zero;

    /// <summary>Optional certificate validator for isolated test hosts; defaults to strict system validation.</summary>
    public RemoteCertificateValidationCallback? RemoteCertificateValidationCallback { get; set; }
}

/// <summary>Optional application signature source, registered under the selected Push provider key.</summary>
public interface IPushHttpSigner
{
    /// <summary>Returns additional headers for these exact POST bytes, or null to decline the send.</summary>
    ValueTask<IReadOnlyDictionary<string, string>?> SignAsync(
        Uri address, ReadOnlyMemory<byte> body, DateTimeOffset now, CancellationToken ct = default
    );
}

/// <summary>
///     Carries the frozen delivery deadline and the clock used to establish it. The optional
///     preparation sets remaining-time-dependent headers after admission and buffering.
/// </summary>
public readonly record struct PushHttpDeadline(
    DateTimeOffset                                                    ExpiresAt,
    TimeProvider                                                      Clock,
    Func<HttpRequestMessage, TimeSpan, CancellationToken, ValueTask>? Prepare = null
)
{
    internal TimeSpan GetRemaining() {
        var remaining = ExpiresAt - Clock.GetUtcNow();
        return remaining > TimeSpan.Zero ? remaining : throw new PushDestinationDeniedException(PushConstants.TtlElapsed);
    }
}

/// <summary>A selected delivery stopped by final admission before any HTTP request was sent.</summary>
public sealed class PushHttpAdmissionException(PushNotSent result) : Exception(result.Reason)
{
    /// <summary>The refusal to record without consuming a delivery attempt.</summary>
    public PushNotSent Result { get; } = result;
}

/// <summary>Why the body of an observed HTTP response is unavailable.</summary>
public enum PushResponseBodyFailure
{
    /// <summary>The declared or streamed body exceeded the configured size limit.</summary>
    TooLarge,
    /// <summary>The read was canceled, timed out, or stopped by a transport error.</summary>
    Interrupted,
}

/// <summary>
///     Preserves the status and headers received before an HTTP response body became unavailable.
/// </summary>
public sealed class PushResponseBodyException(
    HttpResponseMessage     response,
    PushResponseBodyFailure failure,
    Exception?              innerException = null
) : Exception("The upstream push response body is unavailable.", innerException)
{
    private readonly (string Name, string[] Values)[] _headers        = Snapshot(response.Headers);
    private readonly (string Name, string[] Values)[] _contentHeaders = Snapshot(response.Content.Headers);

    /// <summary>The status observed before reading the body.</summary>
    public HttpStatusCode StatusCode { get; } = response.StatusCode;

    /// <summary>The reason the body is unavailable.</summary>
    public PushResponseBodyFailure Failure { get; } = failure;

    /// <summary>Recreates the observed status and headers for classification. The caller owns the returned message.</summary>
    public HttpResponseMessage CreateHeaderResponse() {
        var headers = new HttpResponseMessage(StatusCode);
        foreach (var (name, values) in _headers) {
            headers.Headers.TryAddWithoutValidation(name, values);
        }
        foreach (var (name, values) in _contentHeaders) {
            headers.Content.Headers.TryAddWithoutValidation(name, values);
        }
        return headers;
    }

    private static (string Name, string[] Values)[] Snapshot(HttpHeaders headers) =>
        headers.NonValidated.Select(header => (header.Key, header.Value.ToArray())).ToArray();
}

/// <summary>
///     Delegating handler configured on <see cref="PushConstants.HttpClientName" /> enforcing
///     <see cref="PushDestinationPolicy" />, connection-level IP revalidation, stream-based HTTP
///     versions, finite request/response size and timeout limits, concurrency caps, and admission
///     hooks before delegating to the configured <see cref="SocketsHttpHandler" />.
/// </summary>
public sealed class PushHttpHandler : DelegatingHandler
{
    /// <summary>Final admission receives the buffered body, an egress revalidation action, and the original cancellation token.</summary>
    public static readonly HttpRequestOptionsKey<Func<ReadOnlyMemory<byte>, Action, CancellationToken, ValueTask<PushNotSent?>>> BeforeSend =
        new("Schemata.Push.BeforeSend");

    /// <summary>Supplies application signature headers for the final outbound POST.</summary>
    public static readonly HttpRequestOptionsKey<(IPushHttpSigner Service, TimeProvider Clock)> Signer =
        new("Schemata.Push.Signer");

    /// <summary>Supplies the frozen delivery deadline and optional header preparation callback.</summary>
    public static readonly HttpRequestOptionsKey<PushHttpDeadline> Deadline =
        new("Schemata.Push.Deadline");

    internal const string CapacityUnavailable = "concurrency_limit_exceeded";
    internal static readonly HttpRequestOptionsKey<bool> TransmissionStarted = new("Schemata.Push.TransmissionStarted");

    /// <summary>Walks inner exceptions to locate any <see cref="PushResponseBodyException" /> preserved before cancellation.</summary>
    public static PushResponseBodyException? FindResponseBody(Exception? error) {
        while (error is not null) {
            if (error is PushResponseBodyException evidence) {
                return evidence;
            }
            error = error.InnerException;
        }
        return null;
    }

    private const int BufferSize = 8192;

    private readonly PushDestinationPolicy _policy;
    private readonly PushHttpOptions       _options;
    private readonly SemaphoreSlim         _concurrency;

    public PushHttpHandler(PushDestinationPolicy policy, IOptions<PushHttpOptions>? options = null) {
        _policy      = policy ?? throw new ArgumentNullException(nameof(policy));
        _options     = ValidateOptions(options?.Value ?? new PushHttpOptions());
        _concurrency = new SemaphoreSlim(_options.MaxConcurrentRequests, _options.MaxConcurrentRequests);
    }

    /// <summary>Creates the primary <see cref="SocketsHttpHandler" /> enforcing <see cref="PushDestinationPolicy" />.</summary>
    public static SocketsHttpHandler CreatePrimaryHandler(PushDestinationPolicy policy, PushHttpOptions? options = null) {
        ArgumentNullException.ThrowIfNull(policy);
        var validated = ValidateOptions(options ?? new PushHttpOptions());
        var handler = new SocketsHttpHandler {
            AllowAutoRedirect         = false,
            UseCookies                = false,
            UseProxy                  = false,
            ConnectCallback           = policy.ConnectAsync,
            ActivityHeadersPropagator = DistributedContextPropagator.CreateNoOutputPropagator(),
        };
        if (validated.RemoteCertificateValidationCallback is { } certCallback) {
            handler.SslOptions.RemoteCertificateValidationCallback = certCallback;
        }
        return handler;
    }

    /// <summary>Creates a standalone <see cref="PushHttpHandler" /> wired directly to a configured <see cref="SocketsHttpHandler" />.</summary>
    public static PushHttpHandler CreateHandler(PushDestinationPolicy policy, IOptions<PushHttpOptions>? options = null) {
        var resolved = options?.Value;
        return new PushHttpHandler(policy, options) {
            InnerHandler = CreatePrimaryHandler(policy, resolved),
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var deadline = request.Options.TryGetValue(Deadline, out var value) ? value : (PushHttpDeadline?)null;

        // Always recheck policy before touching any socket or reused connection.
        _policy.ValidateRequest(request);

        var acquired = await _concurrency.WaitAsync(_options.ConcurrencyAcquireTimeout, ct);
        try {
            ct.ThrowIfCancellationRequested();
            deadline?.GetRemaining();
            if (!acquired) {
                throw new PushDestinationDeniedException(CapacityUnavailable);
            }

            var body = await BoundRequestContentAsync(request, _options.MaxRequestBytes, ct);
            if (request.Options.TryGetValue(Signer, out var signer)) {
                await ApplySignatureAsync(request, signer.Service, body, signer.Clock, ct);
            }

            deadline?.GetRemaining();
            ct.ThrowIfCancellationRequested();
            _policy.ValidateRequest(request);
            if (request.Options.TryGetValue(BeforeSend, out var admit)
             && await admit(body, () => _policy.ValidateRequest(request), ct) is { } blocked) {
                ct.ThrowIfCancellationRequested();
                throw new PushHttpAdmissionException(blocked);
            }

            // Force stream-based HTTP versions (HTTP/2 or HTTP/1.1) so ConnectCallback is never bypassed by HTTP/3.
            request.Version       = HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;

            if (deadline is { Prepare: { } prepare } limit) {
                await prepare(request, limit.GetRemaining(), ct);
            }

            ct.ThrowIfCancellationRequested();
            deadline?.GetRemaining();
            if (admit is not null || deadline is { Prepare: not null }) _policy.ValidateRequest(request);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.Timeout);

            HttpResponseMessage raw;
            try {
                if (admit is not null) request.Options.Set(TransmissionStarted, true);
                raw = await base.SendAsync(request, timeout.Token);
            } catch (Exception error) when (FindDenied(error) is { } denied) {
                ExceptionDispatchInfo.Capture(denied).Throw();
                throw;
            }

            using (raw) {
                return await ReadBoundedResponseAsync(raw, _options.MaxResponseBytes, timeout.Token);
            }
        } catch (PushResponseBodyException evidence) when (ct.IsCancellationRequested) {
            throw new OperationCanceledException("The push HTTP request was canceled.", evidence, ct);
        } catch (OperationCanceledException error) when (ct.IsCancellationRequested && error.CancellationToken != ct) {
            throw new OperationCanceledException(error.Message, error, ct);
        } finally {
            if (acquired) {
                _concurrency.Release();
            }
        }
    }

    protected override void Dispose(bool disposing) {
        if (disposing) {
            _concurrency.Dispose();
        }
        base.Dispose(disposing);
    }

    private static PushHttpOptions ValidateOptions(PushHttpOptions options) {
        if (options.MaxRequestBytes <= 0) {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxRequestBytes must be positive.");
        }

        if (options.MaxResponseBytes <= 0) {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxResponseBytes must be positive.");
        }

        if (options.Timeout <= TimeSpan.Zero || options.Timeout == System.Threading.Timeout.InfiniteTimeSpan) {
            throw new ArgumentOutOfRangeException(nameof(options), "Timeout must be finite and positive.");
        }

        if (options.MaxConcurrentRequests <= 0) {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentRequests must be positive.");
        }

        if (options.ConcurrencyAcquireTimeout < TimeSpan.Zero
         || options.ConcurrencyAcquireTimeout == System.Threading.Timeout.InfiniteTimeSpan) {
            throw new ArgumentOutOfRangeException(nameof(options), "ConcurrencyAcquireTimeout must be finite and non-negative.");
        }

        return options;
    }

    private static async Task<ReadOnlyMemory<byte>> BoundRequestContentAsync(HttpRequestMessage request, int maxBytes, CancellationToken ct) {
        var content = request.Content;
        if (content is null) {
            return default;
        }

        if (content.Headers.ContentLength is { } declared && declared > maxBytes) {
            throw new PushDestinationDeniedException("request_too_large");
        }
        if (content is BoundedContent boundedContent) return boundedContent.Bytes;

        await using var source = await content.ReadAsStreamAsync(ct);
        using var       buffer = new MemoryStream();
        var             chunk  = new byte[maxBytes < BufferSize ? maxBytes + 1 : BufferSize];
        while (true) {
            var read = await source.ReadAsync(chunk, ct);
            if (read == 0) {
                break;
            }

            if (read > maxBytes - buffer.Length) {
                throw new PushDestinationDeniedException("request_too_large");
            }

            buffer.Write(chunk, 0, read);
        }

        var bytes = buffer.ToArray();
        var bounded = new BoundedContent(bytes);
        foreach (var header in content.Headers) {
            if (string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            bounded.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        request.Content = bounded;
        content.Dispose();
        return bytes;
    }

    internal static async ValueTask ApplySignatureAsync(HttpRequestMessage request, IPushHttpSigner signer, ReadOnlyMemory<byte> body,
                                                      TimeProvider clock, CancellationToken ct) {
        try {
            if (request.RequestUri is not { } address || await signer.SignAsync(address, body, clock.GetUtcNow(), ct) is not { Count: > 0 } headers) {
                throw new PushHttpAdmissionException(new(TransportStatus.Rejected, "application_signature_unavailable"));
            }

            foreach (var (name, value) in headers) {
                if (value.AsSpan().ContainsAny('\r', '\n') || IsReserved(name) || request.Headers.Contains(name)) {
                    throw new PushHttpAdmissionException(new(TransportStatus.Rejected, "application_signature_invalid"));
                }
                request.Headers.Add(name, value);
            }
        } catch (PushHttpAdmissionException) {
            throw;
        } catch (Exception) {
            ct.ThrowIfCancellationRequested();
            throw new PushHttpAdmissionException(new(TransportStatus.Rejected, "application_signature_unavailable"));
        }
    }

    private static bool IsReserved(string name) =>
        name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Webhook-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("CE-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Host", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Trailer", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Expect", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TTL", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Topic", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Urgency", StringComparison.OrdinalIgnoreCase);

    private static async Task<HttpResponseMessage> ReadBoundedResponseAsync(
        HttpResponseMessage raw,
        int                 maxBytes,
        CancellationToken   ct
    ) {
        byte[]? bytes = null;
        if (raw.Content.Headers.ContentLength is not { } declared || declared <= maxBytes) {
            try {
                await using var stream = await raw.Content.ReadAsStreamAsync(ct);
                using var buffer = new MemoryStream();
                var chunk = new byte[maxBytes < BufferSize ? maxBytes + 1 : BufferSize];
                while (true) {
                    var read = await stream.ReadAsync(chunk, ct);
                    if (read == 0) {
                        bytes = buffer.ToArray();
                        break;
                    }
                    if (read > maxBytes - buffer.Length) {
                        break;
                    }
                    buffer.Write(chunk, 0, read);
                }
            } catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException) {
                throw new PushResponseBodyException(raw, PushResponseBodyFailure.Interrupted, error);
            }
        }

        if (bytes is null) {
            throw new PushResponseBodyException(raw, PushResponseBodyFailure.TooLarge);
        }

        var copy = new HttpResponseMessage(raw.StatusCode) {
            Version      = raw.Version,
            ReasonPhrase = raw.ReasonPhrase,
            Content      = new ByteArrayContent(bytes),
        };
        foreach (var header in raw.Headers.NonValidated) {
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        foreach (var header in raw.Content.Headers) {
            if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) {
                copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }
        foreach (var trailer in raw.TrailingHeaders) {
            copy.TrailingHeaders.TryAddWithoutValidation(trailer.Key, trailer.Value);
        }
        return copy;
    }

    private sealed class BoundedContent : ByteArrayContent
    {
        public BoundedContent(byte[] bytes) : base(bytes) => Bytes = bytes;

        public ReadOnlyMemory<byte> Bytes { get; }
    }

    private static PushDestinationDeniedException? FindDenied(Exception error) {
        Exception? current = error;
        while (current is not null) {
            if (current is PushDestinationDeniedException denied) {
                return denied;
            }

            if (current is AggregateException aggregate) {
                foreach (var inner in aggregate.InnerExceptions) {
                    if (FindDenied(inner) is { } found) {
                        return found;
                    }
                }
            }

            current = current.InnerException;
        }

        return null;
    }
}
