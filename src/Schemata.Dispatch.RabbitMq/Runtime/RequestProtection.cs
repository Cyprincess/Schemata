using System;
using System.IO;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Schemata.Dispatch.RabbitMq.Runtime;

/// <summary>
///     Protects and validates internal request and reply envelopes using service-scoped,
///     direction-separated ASP.NET Core Data Protection purposes.
/// </summary>
internal sealed class RequestProtection
{
    private const string RootPurpose    = "Schemata.Dispatch.RabbitMq.v1";
    private const string RequestPurpose = "request";
    private const string ReplyPurpose   = "reply";

    private const int DefaultMaxEnvelopeBytes = 4 * 1024 * 1024;

    private static readonly JsonSerializerOptions EnvelopeOptions = new() {
        MaxDepth            = 64,
        DictionaryKeyPolicy = null,
    };

    private readonly IDataProtector _requests;
    private readonly IDataProtector _replies;
    private readonly TimeProvider   _clock;
    private readonly int            _maxEnvelopeBytes;

    public RequestProtection(
        IOptions<RabbitMqRequestOptions> options,
        IDataProtectionProvider?         provider = null,
        TimeProvider?                    clock    = null
    ) : this(
        provider ?? throw new InvalidOperationException("IDataProtectionProvider is required for RabbitMQ request dispatch."),
        (options ?? throw new ArgumentNullException(nameof(options))).Value.ServiceName,
        clock,
        options.Value.MaxEnvelopeBytes) { }

    internal RequestProtection(
        IDataProtectionProvider provider,
        string                  serviceName,
        TimeProvider?           clock            = null,
        int                     maxEnvelopeBytes = DefaultMaxEnvelopeBytes
    ) {
        ArgumentNullException.ThrowIfNull(provider);
        if (string.IsNullOrWhiteSpace(serviceName)) {
            throw new InvalidOperationException("RabbitMqRequestOptions.ServiceName must be configured for RabbitMQ request dispatch.");
        }

        if (maxEnvelopeBytes <= 0) {
            throw new ArgumentOutOfRangeException(nameof(maxEnvelopeBytes), "Maximum envelope size must be positive.");
        }

        var channel = provider.CreateProtector(RootPurpose).CreateProtector(serviceName);
        _requests         = channel.CreateProtector(RequestPurpose);
        _replies          = channel.CreateProtector(ReplyPurpose);
        _clock            = clock ?? TimeProvider.System;
        _maxEnvelopeBytes = maxEnvelopeBytes;
    }

    public byte[] ProtectRequest(RequestEnvelope request) {
        ArgumentNullException.ThrowIfNull(request);
        var plaintext  = JsonSerializer.SerializeToUtf8Bytes(request, EnvelopeOptions);
        var ciphertext = _requests.Protect(plaintext);
        if (ciphertext.Length > _maxEnvelopeBytes) {
            throw new InvalidDataException("Protected dispatch request exceeds the configured maximum size.");
        }

        return ciphertext;
    }

    public RequestEnvelope OpenRequest(byte[] bytes, string name, string id) {
        if (bytes is null || bytes.Length == 0 || bytes.Length > _maxEnvelopeBytes) {
            throw new InvalidDataException("Invalid dispatch envelope.");
        }

        var plaintext = _requests.Unprotect(bytes);
        RequestEnvelope? value;
        try {
            value = JsonSerializer.Deserialize<RequestEnvelope>(plaintext, EnvelopeOptions);
        } catch (JsonException ex) {
            throw new InvalidDataException("Invalid dispatch envelope.", ex);
        }

        if (value is null
         || !string.Equals(value.Contract, name, StringComparison.Ordinal)
         || !string.Equals(value.CorrelationId, id, StringComparison.Ordinal)
         || value.Deadline <= _clock.GetUtcNow()
         || value.Body.ValueKind == JsonValueKind.Undefined) {
            throw new InvalidDataException("Invalid dispatch envelope.");
        }

        value.Caller?.Validate();
        return value;
    }

    public byte[] ProtectReply(ReplyEnvelope reply) {
        ArgumentNullException.ThrowIfNull(reply);
        var plaintext  = JsonSerializer.SerializeToUtf8Bytes(reply, EnvelopeOptions);
        var ciphertext = _replies.Protect(plaintext);
        if (ciphertext.Length > _maxEnvelopeBytes) {
            throw new InvalidDataException("Protected dispatch reply exceeds the configured maximum size.");
        }

        return ciphertext;
    }

    public ReplyEnvelope OpenReply(byte[] bytes, string name, string id) {
        if (bytes is null || bytes.Length == 0 || bytes.Length > _maxEnvelopeBytes) {
            throw new InvalidDataException("Invalid dispatch envelope.");
        }

        var plaintext = _replies.Unprotect(bytes);
        ReplyEnvelope? value;
        try {
            value = JsonSerializer.Deserialize<ReplyEnvelope>(plaintext, EnvelopeOptions);
        } catch (JsonException ex) {
            throw new InvalidDataException("Invalid dispatch envelope.", ex);
        }

        if (value is null
         || !string.Equals(value.Contract, name, StringComparison.Ordinal)
         || !string.Equals(value.CorrelationId, id, StringComparison.Ordinal)
         || value.Deadline <= _clock.GetUtcNow()) {
            throw new InvalidDataException("Invalid dispatch envelope.");
        }

        if ((value.Body is null) == (value.Error is null)) {
            throw new InvalidDataException("Expected exactly one dispatch outcome.");
        }

        if (value.Body is { } body && body.Value.ValueKind == JsonValueKind.Undefined) {
            throw new InvalidDataException("Invalid dispatch reply value.");
        }

        if (value.Error is { } error
         && (string.IsNullOrWhiteSpace(error.Kind) || error.Details.ValueKind == JsonValueKind.Undefined)) {
            throw new InvalidDataException("Invalid dispatch failure.");
        }

        return value;
    }
}
