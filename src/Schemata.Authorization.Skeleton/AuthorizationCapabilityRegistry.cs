using System;
using System.Collections.Generic;

namespace Schemata.Authorization.Skeleton;

public sealed class AuthorizationCapabilityRegistry
{
    private readonly HashSet<string> _capabilities = new(StringComparer.Ordinal);

    public void Enable(string capability) {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        _capabilities.Add(capability);
    }

    public bool Has(string capability) => _capabilities.Contains(capability);
}

public static class AuthorizationCapabilities
{
    public const string Authorize       = "authorize";
    public const string CheckSession    = "check_session";
    public const string Device          = "device";
    public const string EndSession      = "end_session";
    public const string Interact        = "interact";
    public const string Introspect      = "introspect";
    public const string Par             = "par";
    public const string Profile         = "profile";
    public const string Revoke          = "revoke";
    public const string Token           = "token";
    public const string Register        = "register";
    public const string RegisterReplace = "register_replace";
    public const string RegisterDelete  = "register_delete";
}
