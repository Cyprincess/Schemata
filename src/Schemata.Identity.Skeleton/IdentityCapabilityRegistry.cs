using System;
using System.Collections.Generic;

namespace Schemata.Identity.Skeleton;

public sealed class IdentityCapabilityRegistry
{
    private readonly HashSet<string> _capabilities = new(StringComparer.Ordinal);

    public void Enable(string capability) {
        ArgumentException.ThrowIfNullOrWhiteSpace(capability);
        _capabilities.Add(capability);
    }

    public bool Has(string capability) => _capabilities.Contains(capability);
}

public static class IdentityCapabilities
{
    public const string Register      = "register";
    public const string Confirm       = "confirm";
    public const string Code          = "code";
    public const string Forgot        = "forgot";
    public const string Reset         = "reset";
    public const string Email         = "email";
    public const string Phone         = "phone";
    public const string Password      = "password";
    public const string Authenticator = "authenticator";
    public const string Enroll        = "enroll";
    public const string Downgrade     = "downgrade";
}
