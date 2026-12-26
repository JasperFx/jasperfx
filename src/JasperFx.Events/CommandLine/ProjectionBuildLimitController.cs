using JasperFx.Core;
using JasperFx.Events.Daemon;

namespace JasperFx.Events.CommandLine;

/// <summary>
/// <c>projections limits</c> (marten#6420): show or change how many shards build a new version of a projection at the same
/// time. The running nodes follow by themselves.
/// </summary>
public class ProjectionBuildLimitController
{
    private readonly IReadOnlyList<IEventStore> _stores;
    private readonly IProjectionRolloutView _view;

    public ProjectionBuildLimitController(IReadOnlyList<IEventStore> stores, IProjectionRolloutView view)
    {
        _stores = stores;
        _view = view;
    }

    public async Task<bool> ExecuteAsync(ProjectionInput input, CancellationToken token = default)
    {
        if (input.TenantFlag.IsNotEmpty() || input.DatabaseFlag.IsNotEmpty() || input.ProjectionFlag.IsNotEmpty())
        {
            _view.WriteError(
                "The limits are for the whole event store, so a projection, --tenant and --database don't apply.");
            return false;
        }

        if (input.ResetFlag && (input.PerDatabaseFlag.HasValue || input.PerServerFlag.HasValue))
        {
            _view.WriteError("Use --reset on its own, or set limits with --per-database and --per-server.");
            return false;
        }

        if (input.PerDatabaseFlag < 0 || input.PerServerFlag < 0)
        {
            _view.WriteError("A limit is 0 (no limit) or more.");
            return false;
        }

        var stores = _stores.Where(x => x.ProjectionBuildSlots != null);
        if (_stores.Count > 1 && input.StoreFlag.IsNotEmpty())
        {
            stores = stores.Where(x => ProjectionSelection.MatchesStore(x.Subject, input.StoreFlag));
        }

        var selected = stores.ToArray();
        if (selected.Length == 0)
        {
            _view.WriteError("No event store in this application matches and can store these limits.");
            return false;
        }

        foreach (var store in selected)
        {
            var limits = await store.ProjectionBuildSlots!.FetchLimitsAsync(token).ConfigureAwait(false);
            if (input.ResetFlag || input.PerDatabaseFlag.HasValue || input.PerServerFlag.HasValue)
            {
                limits = input.ResetFlag
                    ? new ProjectionBuildLimits(null, null)
                    : new ProjectionBuildLimits(input.PerDatabaseFlag ?? limits.PerDatabase,
                        input.PerServerFlag ?? limits.PerDatabaseServer);
                await store.ProjectionBuildSlots.SetLimitsAsync(limits, token).ConfigureAwait(false);
            }

            _view.WriteMessage(
                $"{store.Subject}: per database {describe(limits.PerDatabase)}, per database server {describe(limits.PerDatabaseServer)}.");
        }

        return true;
    }

    private static string describe(int? limit) => limit switch
    {
        null => "as configured in the application",
        0 => "no limit",
        _ => limit.Value.ToString()
    };
}
