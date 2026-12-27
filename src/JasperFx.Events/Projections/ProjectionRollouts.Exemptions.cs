using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

// marten#6420: one tenant that can't be built would keep a new version from taking over for all the others. Somebody can
// decide to go on without it. That only takes it out of the count: its shard still has one version with the side effects,
// which moves when the new version is as far, or when nothing runs the prior version any more.
public sealed partial class ProjectionRollouts
{
    // How far the exempt tenants are that run in this process
    private readonly ConcurrentDictionary<(VersionKey Key, string Tenant), ExemptTenant> _exemptTenants = new();

    private sealed record ExemptTenant(string Database, long Behind, bool HasCaughtUp);

    /// <summary>
    ///     Let a version take over without waiting for one tenant or one database, for example because it keeps failing
    ///     there. Nothing changes for that tenant as long as the prior version is served. A release that serves the new
    ///     version gives its readers what was built so far. Its side effects are still performed once: the new version does
    ///     them from where the prior version stopped.
    /// </summary>
    /// <param name="projectionName">The projection name, without its version.</param>
    /// <param name="version">The version that is being built.</param>
    /// <param name="tenantId">
    ///     The tenant, for a projection that has a shard for each tenant. The exemption of a tenant ends by itself when the new
    ///     version has caught up for it.
    /// </param>
    /// <param name="database">The identifier of the database, when it is about a whole database. One of the two.</param>
    /// <param name="token">Cancels the call.</param>
    /// <returns>False when it was exempt already.</returns>
    /// <exception cref="InvalidOperationException">This version is not being built.</exception>
    public async Task<bool> ExemptAsync(string projectionName, uint version, string? tenantId, string? database,
        CancellationToken token = default)
    {
        var key = await findExemptionKeyAsync(projectionName, version, tenantId, database, token).ConfigureAwait(false);
        if (_snapshot.StateOf(key) is not { PriorVersion: not null } stored || ProjectionRollout.ParseState(stored.State) is
                ProjectionRolloutState.Held or ProjectionRolloutState.Retired)
        {
            throw new InvalidOperationException(
                $"Version {version} of '{key.Name}' is not being built next to a prior version, so it waits for nothing.");
        }

        if (database != null && (await _databases().ConfigureAwait(false)).All(x => x.Identifier != database))
        {
            throw new InvalidOperationException($"This event store has no database '{database}'.");
        }

        var isNew = await _storage.TryChangeStateAsync(exemptionOf(key, tenantId, database), null, token).ConfigureAwait(false);
        await readAsync(token).ConfigureAwait(false);
        return isNew;
    }

    /// <summary>
    ///     Wait for a tenant or a database again. A version that has taken over everywhere else goes back to
    ///     <see cref="ProjectionRolloutState.CaughtUp" /> or <see cref="ProjectionRolloutState.Building" /> then.
    /// </summary>
    /// <returns>False when it was not exempt.</returns>
    public async Task<bool> EndExemptionAsync(string projectionName, uint version, string? tenantId, string? database,
        CancellationToken token = default)
    {
        var key = await findExemptionKeyAsync(projectionName, version, tenantId, database, token).ConfigureAwait(false);
        var record = exemptionOf(key, tenantId, database);
        if (_snapshot.ExemptionsOf(key).All(x => x.Scope != record.Scope)) return false;

        await _storage.DeleteAsync([record], token).ConfigureAwait(false);
        await readAsync(token).ConfigureAwait(false);
        return true;
    }

    private async Task<VersionKey> findExemptionKeyAsync(string projectionName, uint version, string? tenantId,
        string? database, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectionName);
        if (tenantId.IsEmpty() == database.IsEmpty())
        {
            throw new ArgumentException("Name either a tenant or a database");
        }

        var key = new VersionKey(findRegistered(projectionName, null)[0].Name, version);
        await readAsync(token).ConfigureAwait(false);
        return key;
    }

    private static ProjectionRolloutRecord exemptionOf(VersionKey key, string? tenantId, string? database)
        => new(key.Name, key.Version, ProjectionRolloutRecord.ExemptionScope(tenantId, database), ProjectionRolloutRecord.Exempt);

    /// <summary>
    ///     Whether the version takes over without waiting for this tenant, as far as this process knows.
    /// </summary>
    internal bool IsExempt(string projectionName, uint version, string? tenantId)
        => tenantId != null && _snapshot.ExemptionsOf(new VersionKey(projectionName, version)).Any(x => x.ExemptTenant == tenantId);

    private bool isExemptDatabase(VersionKey key, string database)
        => _snapshot.ExemptionsOf(key).Any(x => x.ExemptDatabase == database);

    /// <summary>
    ///     How far an exempt tenant is, from the daemon that runs it.
    /// </summary>
    internal void ReportExemptTenant(string projectionName, uint version, string tenantId, string database, long behind,
        bool hasCaughtUp)
        => _exemptTenants[(new VersionKey(projectionName, version), tenantId)] = new ExemptTenant(database, behind, hasCaughtUp);

    // Never brings back an exemption that somebody ended
    private async Task writeExemptTenantsAsync(bool heartbeat, CancellationToken token)
    {
        foreach (var entry in _exemptTenants.ToArray())
        {
            var ((key, tenant), report) = entry;
            if (_snapshot.ExemptionsOf(key).FirstOrDefault(x => x.ExemptTenant == tenant) is not { } stored)
            {
                _exemptTenants.TryRemove((key, tenant), out _);
            }
            else if (report.HasCaughtUp)
            {
                await _storage.DeleteAsync([stored], token).ConfigureAwait(false);
                _exemptTenants.TryRemove((key, tenant), out _);
                _logger.LogInformation("Version {Version} of {Projection} has caught up for tenant {Tenant}, which was exempt until now",
                    key.Version, key.Name, tenant);
            }
            else if (heartbeat || stored.Behind == null)
            {
                await _storage.TryChangeStateAsync(stored with { Behind = report.Behind, Detail = report.Database },
                    ProjectionRolloutRecord.Exempt, token).ConfigureAwait(false);

                // Said once, because the tenant may run on another node by now
                _exemptTenants.TryRemove(entry);
            }
        }
    }

    private IReadOnlyList<ProjectionRolloutExemption> exemptionsOf(VersionKey key)
    {
        var reports = _snapshot.ReportsOf(key);
        return _snapshot.ExemptionsOf(key).Select(x => new ProjectionRolloutExemption(x.ExemptTenant,
                x.ExemptDatabase ?? x.Detail,
                x.ExemptDatabase == null ? x.Behind : reports.FirstOrDefault(y => y.Database == x.ExemptDatabase)?.Behind,
                x.StateSince))
            .OrderByDescending(x => x.Behind ?? long.MaxValue).ToArray();
    }

    // Who reads the version that this process serves should know that it is not complete for everybody
    private void warnAboutExemptions()
    {
        foreach (var name in registered().Select(x => x.Name).Distinct())
        {
            if (ServedVersionOf(name) is not { } version) continue;

            foreach (var exemption in exemptionsOf(new VersionKey(name, version)))
            {
                _logger.LogWarning(
                    "Version {Version} of {Projection} is served, but is not complete for {TenantOrDatabase}, which was exempt when it took over",
                    version, name, exemption.TenantId ?? exemption.Database);
            }
        }
    }
}
