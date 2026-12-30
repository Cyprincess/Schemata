using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Schemata.Abstractions.Entities;

namespace Schemata.Event.Foundation.Entities;

/// <summary>Durable dynamic event subscription row queried by <see cref="Runtime.RepositoryEventSubscriptionSource" />.</summary>
[Table("SchemataEventSubscriptions")]
[PrimaryKey(nameof(Uid))]
[CanonicalName("event-subscriptions/{event_subscription}")]
[Index(nameof(SubscriptionId))]
[Index(nameof(EventType))]
public class SchemataEventSubscription : IIdentifier, ICanonicalName, IConcurrency, ITimestamp
{
    /// <summary>Wire-format event name matched by this subscription.</summary>
    public virtual string EventType { get; set; } = null!; // EF Core materializes this required column.

    /// <summary>Dynamic subscription kind identifying the handler family that owns this row.</summary>
    public virtual string Kind { get; set; } = null!; // EF Core materializes this required column.

    /// <summary>Optional workflow or target element identifier.</summary>
    public virtual string? Element { get; set; }

    /// <summary>
    ///     Optional business correlation filter. When set, the subscription matches only events whose
    ///     <see cref="Schemata.Event.Skeleton.EventContext.Correlation" /> metadata contains every pair here (ordinal
    ///     comparison); a null or empty filter matches every event of <see cref="EventType" />.
    /// </summary>
    public virtual Dictionary<string, string>? CorrelationFilter { get; set; }

    /// <summary>Subscription target identifier consumed by the delivering handler.</summary>
    public virtual string Target { get; set; } = null!; // EF Core materializes this required column.

    /// <summary>Canonical name of the token targeted by a message subscription.</summary>
    public virtual string? Token { get; set; }

    /// <summary>Stable subscription identifier used by the owning component.</summary>
    public virtual string SubscriptionId { get; set; } = null!; // EF Core materializes this required column.

    #region ICanonicalName Members

    public virtual string? Name { get; set; }

    public virtual string? CanonicalName { get; set; }

    #endregion

    #region IConcurrency Members

    [ConcurrencyCheck]
    public virtual Guid Timestamp { get; set; }

    #endregion

    #region IIdentifier Members

    public virtual Guid Uid { get; set; }

    #endregion

    #region ITimestamp Members

    public virtual DateTime? CreateTime { get; set; }

    public virtual DateTime? UpdateTime { get; set; }

    #endregion
}
