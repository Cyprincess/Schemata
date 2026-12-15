using System;

namespace Schemata.Messaging.Skeleton.Runtime;

/// <summary>
///     Captures the root <see cref="IServiceProvider" /> injected into DI singletons so runtime helpers
///     can distinguish a singleton-injected root scope from an active child request/handler scope.
/// </summary>
internal sealed class MessageScopeRoot(IServiceProvider root)
{
    public IServiceProvider Root { get; } = root;
}

internal sealed record MessageScopeIdentity(IServiceProvider Provider);
