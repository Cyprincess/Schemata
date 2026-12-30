using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Schemata.Abstractions.Exceptions;
using Schemata.Push.Skeleton.Control;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation;

/// <summary>Host limits for managed subscription memberships and protocol payloads.</summary>
public sealed class PushSubscriptionOptions
{
    public int MaxIdentifierLength { get; set; } = 128;
    public int MaxMembers { get; set; } = 64;
    public int MaxStateBytes { get; set; } = 16384;
}

internal sealed class PushRegistration(IServiceProvider services, IOptions<PushSubscriptionOptions> options)
{
    public PushSubscriptionRegistration? Normalize(
        string provider, string key, PushSubscriptionRegistration? registration, Dictionary<string, string?>? metadata
    ) {
        var validator = services.GetKeyedService<IPushRegistrationValidator>(provider);
        if (registration is null && validator is null) return null;
        if (registration is null || validator is null) throw Invalid("registration");
        return Normalize(registration, provider, key, metadata, validator);
    }

    public PushSubscriptionRegistration Normalize(
        PushSubscriptionRegistration registration, string provider, string key, Dictionary<string, string?>? metadata
    ) {
        var validator = services.GetKeyedService<IPushRegistrationValidator>(provider) ?? throw Invalid("provider");
        return Normalize(registration, provider, key, metadata, validator);
    }

    private PushSubscriptionRegistration Normalize(PushSubscriptionRegistration registration, string provider, string key,
                                                   Dictionary<string, string?>? metadata, IPushRegistrationValidator validator) {
        if (registration.Binding is not { } material) throw Invalid("registration.binding");
        Validate(provider, key, material, metadata, validator);
        return registration with {
            Channels = NormalizeMembers(registration.Channels, "channels"),
            Topics   = NormalizeMembers(registration.Topics, "topics"),
        };
    }

    public void Validate(string provider, string key, PushBindingMaterial material, Dictionary<string, string?>? metadata) {
        var validator = services.GetKeyedService<IPushRegistrationValidator>(provider) ?? throw Invalid("provider");
        Validate(provider, key, material, metadata, validator);
    }

    public void ValidateState(string state) {
        if (Encoding.UTF8.GetByteCount(state) > options.Value.MaxStateBytes) throw Invalid("state");
    }

    public string[] NormalizeMembers(string[]? members, string field) {
        if (members is not { Length: > 0 }) return [];

        var limits = options.Value;
        var unique = new HashSet<string>(StringComparer.Ordinal);
        var values = new List<string>(Math.Min(members.Length, Math.Max(0, limits.MaxMembers)));
        foreach (var member in members) {
            if (!unique.Add(member)) continue;
            if (unique.Count > limits.MaxMembers) throw Invalid(field);
            values.Add(member);
        }

        var result = values.ToArray();
        ValidateCollection(result, field);
        return result;
    }

    public void ValidateMember(string member, string field, bool enforceLength = true) {
        if (string.IsNullOrWhiteSpace(member) || (enforceLength && member.Length > options.Value.MaxIdentifierLength)
         || member.Any(char.IsControl)) {
            throw Invalid(field);
        }
    }

    public void ValidateCollection(string[] members, string field) {
        if (members.Length == 0) return;

        if (members.Length > options.Value.MaxMembers) throw Invalid(field);
        foreach (var member in members) ValidateMember(member, field);
    }

    public ValueTask AuthorizeMembershipAsync(
        ClaimsPrincipal? principal, string owner, string provider, string[] channels, string[] topics, CancellationToken ct
    ) {
        if (channels.Length == 0 && topics.Length == 0) return ValueTask.CompletedTask;

        var policy = services.GetService<IPushSubscriptionMembershipPolicy>() ?? throw new PermissionDeniedException();
        return policy.AuthorizeJoinAsync(principal, owner, provider, channels, topics, ct);
    }

    private void Validate(string provider, string key, PushBindingMaterial material, Dictionary<string, string?>? metadata,
                          IPushRegistrationValidator validator) {
        if (key.Length is 0 or > 128 || key.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.'))) {
            throw Invalid("provider_key");
        }
        if (string.IsNullOrWhiteSpace(material.Address)) {
            throw Invalid("registration.binding");
        }
        if (metadata is { Count: > 0 }) {
            var prefix = provider + ".";
            if (metadata.Count > 16 || metadata.Any(pair => pair.Key.Length > 64 || pair.Key.Length <= prefix.Length
             || !pair.Key.StartsWith(prefix, StringComparison.Ordinal) || pair.Value is { Length: > 128 })) {
                throw Invalid("metadata");
            }
        }
        validator.Validate(key, material, metadata);
    }

    public static bool SameMetadata(Dictionary<string, string?>? left, Dictionary<string, string?>? right) =>
        (left?.Count ?? 0) == (right?.Count ?? 0) && (left is null || left.All(pair =>
            right is not null && right.TryGetValue(pair.Key, out var value) && StringComparer.Ordinal.Equals(pair.Value, value)));

    public static bool SameMembers(string[]? left, string[]? right) {
        if ((left?.Length ?? 0) != (right?.Length ?? 0)) return false;
        return left is not { Length: > 0 } || right is not null && left.All(member => right.Contains(member, StringComparer.Ordinal));
    }

    internal static InvalidArgumentException Invalid(string field) =>
        new(args: new Dictionary<string, string?> { ["field"] = field });
}
