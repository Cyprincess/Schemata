using System;
using System.Threading;
using System.Threading.Tasks;
using Schemata.Entity.Repository;
using Schemata.Push.Skeleton.Entities;
using Schemata.Push.Skeleton.Models;

namespace Schemata.Push.Foundation;

internal sealed class PushSubscriptionScope<TSubscription> : IOwnerResolver<TSubscription>
    where TSubscription : SchemataPushSubscription
{
    private sealed record Enrollment(TSubscription Subscription, PushBindingMaterial Binding);

    private string?     _owner;
    private Enrollment? _enrollment;

    public ValueTask<string?> ResolveAsync(CancellationToken ct) => new(_owner);

    public async Task<T> ForOwnerAsync<T>(string owner, Func<Task<T>> run) {
        var prior = _owner;
        _owner = owner;
        try {
            return await run();
        } finally {
            _owner = prior;
        }
    }

    public async Task<T> EnrollAsync<T>(TSubscription row, PushBindingMaterial binding, Func<Task<T>> run) {
        var prior = _enrollment;
        _enrollment = new(row, binding);
        try {
            return await run();
        } finally {
            _enrollment = prior;
        }
    }

    public PushBindingMaterial? GetEnrollment(TSubscription row) =>
        _enrollment is { } draft && ReferenceEquals(row, draft.Subscription) ? draft.Binding : null;
}
