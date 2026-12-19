using System;

namespace Schemata.Authorization.Skeleton.Services;

/// <summary>Binds a protected endpoint to its access token audience and step-up policy target.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true)]
public sealed class ResourceAudienceAttribute(string audience) : Attribute
{
    /// <summary>The exact audience identifier expected by this endpoint.</summary>
    public string Audience { get; } = audience;
}
