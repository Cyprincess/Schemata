using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Schemata.Abstractions.Entities;
using Schemata.Abstractions.Resource;

namespace Schemata.Push.Skeleton.Entities;

/// <summary>
///     One delivery endpoint associated with an owner identified by a canonical resource name.
/// </summary>
[Table("SchemataPushSubscriptions")]
[CanonicalName("pushSubscriptions/{push_subscription}")]
[PrimaryKey(nameof(Uid))]
[Index(nameof(Owner), nameof(Provider), nameof(ProviderKey))]
public class SchemataPushSubscription : IIdentifier, ICanonicalName, IOwnable, IConcurrency, IDescriptive,
                                        ISoftDelete, ITimestamp
{
    private string[]? _channels = [];
    private string[]? _topics   = [];

    /// <summary>The transport that owns this endpoint (e.g. <c>fcm</c>, <c>apns</c>, <c>webhook</c>).</summary>
    public virtual string? Provider { get; set; }

    /// <summary>A stable, non-sensitive identity scoped to the owner and provider.</summary>
    public virtual string? ProviderKey { get; set; }

    /// <summary>
    ///     Binding version minted on creation and rotated whenever binding identity fields change
    ///     or a soft-deleted subscription is restored. Maintained exclusively by repository advisors.
    /// </summary>
    public virtual Guid BindingVersion { get; set; }

    /// <summary>Administrative delivery pause, independent of protocol consent or backoff.</summary>
    public virtual bool Paused { get; set; }

    /// <summary>Non-sensitive metadata accepted by the provider at registration.</summary>
    public virtual Dictionary<string, string?>? Metadata { get; set; }

    /// <summary>Explicit channel memberships of this endpoint.</summary>
    public virtual string[] Channels {
        get => _channels ?? [];
        set => _channels = value;
    }

    /// <summary>Explicit topic memberships of this endpoint.</summary>
    public virtual string[] Topics {
        get => _topics ?? [];
        set => _topics = value;
    }

    /// <summary>Protected transport address and credentials for the current binding.</summary>
    [JsonIgnore]
    public virtual string? ProtectedBinding { get; set; }

    /// <summary>Protected protocol runtime state for the current binding.</summary>
    [JsonIgnore]
    public virtual string? ProtectedState { get; set; }

    #region ICanonicalName Members

    public virtual string? Name { get; set; }

    public virtual string? CanonicalName { get; set; }

    #endregion

    #region IConcurrency Members

    [ConcurrencyCheck]
    public virtual Guid Timestamp { get; set; }

    #endregion

    #region IDescriptive Members

    public virtual string? DisplayName { get; set; }

    public virtual Dictionary<string, string?>? DisplayNames { get; set; }

    public virtual string? Description { get; set; }

    public virtual Dictionary<string, string?>? Descriptions { get; set; }

    #endregion

    #region IIdentifier Members

    public virtual Guid Uid { get; set; }

    #endregion

    #region IOwnable Members

    [ResourceReference]
    public virtual string? Owner { get; set; }

    #endregion

    #region ISoftDelete Members

    public virtual DateTime? DeleteTime { get; set; }

    public virtual DateTime? PurgeTime { get; set; }

    #endregion

    #region ITimestamp Members

    public virtual DateTime? CreateTime { get; set; }

    public virtual DateTime? UpdateTime { get; set; }

    #endregion
}
