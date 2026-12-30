#nullable enable

using System;

namespace Schemata.Tenancy.Skeleton;

/// <summary>Indicates that a provider acquisition lost its catalog snapshot to invalidation.</summary>
public sealed class TenantProviderInvalidatedException() : InvalidOperationException("The tenant provider snapshot was invalidated during acquisition.");
