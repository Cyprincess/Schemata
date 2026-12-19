using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Schemata.Entity.Repository;

namespace Schemata.Entity.EntityFrameworkCore;

internal sealed class EfCoreOriginalTracker : IDisposable
{
    private readonly ChangeTracker _tracker;
    private readonly IOriginalStateCapturePolicy _policy;
    private readonly Dictionary<object, (PropertyValues Values, object? Query)> _admissions = new(ReferenceEqualityComparer.Instance);

    public EfCoreOriginalTracker(DbContext context, IOriginalStateCapturePolicy policy) {
        _policy = policy;
        _tracker = context.ChangeTracker;
        _tracker.Tracked += OnTracked;
        _tracker.StateChanged += OnStateChanged;
    }

    public IQueryable<TEntity>? FindAdmission<TEntity>(DbContext context, TEntity entity)
        where TEntity : class {
        if (!_admissions.TryGetValue(entity, out var admission)) {
            return null;
        }

        var entry = context.Entry(entity);
        if (entry.State != EntityState.Added || entry.Metadata.FindPrimaryKey() is not { } key) {
            return null;
        }

        foreach (var property in key.Properties) {
            if (property.PropertyInfo is not { } info
             || !Equals(admission.Values[property], info.GetValue(entity))
             || !Equals(admission.Values[property], entry.Property(property.Name).CurrentValue)) {
                return null;
            }
        }

        if (admission.Query is null) {
            var query = new[] { (TEntity)admission.Values.ToObject() }.AsQueryable();
            _admissions[entity] = (admission.Values, query);
            return query;
        }

        return (IQueryable<TEntity>)admission.Query;
    }

    private void OnTracked(object? sender, EntityTrackedEventArgs e) {
        if (e.Entry.State == EntityState.Added) {
            Capture(e.Entry);
        }
    }

    private void OnStateChanged(object? sender, EntityStateChangedEventArgs e) {
        if (e.NewState == EntityState.Added) {
            Capture(e.Entry);
        } else if (e.OldState == EntityState.Added) {
            _admissions.Remove(e.Entry.Entity);
        }
    }

    private void Capture(EntityEntry entry) {
        if (_policy.ShouldCapture(entry.Metadata.ClrType)) {
            _admissions[entry.Entity] = (entry.CurrentValues.Clone(), null);
        }
    }

    public void Dispose() {
        _tracker.Tracked -= OnTracked;
        _tracker.StateChanged -= OnStateChanged;
        _admissions.Clear();
    }
}
