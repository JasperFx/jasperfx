using JasperFx.Core;
using JasperFx.Events.Projections;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

/// <summary>
/// What the cleanup action writes to the operator, and asks. Split out so the action can be tested.
/// </summary>
public interface IProjectionCleanupView
{
    void WritePlan(Uri store, ProjectionCleanupPlan plan);
    void WriteResult(DatabaseCleanupPlan result);
    void WriteMessage(string message);
    void WriteError(string message);

    /// <summary>
    /// False when there is nobody to ask
    /// </summary>
    bool Confirm(string question);
}

/// <summary>
/// <c>projections cleanup</c> (marten#6420): remove the tables, progression, dead letters and parked identities of a
/// projection version that is not used any more. Shows what it is going to do, and does it after a confirmation or with
/// --yes.
/// </summary>
public class ProjectionCleanupController
{
    private readonly IReadOnlyList<IEventStore> _stores;
    private readonly IProjectionCleanupView _view;

    public ProjectionCleanupController(IReadOnlyList<IEventStore> stores, IProjectionCleanupView view)
    {
        _stores = stores;
        _view = view;
    }

    public async Task<bool> ExecuteAsync(ProjectionInput input, CancellationToken token = default)
    {
        if (input.ProjectionFlag.IsEmpty() || input.VersionFlag is not { } version)
        {
            _view.WriteError("Name the projection and the version to remove: projections cleanup <name> --version <version>.");
            return false;
        }

        if (input.TenantFlag.IsNotEmpty())
        {
            _view.WriteError("A projection version is removed from a whole database, so --tenant does not apply. Use --database.");
            return false;
        }

        var name = input.ProjectionFlag!;
        var stores = _stores
            .Where(x => _stores.Count == 1 || input.StoreFlag.IsEmpty() || ProjectionSelection.MatchesStore(x.Subject, input.StoreFlag))
            .Where(x => x.RegisteredShardNames(includeCompositeMembers: true)
                .Any(shard => shard.CompositeParentName == null && shard.Name.EqualsIgnoreCase(name)))
            .ToArray();

        // Removing is not something to do in more places than were meant
        if (stores.Length != 1)
        {
            _view.WriteError(stores.Length == 0
                ? $"No event store in this application registers the asynchronous projection '{name}'."
                : $"More than one event store registers '{name}'. Choose one with --store: {stores.Select(x => x.Subject.ToString()).Join(", ")}.");
            return false;
        }

        if (ProjectionVersionCleanup.For(stores[0]) is not { } cleanup)
        {
            _view.WriteError($"{stores[0].Subject} can't remove a projection version.");
            return false;
        }

        ProjectionCleanupPlan plan;
        try
        {
            plan = await cleanup.PlanAsync(name, version, input.DatabaseFlag, token).ConfigureAwait(false);
        }
        catch (ArgumentException e)
        {
            _view.WriteError(e.Message);
            return false;
        }

        _view.WritePlan(stores[0].Subject, plan);

        if (plan.Objections.Count > 0)
        {
            foreach (var objection in plan.Objections) _view.WriteError(objection);
            return false;
        }

        if (plan.Databases.All(x => x.Remains.Items.Count == 0))
        {
            var unreachable = plan.Databases.Count(x => x.Problem != null);
            if (unreachable == 0) _view.WriteMessage($"There is nothing left of version {version} of '{name}'.");
            return unreachable == 0;
        }

        if (!input.YesFlag && !_view.Confirm($"Remove version {version} of '{plan.Contents.ProjectionName}'? This can't be undone."))
        {
            _view.WriteMessage("Nothing was changed. Confirm, or use --yes, to remove it.");
            return false;
        }

        try
        {
            var results = await cleanup.ExecuteAsync(plan, _view.WriteResult, token).ConfigureAwait(false);
            var failed = results.Count(x => x.Problem != null);
            if (failed == 0)
            {
                _view.WriteMessage($"Removed version {version} of '{plan.Contents.ProjectionName}'.");
                return true;
            }

            _view.WriteError($"{failed} of {results.Count} databases still have something of version {version}. Run this again to do what is left.");
            return false;
        }
        catch (InvalidOperationException e)
        {
            _view.WriteError(e.Message);
            return false;
        }
    }
}

internal class ProjectionCleanupView : IProjectionCleanupView
{
    public void WritePlan(Uri store, ProjectionCleanupPlan plan)
    {
        AnsiConsole.MarkupLine(Markup.Escape($"Version {plan.Contents.Version} of '{plan.Contents.ProjectionName}' in {store}"));

        var table = new Table();
        table.AddColumn("Database");
        table.AddColumn("What");
        table.AddColumn("Name");
        table.AddColumn(new TableColumn("Size").RightAligned());

        foreach (var database in plan.Databases)
        {
            foreach (var item in database.Remains.Items)
            {
                table.AddRow(Markup.Escape(database.Remains.Database), Markup.Escape(item.Kind), Markup.Escape(item.Name), Markup.Escape(item.Size));
            }

            foreach (var name in database.Remains.NotRecognized)
            {
                table.AddRow(Markup.Escape(database.Remains.Database), "[yellow]stays[/]", Markup.Escape(name), "[yellow]not known to be of this version[/]");
            }

            if (database.Problem != null)
            {
                table.AddRow(Markup.Escape(database.Remains.Database), "[red]skipped[/]", $"[red]{Markup.Escape(database.Problem)}[/]", "");
            }
        }

        if (table.Rows.Count > 0) AnsiConsole.Write(table);
    }

    public void WriteResult(DatabaseCleanupPlan result) => AnsiConsole.MarkupLine(result.Problem == null
        ? $"{Markup.Escape(result.Remains.Database)}: removed {result.Remains.Items.Count} item(s)"
        : $"{Markup.Escape(result.Remains.Database)}: [red]{Markup.Escape(result.Problem)}[/]");

    public void WriteMessage(string message) => AnsiConsole.MarkupLine(Markup.Escape(message));

    public void WriteError(string message) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(message)}[/]");

    public bool Confirm(string question) =>
        AnsiConsole.Profile.Capabilities.Interactive && AnsiConsole.Confirm(Markup.Escape(question), false);
}
