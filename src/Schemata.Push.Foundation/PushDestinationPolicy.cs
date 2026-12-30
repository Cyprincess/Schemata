using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Schemata.Push.Foundation;

/// <summary>
///     Validates registered push destinations, per-request URIs (including strict POST-only appended
///     <c>access_token</c> authorization), and every resolved IP address on connection before opening
///     a TCP stream directly to the approved IP.
/// </summary>
public sealed class PushDestinationPolicy
{
    private static readonly IdnMapping Idn = new();

    private readonly object                                                 _gate         = new();
    private readonly Dictionary<DestinationKey, DestinationRegistration>    _destinations = new();
    private readonly Dictionary<(string Host, int Port), List<IPNetwork>>   _internalNets = new();

    /// <summary>
    ///     Optional host address resolver override for controlled tests. When unset, uses
    ///     <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)" />.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<IPAddress[]>>? AddressResolver { get; set; }

    /// <summary>
    ///     Optional connection stream factory receiving the validated <see cref="IPAddress" />. When
    ///     unset, opens a TCP <see cref="Socket" /> directly to the approved IP and port.
    /// </summary>
    public Func<SocketsHttpConnectionContext, IPAddress, CancellationToken, ValueTask<Stream>>? Connector { get; set; }

    /// <summary>
    ///     Authorizes an exact HTTPS destination URI. When <paramref name="allowAppendedAccessToken" />
    ///     is <see langword="true" />, the original URI must not already carry an <c>access_token</c>
    ///     query parameter, and only POST requests appending a single encoded <c>access_token</c>
    ///     parameter at the end of the original query are permitted.
    /// </summary>
    public PushDestinationPolicy AllowDestination(Uri uri, bool allowAppendedAccessToken = false) {
        var key = ParseAndValidateRegistrationUri(uri, allowAppendedAccessToken);
        lock (_gate) {
            _destinations[key] = new(key, allowAppendedAccessToken);
        }

        return this;
    }

    /// <summary>Revokes a previously authorized destination URI (effective immediately even for pooled connections).</summary>
    public bool RemoveDestination(Uri uri) {
        if (!TryNormalizeUri(uri, out var key)) {
            return false;
        }

        lock (_gate) {
            return _destinations.Remove(key);
        }
    }

    /// <summary>Explicitly authorizes internal/private IP addresses for a specific normalized host and port.</summary>
    public PushDestinationPolicy AllowInternalDestination(string host, int port, params IPAddress[] addresses) {
        if (addresses is null || addresses.Length == 0) {
            throw new ArgumentException("At least one IP address must be provided.", nameof(addresses));
        }

        foreach (var address in addresses) {
            var normalized = NormalizeAddress(address);
            var prefix     = normalized.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            AllowInternalNetwork(host, port, new IPNetwork(normalized, prefix));
        }

        return this;
    }

    /// <summary>Explicitly authorizes an internal/private CIDR network for a specific normalized host and port.</summary>
    public PushDestinationPolicy AllowInternalNetwork(string host, int port, IPNetwork network) {
        var normalizedHost = NormalizeHostOrThrow(host);
        if (port is <= 0 or > 65535) {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        var baseAddress = NormalizeAddress(network.BaseAddress);
        var prefix      = network.BaseAddress.IsIPv4MappedToIPv6
            ? Math.Max(0, network.PrefixLength - 96)
            : network.PrefixLength;
        var normalizedNet = new IPNetwork(baseAddress, prefix);

        lock (_gate) {
            var key = (normalizedHost, port);
            if (!_internalNets.TryGetValue(key, out var list)) {
                list               = [];
                _internalNets[key] = list;
            }

            list.Add(normalizedNet);
        }

        return this;
    }

    /// <summary>Validates <paramref name="request" /> against registered destinations before transmission.</summary>
    public void ValidateRequest(HttpRequestMessage request) {
        ArgumentNullException.ThrowIfNull(request);

        if (!string.IsNullOrEmpty(request.Headers.Host)) {
            throw new PushDestinationDeniedException("host_override_denied");
        }

        var uri = request.RequestUri;
        if (uri is null || !uri.IsAbsoluteUri) {
            throw new PushDestinationDeniedException("destination_invalid_uri");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) {
            throw new PushDestinationDeniedException("destination_scheme_denied");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo)) {
            throw new PushDestinationDeniedException("destination_userinfo_denied");
        }

        if (!string.IsNullOrEmpty(uri.Fragment)) {
            throw new PushDestinationDeniedException("destination_fragment_denied");
        }

        if (!TryNormalizeUri(uri, out var requestKey)) {
            throw new PushDestinationDeniedException("destination_invalid_uri");
        }

        lock (_gate) {
            if (_destinations.ContainsKey(requestKey)) {
                return;
            }

            if (request.Method == HttpMethod.Post && requestKey.HasQuery) {
                foreach (var registration in _destinations.Values) {
                    if (!registration.AllowAppendedAccessToken) {
                        continue;
                    }

                    if (!string.Equals(registration.Key.Host, requestKey.Host, StringComparison.Ordinal)
                     || registration.Key.Port != requestKey.Port
                     || !string.Equals(registration.Key.Path, requestKey.Path, StringComparison.Ordinal)) {
                        continue;
                    }

                    if (MatchesSingleAppendedAccessToken(registration.Key, requestKey.RawQuery)) {
                        return;
                    }
                }
            }
        }

        throw new PushDestinationDeniedException("destination_denied");
    }

    /// <summary>
    ///     Revalidates the target host and all resolved IP addresses on connection, then connects
    ///     directly to the approved IP without issuing another DNS lookup.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct) {
        ArgumentNullException.ThrowIfNull(context);
        ct.ThrowIfCancellationRequested();

        var host = NormalizeHostOrThrow(context.DnsEndPoint.Host);
        var port = context.DnsEndPoint.Port;

        if (!HasAuthorizedHostPort(host, port)) {
            throw new PushDestinationDeniedException("destination_denied");
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal)) {
            addresses = [literal];
        } else if (AddressResolver is { } resolver) {
            addresses = await resolver(host, ct);
        } else {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
        }

        if (addresses is null || addresses.Length == 0) {
            throw new PushDestinationDeniedException("destination_dns_empty");
        }

        var validated = new IPAddress[addresses.Length];
        for (var i = 0; i < addresses.Length; i++) {
            var candidate = NormalizeAddress(addresses[i]);
            ValidateAddress(host, port, candidate);
            validated[i] = candidate;
        }

        if (Connector is { } connector) {
            return await connector(context, validated[0], ct);
        }

        Exception? lastFailure = null;
        foreach (var address in validated) {
            ct.ThrowIfCancellationRequested();
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try {
                socket.NoDelay = true;
                await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            } catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested) {
                socket.Dispose();
                lastFailure = error;
            } catch {
                socket.Dispose();
                throw;
            }
        }

        throw lastFailure ?? new PushDestinationDeniedException("destination_connect_failed");
    }

    /// <summary>Checks whether <paramref name="address" /> is permitted for <paramref name="host" /> and <paramref name="port" />.</summary>
    public void ValidateAddress(string host, int port, IPAddress address) {
        var normalizedHost = NormalizeHostOrThrow(host);
        var normalizedIp   = NormalizeAddress(address);

        if (IsExplicitlyAllowedInternal(normalizedHost, port, normalizedIp)) {
            return;
        }

        if (!IsPublicGlobalUnicast(normalizedIp)) {
            throw new PushDestinationDeniedException("destination_ip_denied");
        }
    }

    private bool HasAuthorizedHostPort(string normalizedHost, int port) {
        lock (_gate) {
            return _destinations.Keys.Any(k => string.Equals(k.Host, normalizedHost, StringComparison.Ordinal) && k.Port == port);
        }
    }

    private bool IsExplicitlyAllowedInternal(string normalizedHost, int port, IPAddress normalizedIp) {
        lock (_gate) {
            if (!_internalNets.TryGetValue((normalizedHost, port), out var networks)) {
                return false;
            }

            foreach (var network in networks) {
                if (network.BaseAddress.AddressFamily == normalizedIp.AddressFamily && network.Contains(normalizedIp)) {
                    return true;
                }
            }

            return false;
        }
    }

    private static DestinationKey ParseAndValidateRegistrationUri(Uri uri, bool allowAppendedAccessToken) {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) {
            throw new ArgumentException("Push destination URIs must be absolute HTTPS URIs.", nameof(uri));
        }

        if (!string.IsNullOrEmpty(uri.UserInfo)) {
            throw new ArgumentException("Push destination URIs must not contain userinfo.", nameof(uri));
        }

        if (!string.IsNullOrEmpty(uri.Fragment)) {
            throw new ArgumentException("Push destination URIs must not contain fragments.", nameof(uri));
        }

        if (!TryNormalizeUri(uri, out var key)) {
            throw new ArgumentException("Push destination URI is invalid.", nameof(uri));
        }

        if (allowAppendedAccessToken && ContainsAccessTokenParameter(key.RawQuery)) {
            throw new ArgumentException(
                "A destination URI registered for appended access_token credentials must not already contain an access_token parameter.",
                nameof(uri));
        }

        return key;
    }

    private static bool TryNormalizeUri(Uri uri, out DestinationKey key) {
        key = default;
        if (!uri.IsAbsoluteUri
         || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
         || !string.IsNullOrEmpty(uri.UserInfo)
         || !string.IsNullOrEmpty(uri.Fragment)
         || string.IsNullOrWhiteSpace(uri.DnsSafeHost)
         || uri.Port is <= 0 or > 65535) {
            return false;
        }

        string normalizedHost;
        try {
            normalizedHost = NormalizeHostOrThrow(uri.DnsSafeHost);
        } catch (ArgumentException) {
            return false;
        }

        var rawPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var original = uri.OriginalString;
        var queryIndex = original.IndexOf('?');
        var hasQuery = queryIndex >= 0;
        var rawQuery = hasQuery ? original[(queryIndex + 1)..] : string.Empty;
        key = new(normalizedHost, uri.Port, rawPath, hasQuery, rawQuery);
        return true;
    }

    private static string NormalizeHostOrThrow(string host) {
        if (string.IsNullOrWhiteSpace(host)) {
            throw new ArgumentException("Host must be non-empty.", nameof(host));
        }

        var trimmed = host.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '[' && trimmed[^1] == ']') {
            trimmed = trimmed[1..^1];
        }

        if (IPAddress.TryParse(trimmed, out var ip)) {
            return NormalizeAddress(ip).ToString();
        }

        return Idn.GetAscii(trimmed).ToLowerInvariant();
    }

    private static IPAddress NormalizeAddress(IPAddress address) {
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private static bool MatchesSingleAppendedAccessToken(DestinationKey registered, string requestRawQuery) {
        var query = registered.RawQuery.AsSpan();
        var request = requestRawQuery.AsSpan();
        if (!request.StartsWith(query, StringComparison.Ordinal)) return false;
        var extra = request[query.Length..];
        if (!query.IsEmpty && query[^1] != '&') {
            if (extra.IsEmpty || extra[0] != '&') return false;
            extra = extra[1..];
        }
        const string prefix = "access_token=";
        if (!extra.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var tokenPart = extra[prefix.Length..];

        if (tokenPart.Length == 0) {
            return false;
        }

        for (var i = 0; i < tokenPart.Length; i++) {
            var c = tokenPart[i];
            if (c is '&' or '=' or '#' or '?' || char.IsWhiteSpace(c) || char.IsControl(c)) {
                return false;
            }

            if (c == '%') {
                if (i + 2 >= tokenPart.Length
                 || !Uri.IsHexDigit(tokenPart[i + 1])
                 || !Uri.IsHexDigit(tokenPart[i + 2])) {
                    return false;
                }

                i += 2;
            }
        }

        return true;
    }

    private static bool ContainsAccessTokenParameter(string rawQuery) {
        if (string.IsNullOrEmpty(rawQuery)) {
            return false;
        }

        foreach (var pair in rawQuery.Split('&')) {
            if (pair.Length == 0) {
                continue;
            }

            var equals = pair.IndexOf('=');
            var rawKey = equals >= 0 ? pair[..equals] : pair;
            if (string.Equals(rawKey, "access_token", StringComparison.OrdinalIgnoreCase)) {
                return true;
            }

            try {
                var decodedKey = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                if (string.Equals(decodedKey, "access_token", StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            } catch (UriFormatException) {
                return true;
            }
        }

        return false;
    }

    internal static bool IsPublicGlobalUnicast(IPAddress address) {
        var ip = NormalizeAddress(address);

        if (ip.AddressFamily == AddressFamily.InterNetwork) {
            Span<byte> b = stackalloc byte[4];
            if (!ip.TryWriteBytes(b, out _)) {
                return false;
            }

            var a  = b[0];
            var b1 = b[1];
            var c  = b[2];

            if (a == 0) return false;                                     // 0.0.0.0/8
            if (a == 10) return false;                                    // 10.0.0.0/8 (RFC 1918)
            if (a == 100 && (b1 & 0xC0) == 64) return false;              // 100.64.0.0/10 (RFC 6598 CGNAT)
            if (a == 127) return false;                                   // 127.0.0.0/8 (loopback)
            if (a == 169 && b1 == 254) return false;                      // 169.254.0.0/16 (link-local & metadata)
            if (a == 172 && (b1 & 0xF0) == 16) return false;              // 172.16.0.0/12 (RFC 1918)
            if (a == 192 && b1 == 0 && c == 0) return false;              // 192.0.0.0/24 (IETF protocol)
            if (a == 192 && b1 == 0 && c == 2) return false;              // 192.0.2.0/24 (TEST-NET-1)
            if (a == 192 && b1 == 88 && c == 99) return false;            // 192.88.99.0/24 (6to4 relay)
            if (a == 192 && b1 == 168) return false;                      // 192.168.0.0/16 (RFC 1918)
            if (a == 198 && (b1 & 0xFE) == 18) return false;              // 198.18.0.0/15 (benchmarking)
            if (a == 198 && b1 == 51 && c == 100) return false;           // 198.51.100.0/24 (TEST-NET-2)
            if (a == 203 && b1 == 0 && c == 113) return false;            // 203.0.113.0/24 (TEST-NET-3)
            if (a >= 224) return false;                                   // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved + broadcast
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6) {
            if (ip.Equals(IPAddress.IPv6None)
             || ip.Equals(IPAddress.IPv6Any)
             || IPAddress.IsLoopback(ip)
             || ip.IsIPv6LinkLocal
             || ip.IsIPv6Multicast
             || ip.IsIPv6SiteLocal
             || ip.IsIPv6Teredo
             || ip.IsIPv6UniqueLocal) {
                return false;
            }

            Span<byte> b = stackalloc byte[16];
            if (!ip.TryWriteBytes(b, out _)) {
                return false;
            }

            // Require global unicast prefix 2000::/3.
            if ((b[0] & 0xE0) != 0x20) {
                return false;
            }

            // Reject 2001:db8::/32 (documentation), 2001:2::/48 (benchmarking),
            // 2001:10::/28 and 2001:20::/28 (ORCHID), 2001::/32 (Teredo), 2002::/16 (6to4).
            if (b[0] == 0x20 && b[1] == 0x02) return false; // 2002::/16 6to4
            if (b[0] == 0x20 && b[1] == 0x01) {
                if (b[2] == 0x00 && b[3] == 0x00) return false;                               // 2001::/32
                if (b[2] == 0x00 && b[3] == 0x02 && b[4] == 0x00 && b[5] == 0x00) return false; // 2001:2::/48
                if (b[2] == 0x0D && b[3] == 0xB8) return false;                               // 2001:db8::/32
                if (b[2] == 0x00 && ((b[3] & 0xF0) == 0x10 || (b[3] & 0xF0) == 0x20)) return false; // ORCHID
            }

            return true;
        }

        return false;
    }

    private readonly record struct DestinationKey(string Host, int Port, string Path, bool HasQuery, string RawQuery);

    private readonly record struct DestinationRegistration(DestinationKey Key, bool AllowAppendedAccessToken);
}
