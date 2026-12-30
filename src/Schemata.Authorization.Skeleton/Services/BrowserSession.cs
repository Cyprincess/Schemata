namespace Schemata.Authorization.Skeleton.Services;

/// <summary>Originating HTTP browser context; the mirror is absent when the host cannot apply mirror effects.</summary>
public sealed record BrowserSession(BrowserMirrorEvidence? Mirror);

/// <summary>
///     Low-trust browser session mirror evidence read from the originating HTTP request cookies.
///     A configured mirror can be empty; it never constitutes a verified host ticket or logout authority on its own.
/// </summary>
public sealed record BrowserMirrorEvidence(string? SessionId, string? Subject, string? State);

/// <summary>
///     Minimal host-ticket evidence projected only after verifying the originating HTTP host's
///     configured tenant application authentication scheme.
/// </summary>
public sealed record HostTicketEvidence(string? Subject, string? SessionId);

/// <summary>Authorized browser session side effect emitted by an authorization endpoint execution.</summary>
public enum BrowserSessionOperationKind
{
    Persist,
    Clear,
    SetState,
}

/// <summary>Ordered browser session operation to apply on the originating HTTP host.</summary>
public sealed record BrowserSessionOperation(
    BrowserSessionOperationKind Kind,
    string?                     SessionId       = null,
    string?                     Subject         = null,
    string?                     State           = null,
    bool                        ClearHostTicket = false
);

/// <summary>Browser evidence and ordered effects for one endpoint execution.</summary>
public interface IBrowserSessionContext
{
    HostTicketEvidence? HostTicket { get; }

    /// <summary>Request-local mirror operations, available only when the originating host can apply them.</summary>
    IBrowserSessionMirror? Mirror { get; }

    void RecordClearHostTicket(string? sessionId, string? subject);
}

/// <summary>Browser mirror state and effects for one endpoint execution.</summary>
public interface IBrowserSessionMirror
{
    (string? Sid, string? Subject) Read();

    string GetOrCreateState();

    void Persist(string sessionId, string? subject);

    void Clear(string? sessionId, string? subject);
}
