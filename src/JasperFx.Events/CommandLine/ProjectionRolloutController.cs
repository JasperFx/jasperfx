using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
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
/// A projection whose versions in this application don't follow up what is served here, or that goes back to a version
/// that is behind (marten#6420).
/// </summary>
public record ProjectionRolloutConflict(Uri Store, string Projection, uint Version, uint? PriorVersion, uint ServedVersion, string Message);

/// <summary>
/// What <c>projections rollouts --json</c> writes (marten#6420).
/// </summary>
/// <param name="Rollouts">Every version that waits for a release or keeps a prior version.</param>
/// <param name="Conflicts">Why this application would refuse to start here, or would serve old documents. Null when that was not asked.</param>
public record ProjectionRolloutReport(IReadOnlyList<ProjectionRolloutRow> Rollouts, IReadOnlyList<ProjectionRolloutConflict>? Conflicts);

/// <summary>
/// What the release, abandon and rollouts actions write to the operator. Split out so the actions can be tested.
/// </summary>
public interface IProjectionRolloutView
{
    void WriteRollouts(IReadOnlyList<ProjectionRolloutRow> rows);

    /// <summary>Everything the rollouts action found, for a script. Nothing else is written to the standard output.</summary>
    void WriteReport(ProjectionRolloutReport report)
        => throw new NotSupportedException($"{GetType().Name} can't write a report for a script");

    void WriteMessage(string message);
    void WriteError(string message);
}

/// <summary>
/// <c>projections release</c>, <c>projections abandon</c> and <c>projections rollouts</c> (marten#6420): release a
/// projection version that was registered with <see cref="AsyncOptions.StartWhenReleased" />, give up on one that is
/// built next to the prior version, and see how far every version is. All go through <see cref="ProjectionRollouts" />,
/// so they do the same as doing it from code. No daemon is started: the running application picks it up.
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
        if (input.Action != ProjectionAction.exempt && (input.TenantFlag.IsNotEmpty() || input.DatabaseFlag.IsNotEmpty()))
        {
            _view.WriteError("The state of a projection version is one for the whole event store, so --tenant and --database don't apply.");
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
            _view.WriteError("No event store in this application matches and supports rollouts of projection versions.");
            return false;
        }

        return input.Action == ProjectionAction.rollouts
            ? await listAsync(selected, input, token).ConfigureAwait(false)
            : await changeAsync(selected, input, token).ConfigureAwait(false);
    }

    private async Task<bool> listAsync(IReadOnlyList<IEventStore> stores, ProjectionInput input,
        CancellationToken token)
    {
        var rows = new List<ProjectionRolloutRow>();
        var conflicts = new List<ProjectionRolloutConflict>();
        foreach (var store in stores)
        {
            var rollouts = await store.ProjectionRollouts!.AllAsync(token).ConfigureAwait(false);
            rows.AddRange(rollouts
                .Where(x => isSelected(x.ProjectionName, x.Version))
                .Select(x => new ProjectionRolloutRow(store.Subject, x)));

            if (!input.AssertDeployableFlag) continue;

            conflicts.AddRange((await store.ProjectionRollouts.FindConflictsAsync(token).ConfigureAwait(false))
                .Where(x => isSelected(x.ProjectionName, x.Version))
                .Select(x => new ProjectionRolloutConflict(store.Subject, x.ProjectionName, x.Version, x.PriorVersion, x.ServedVersion, x.Message)));

            // Going back to a version that is behind is allowed, so an operator can accept it. What is gone is gone
            conflicts.AddRange((await store.ProjectionRollouts.FindVersionsBehindAsync(token).ConfigureAwait(false))
                .Where(x => isSelected(x.ProjectionName, x.Version) && (x.IsGone || !input.AcceptBehindFlag))
                .Select(x => new ProjectionRolloutConflict(store.Subject, x.ProjectionName, x.Version, null, x.ReplacedBy, x.Message)));
        }

        if (input.JsonFlag)
        {
            _view.WriteReport(new ProjectionRolloutReport(rows, input.AssertDeployableFlag ? conflicts : null));
        }
        else if (rows.Count == 0)
        {
            _view.WriteMessage("No projection or subscription is registered with StartWhenReleased() or KeepPriorVersion().");
        }
        else
        {
            _view.WriteRollouts(rows);
        }

        foreach (var conflict in conflicts) _view.WriteError(conflict.Message);

        // A version without a prior one has nothing to catch up with
        var unfinished = input.AssertPromotedFlag
            ? rows.Select(x => x.Rollout).Where(x => x.State == ProjectionRolloutState.Held
                                                     || (x.PriorVersion != null && x.State < ProjectionRolloutState.Promoted)).ToArray()
            : [];
        foreach (var rollout in unfinished)
        {
            _view.WriteError($"Version {rollout.Version} of {rollout.ProjectionName} is {rollout.State}, not {ProjectionRolloutState.Promoted}.");
        }

        var waiting = rows.Select(x => x.Rollout).Where(x => input.AssertNotWaitingFlag && x.WaitsForVersion != null).ToArray();
        foreach (var rollout in waiting)
        {
            _view.WriteError($"Version {rollout.Version} of {rollout.ProjectionName} waits for version {rollout.WaitsForVersion}, which is still being built.");
        }

        return conflicts.Count == 0 && unfinished.Length == 0 && waiting.Length == 0;

        bool isSelected(string name, uint version)
            => (input.ProjectionFlag.IsEmpty() || name.EqualsIgnoreCase(input.ProjectionFlag))
               && (input.VersionFlag == null || version == input.VersionFlag);
    }

    private async Task<bool> changeAsync(IReadOnlyList<IEventStore> stores, ProjectionInput input,
        CancellationToken token)
    {
        if (input.ProjectionFlag.IsEmpty())
        {
            _view.WriteError($"Name the projection to {input.Action}: projections {input.Action} <name> [--version <version>].");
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
                _view.WriteMessage(await (input.Action switch
                {
                    ProjectionAction.release => releaseAsync(store, name, input.VersionFlag, token),
                    ProjectionAction.exempt => exemptAsync(store, name, input, token),
                    _ => abandonAsync(store, name, input, token)
                }).ConfigureAwait(false));
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                _view.WriteError(e.Message);
                return false;
            }
        }

        return true;
    }

    private static async Task<string> releaseAsync(IEventStore store, string name, uint? version, CancellationToken token)
        => await store.ProjectionRollouts!.ReleaseAsync(name, version, token).ConfigureAwait(false)
            ? $"Released {name} in {store.Subject}. Running applications start it by themselves."
            : $"{name} is not held in {store.Subject}, so there is nothing to release.";

    private static async Task<string> exemptAsync(IEventStore store, string name, ProjectionInput input, CancellationToken token)
    {
        var (tenant, database) = (input.TenantFlag, input.DatabaseFlag);
        if (tenant.IsEmpty() == database.IsEmpty() || input.VersionFlag is not { } version)
        {
            throw new ArgumentException($"Say which version and for whom: projections exempt {name} --version <version> --tenant <tenant>, or --database <database>.");
        }

        var who = tenant.IsNotEmpty() ? $"tenant {tenant}" : $"database {database}";
        var rollouts = store.ProjectionRollouts!;
        if (input.UndoFlag)
        {
            return await rollouts.EndExemptionAsync(name, version, tenant, database, token).ConfigureAwait(false)
                ? $"Version {version} of {name} waits for {who} again."
                : $"Version {version} of {name} waits for {who} already.";
        }

        if (!await rollouts.ExemptAsync(name, version, tenant, database, token).ConfigureAwait(false))
        {
            return $"Version {version} of {name} doesn't wait for {who} already.";
        }

        return $"Version {version} of {name} doesn't wait for {who} any more. As long as the prior version is served, nothing changes there. A release that serves version {version} shows what version {version} has built there so far, and its side effects go on from where the prior version stopped. 'projections rollouts' shows how far behind it is, and --undo takes this back.";
    }

    private static async Task<string> abandonAsync(IEventStore store, string name, ProjectionInput input, CancellationToken token)
        => await store.ProjectionRollouts!.AbandonAsync(name, input.VersionFlag, input.AcceptBehindFlag, token).ConfigureAwait(false)
            ? $"Gave up the new version of {name} in {store.Subject}. Running applications that read the prior version stop it by themselves and go on with the prior version. One that reads the new version already does so when it starts again. What was built stays, and 'projections release {name}' goes on with it."
            : $"The new version of {name} is held already in {store.Subject}, so there is nothing to give up.";
}

[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "The report is serialized reflectively by System.Text.Json. The projections command is an operator's tool, not part of an AOT-published runtime - the same disposition as EventQueryView.")]
[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
    Justification = "Same as IL2026 - reflective JSON serialization of the command's own report type.")]
internal class ProjectionRolloutView : IProjectionRolloutView
{
    private const int MaximumDatabases = 10;

    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() }, WriteIndented = true
    };

    internal static string ToJson(ProjectionRolloutReport report) => JsonSerializer.Serialize(report, _json);

    // Not through Spectre, which wraps lines
    public void WriteReport(ProjectionRolloutReport report) => Console.Out.WriteLine(ToJson(report));

    public void WriteRollouts(IReadOnlyList<ProjectionRolloutRow> rows)
    {
        var table = new Table();
        table.AddColumn("Store");
        table.AddColumn("Projection");
        table.AddColumn(new TableColumn("Version").RightAligned());
        table.AddColumn("State");
        table.AddColumn("Since");
        table.AddColumn(new TableColumn("Behind").RightAligned());

        foreach (var (store, rollout) in rows)
        {
            table.AddRow(Markup.Escape(store.ToString()), Markup.Escape(rollout.ProjectionName),
                rollout.Version.ToString(), rollout.IsPaused ? $"{rollout.State}, paused" : rollout.State.ToString(), rollout.Since?.ToString("u") ?? "",
                rollout.Behind?.ToString("N0") ?? "");
        }

        AnsiConsole.Write(table);

        foreach (var rollout in rows.Select(x => x.Rollout).Where(x => x.WaitsForVersion != null))
        {
            WriteMessage($"Version {rollout.Version} of {rollout.ProjectionName} waits for version {rollout.WaitsForVersion}, which is still being built. Version {rollout.PriorVersion} is served.");
        }

        foreach (var rollout in rows.Select(x => x.Rollout))
        {
            foreach (var exemption in rollout.Exemptions)
            {
                var who = exemption.TenantId == null ? $"database {exemption.Database}" : $"tenant {exemption.TenantId}";
                WriteMessage($"Version {rollout.Version} of {rollout.ProjectionName} doesn't wait for {who}, which is {exemption.Behind?.ToString("N0") ?? "an unknown number of"} events behind.");
            }
        }

        foreach (var rollout in rows.Select(x => x.Rollout).Where(x => x.WaitingFor.Count > 0))
        {
            WriteMessage($"Version {rollout.Version} of {rollout.ProjectionName} waits for {rollout.WaitingFor.Count} database(s):");
            foreach (var database in rollout.WaitingFor.Take(MaximumDatabases))
            {
                WriteMessage($"  {database.Database}: {database.State}, {database.Detail}");
            }

            if (rollout.WaitingFor.Count > MaximumDatabases) WriteMessage("  and more, which --json lists all");
        }
    }

    public void WriteMessage(string message) => AnsiConsole.MarkupLine(Markup.Escape(message));

    // Next to the JSON, not in it
    public void WriteError(string message) => Console.Error.WriteLine(message);
}
