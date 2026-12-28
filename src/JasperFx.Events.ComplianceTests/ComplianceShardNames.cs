using System;
using JasperFx.Events.Projections;

namespace JasperFx.Events.ComplianceTests;

/// <summary>
/// Matches the shard a fact registered against the shard names a running daemon reports.
/// </summary>
/// <remarks>
/// jasperfx#1553. A store reports one <see cref="ShardName" /> per registration, but a tenant-partitioned store runs that
/// shard once per tenant, as <c>Name:ShardKey:tenant</c>. A fact that waits for the registered identity alone can never
/// see it there, so it waits through <see cref="RunsAs" /> instead.
/// </remarks>
public static class ComplianceShardNames
{
    /// <summary>
    /// True when <paramref name="observedShardName" /> is <paramref name="registered" /> itself or, if
    /// <paramref name="registered" /> is store-wide, one tenant's partition of it.
    /// </summary>
    /// <param name="observedShardName">A shard identity as the daemon reports it, e.g. <c>ShardState.ShardName</c>.</param>
    /// <param name="registered">The shard the store registered.</param>
    public static bool RunsAs(string? observedShardName, ShardName registered)
    {
        ArgumentNullException.ThrowIfNull(registered);

        if (string.IsNullOrEmpty(observedShardName)) return false;
        if (observedShardName == registered.Identity) return true;

        // Only a store-wide shard has tenant partitions; one tenant's shard is never another tenant's.
        if (registered.TenantId != null) return false;

        return ShardName.TryParse(observedShardName, out var observed)
               && observed!.TenantId != null
               && !observed.IsHighWaterMark
               && observed.Name == registered.Name
               && observed.ShardKey == registered.ShardKey
               && observed.Version == registered.Version;
    }
}
