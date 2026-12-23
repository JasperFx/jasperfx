using JasperFx.Core;
using JasperFx.Events.Projections;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

/// <summary>
/// The rollout state of one projection version in one event store (marten#6420).
/// </summary>
/// <param name="Store">The event store's subject.</param>
/// <param name="Rollout">The version and its state.</param>
public record ProjectionRolloutRow(Uri Store, ProjectionRollout Rollout);

/// <summary>
/// What the release and rollouts actions write to the operator. Split out so the actions can be tested.
/// </summary>
public interface IProjectionRolloutView
{
    void WriteRollouts(IReadOnlyList<ProjectionRolloutRow> rows);
    void WriteMessage(string message);
    void WriteError(string message);
}

/// <summary>
/// <c>projections release</c> and <c>projections rollouts</c> (marten#6420): release a projection version that was
/// registered with <see cref="AsyncOptions.StartWhenReleased" />, and see which versions are held. Both go through
/// <see cref="ProjectionRollouts" />, so they do the same as releasing from code. No daemon is started: the running
/// application picks the release up.
/// </summary>
/// <remarks>
/// Releasing a version that is not held succeeds and changes nothing, so a schedule can call it. A name or version
/// this application does not register is an error, because the release would never have an effect.
/// </remarks>
public class ProjectionRolloutController
{
    private readonly IReadOnlyList<IEventStore> _stores;
    private readonly IProjectionRolloutView _view;

    public ProjectionRolloutController(IReadOnlyList<IEventStore> stores, IProjectionRolloutView view)
    {
        _stores = stores;
        _view = view;
    }

    public async Task<bool> ExecuteAsync(ProjectionInput input, CancellationToken token = default)
    {
        if (input.TenantFlag.IsNotEmpty() || input.DatabaseFlag.IsNotEmpty())
        {
            _view.WriteError("A projection version is released for the whole event store, so --tenant and --database don't apply.");
            return false;
        }

        var stores = _stores.Where(x => x.ProjectionRollouts != null);
        if (_stores.Count > 1 && input.StoreFlag.IsNotEmpty())
        {
            stores = stores.Where(x => ProjectionSelection.MatchesStore(x.Subject, input.StoreFlag));
        }

        var selected = stores.ToArray();
        if (selected.Length == 0)
        {
            _view.WriteError("No event store in this application matches and supports StartWhenReleased().");
            return false;
        }

        return input.Action == ProjectionAction.release
            ? await releaseAsync(selected, input, token).ConfigureAwait(false)
            : await listAsync(selected, input, token).ConfigureAwait(false);
    }

    private async Task<bool> listAsync(IReadOnlyList<IEventStore> stores, ProjectionInput input,
        CancellationToken token)
    {
        var rows = new List<ProjectionRolloutRow>();
        foreach (var store in stores)
        {
            var rollouts = await store.ProjectionRollouts!.AllAsync(token).ConfigureAwait(false);
            rows.AddRange(rollouts
                .Where(x => input.ProjectionFlag.IsEmpty() || x.ProjectionName.EqualsIgnoreCase(input.ProjectionFlag))
                .Where(x => input.VersionFlag == null || x.Version == input.VersionFlag)
                .Select(x => new ProjectionRolloutRow(store.Subject, x)));
        }

        if (rows.Count == 0)
        {
            _view.WriteMessage("No projection or subscription is registered with StartWhenReleased().");
        }
        else
        {
            _view.WriteRollouts(rows);
        }

        return true;
    }

    private async Task<bool> releaseAsync(IReadOnlyList<IEventStore> stores, ProjectionInput input,
        CancellationToken token)
    {
        if (input.ProjectionFlag.IsEmpty())
        {
            _view.WriteError("Name the projection to release: projections release <name> [--version <version>].");
            return false;
        }

        var name = input.ProjectionFlag!;

        // With several stores, the ones that don't know the projection are not the ones that were meant
        var owners = stores.Where(store => store.RegisteredShardNames(includeCompositeMembers: true)
                .Any(x => x.CompositeParentName == null && x.Name.EqualsIgnoreCase(name)))
            .ToArray();

        foreach (var store in owners.Length == 0 ? stores : owners)
        {
            try
            {
                var released = await store.ProjectionRollouts!.ReleaseAsync(name, input.VersionFlag, token)
                    .ConfigureAwait(false);

                _view.WriteMessage(released
                    ? $"Released {name} in {store.Subject}. Running applications start it by themselves."
                    : $"{name} is not held in {store.Subject}, so there is nothing to release.");
            }
            catch (ArgumentException e)
            {
                _view.WriteError(e.Message);
                return false;
            }
        }

        return true;
    }
}

internal class ProjectionRolloutView : IProjectionRolloutView
{
    public void WriteRollouts(IReadOnlyList<ProjectionRolloutRow> rows)
    {
        var table = new Table();
        table.AddColumn("Store");
        table.AddColumn("Projection");
        table.AddColumn(new TableColumn("Version").RightAligned());
        table.AddColumn("State");
        table.AddColumn("Since");

        foreach (var (store, rollout) in rows)
        {
            table.AddRow(Markup.Escape(store.ToString()), Markup.Escape(rollout.ProjectionName),
                rollout.Version.ToString(), rollout.State.ToString(), rollout.LastUpdated?.ToString("u") ?? "");
        }

        AnsiConsole.Write(table);
    }

    public void WriteMessage(string message) => AnsiConsole.MarkupLine(Markup.Escape(message));

    public void WriteError(string message) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(message)}[/]");
}
