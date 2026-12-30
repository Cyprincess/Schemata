using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Push.Skeleton;
using Schemata.Push.Skeleton.Entities;

namespace Schemata.Push.Foundation;

internal enum PushBindingPermission
{
    Pending,
    Granted,
    Paused,
}

internal sealed record PushBindingChallenge(Guid Id, DateTimeOffset ExpiresAt, bool AwaitingCallback = false,
                                            bool CallbackReceived = false, int? CallbackRate = null);

internal sealed record PushBindingState(
    PushBindingPermission Permission = PushBindingPermission.Pending,
    Guid Revision = default,
    DateTimeOffset? NotBefore = null,
    PushBindingChallenge? Challenge = null,
    int? AllowedRate = null,
    DateTimeOffset? WindowStart = null,
    int Used = 0,
    Guid? VerifiedKeyRevision = null
);

internal sealed class PushBindingStateStore(
    PushBindingProtection                                            protection,
    PushRegistration                                                 registration,
    Func<SchemataPushSubscription, string, CancellationToken, ValueTask<bool>> writeAsync,
    Func<string, Func<Task<object?>>, Task<object?>>                 forOwnerAsync
)
{
    internal const int MaxConflictAttempts = 8;
    internal static readonly TimeSpan SettlementTimeout = TimeSpan.FromSeconds(5);
    private static readonly PushBindingState Initial = new();

    public PushBindingState Read(SchemataPushSubscription row) => protection.ReadState(row) is { } payload
        ? JsonSerializer.Deserialize<PushBindingState>(payload) ?? throw new InvalidOperationException("Invalid push binding state.")
        : Initial;

    public ValueTask<bool> WriteAsync(SchemataPushSubscription row, PushBindingState state, CancellationToken ct) {
        var payload = JsonSerializer.Serialize(state);
        registration.ValidateState(payload);
        return writeAsync(row, protection.ProtectState(row, payload), ct);
    }

    public async Task<T> ForOwnerAsync<T>(string owner, Func<Task<T>> run) =>
        (T)(await forOwnerAsync(owner, async () => await run()))!;

    public static PushNotSent? CheckPause(PushBindingState state, DateTimeOffset now, string finiteReason) =>
        state.NotBefore is { } due && due > now ? new(TransportStatus.TransientFailure, finiteReason, retryAt: due) : null;

    public static PushBindingState MergePause(PushBindingState state, DateTimeOffset? lowerBound) =>
        lowerBound is { } bound && !(state.NotBefore >= bound) ? state with { NotBefore = bound } : state;

    public static PushBindingState? Reserve(PushBindingState state, int rate, DateTimeOffset now, out DateTimeOffset? availableAt) {
        var start = state.WindowStart;
        var used = state.Used;
        if (start is null || now - start.Value >= TimeSpan.FromMinutes(1)) {
            start = now;
            used = 0;
        }
        if (used >= rate) {
            availableAt = start.Value + TimeSpan.FromMinutes(1);
            return null;
        }
        availableAt = null;
        return state with { WindowStart = start, Used = used + 1 };
    }
}
