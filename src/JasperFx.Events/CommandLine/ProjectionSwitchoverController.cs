using System.Globalization;
using System.Text.Json;
using JasperFx.Core;
using JasperFx.Events.Projections.Switchovers;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

/// <summary>
/// What the switchover action writes to, and asks, the operator. Split out so the action can be tested.
/// </summary>
public interface IProjectionSwitchoverView
{
    void WriteStatus(IReadOnlyList<ProjectionSwitchoverStatus> statuses);
    void WriteResults(IReadOnlyList<ProjectionSwitchoverResult> results);
    void WriteProtection(IReadOnlyList<ProjectionSwitchoverProtection> databases);
    void WriteMessage(string message);
    void WriteError(string message);

    /// <summary>
    /// Ask before tables are dropped. Answer false when nobody can answer.
    /// </summary>
    bool Confirm(string question);
}

/// <summary>
/// <c>projections switchover</c> (jasperfx#1572): build a projection's tables a second time beside the live ones and
/// switch over to them. Every action is one call of <see cref="ProjectionSwitchovers" /> and shows what that answered,
/// so a program that calls it gets the same.
/// </summary>
/// <remarks>
/// It only writes requests into the database. The nodes that run the projection carry them out, so nothing is lost when
/// this process ends while it waits.
/// </remarks>
public class ProjectionSwitchoverController
{
    private const string Actions = "--start, --status, --switch, --back, --abandon, --drop-old, --accept, --compare, --remove-protection, or --when-ready or --hold without --start";

    private readonly IReadOnlyList<IEventStore> _stores;
    private readonly IProjectionSwitchoverView _view;

    public ProjectionSwitchoverController(IReadOnlyList<IEventStore> stores, IProjectionSwitchoverView view)
    {
        _stores = stores;
        _view = view;
    }

    /// <summary>
    /// Run the one action that <paramref name="input" /> asks for. False when it was refused in any database.
    /// </summary>
    public async Task<bool> ExecuteAsync(ProjectionInput input, CancellationToken token = default)
    {
        if (whatIsWrong(input) is { } wrong) return refuse(input, wrong);

        var stores = _stores.Where(x => _stores.Count == 1 || input.StoreFlag.IsEmpty() ||
                                        ProjectionSelection.MatchesStore(x.Subject, input.StoreFlag)).ToArray();
        if (stores.Length == 0) return refuse(input, "No event store in this application matches.");

        var supporting = stores.Where(x => x.SupportsProjectionSwitchovers).ToArray();
        if (supporting.Length == 0)
        {
            return refuse(input,
                $"Projection switchovers are not supported, or not turned on, in {stores.Select(x => x.Subject.ToString()).Join(", ")}.");
        }

        try
        {
            if (input.StatusFlag) return await readStatusAsync(input, supporting, token).ConfigureAwait(false);

            if (input.RemoveProtectionFlag) return await removeProtectionAsync(input, supporting, token).ConfigureAwait(false);

            var name = input.ProjectionFlag!;
            if (supporting.Length > 1)
            {
                supporting = supporting.Where(store => store.RegisteredShardNames(includeCompositeMembers: false)
                    .Any(x => x.Name.EqualsIgnoreCase(name))).ToArray();
                if (supporting.Length != 1)
                {
                    return refuse(input,
                        $"{(supporting.Length == 0 ? "No event store registers" : "Several event stores register")} '{name}'. Name the store with --store.");
                }
            }

            if (questionFor(input) is { } question && !input.YesFlag && !_view.Confirm(question))
            {
                return refuse(input, "Nothing was changed.");
            }

            var results = await runAsync(input, supporting[0], name, token).ConfigureAwait(false);
            writeJson(input, JsonSerializer.Serialize(results.ToArray(), ProjectionCopyJson.Default.ProjectionSwitchoverResultArray));
            _view.WriteResults(results);
            return results.Count > 0 && results.All(x => x.Succeeded);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            // An unknown projection, version or database
            return refuse(input, e is ArgumentException { ParamName: not null }
                ? e.Message.Split(" (Parameter ")[0]
                : e.Message);
        }
    }

    private static string? whatIsWrong(ProjectionInput input)
    {
        var mode = input.WhenReadyFlag || input.HoldFlag;
        if (input is { WhenReadyFlag: true, HoldFlag: true }) return "Use either --when-ready or --hold, not both.";

        var actions = new[]
        {
            input.StartFlag, input.StatusFlag, input.SwitchFlag, input.BackFlag, input.AbandonFlag, input.DropOldFlag,
            input.AcceptFlag, input.CompareFlag, input.RemoveProtectionFlag, mode && !input.StartFlag
        }.Count(x => x);

        if (actions == 0) return $"Say what to do, with one of {Actions}.";
        if (actions > 1) return $"One action at a time. Use only one of {Actions}.";

        if (input.UntilFlag.IsNotEmpty())
        {
            if (!input.WhenReadyFlag || input.StartFlag)
            {
                return "--until goes with --when-ready, without --start. Start the switchover first, then give the time with --when-ready --until.";
            }

            if (until(input) == null)
            {
                return $"'{input.UntilFlag}' is not a time. Give it as 2027-01-04T06:00-06:00, or without the offset in this machine's time zone.";
            }
        }

        if (input.RemoveProtectionFlag && (input.ProjectionFlag.IsNotEmpty() || input.VersionFlag != null))
        {
            return "The protection is for all projections of a database, so --remove-protection takes no projection and no --version. Use --database to name one database.";
        }

        if (!input.StatusFlag && !input.RemoveProtectionFlag && input.ProjectionFlag.IsEmpty())
        {
            return "Name the projection: projections switchover <projection>.";
        }

        return input.TenantFlag.IsNotEmpty()
            ? "A switchover is for all tenants of a database, so --tenant doesn't apply. Use --database to name one database."
            : null;
    }

    private static DateTimeOffset? until(ProjectionInput input)
        => DateTimeOffset.TryParse(input.UntilFlag, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var time)
            ? time
            : null;

    private static string? questionFor(ProjectionInput input)
    {
        var where = input.DatabaseFlag.IsEmpty() ? "every database" : $"database '{input.DatabaseFlag}'";
        return input switch
        {
            { AbandonFlag: true } =>
                $"Give up the switchover of '{input.ProjectionFlag}' in {where} and drop its new tables? The live tables stay as they are. If it is going back to the old tables now, this only stops that and drops nothing.",
            { DropOldFlag: true } =>
                $"Drop the old tables of '{input.ProjectionFlag}' in {where}? This can't be undone, and there is no going back to them.",
            { RemoveProtectionFlag: true } =>
                $"Remove the protection of the switched projections in {where}? Nodes on an older version, or with switchovers turned off, can write to these projections again. The next switch turns the protection on again.",
            _ => null
        };
    }

    private static Task<IReadOnlyList<ProjectionSwitchoverResult>> runAsync(ProjectionInput input, IEventStore store,
        string name, CancellationToken token)
    {
        var switchovers = store.ProjectionSwitchovers();
        var version = input.VersionFlag;
        var database = input.DatabaseFlag.IsEmpty() ? null : input.DatabaseFlag;
        ProjectionSwitchMode? mode = input.WhenReadyFlag ? ProjectionSwitchMode.WhenReady
            : input.HoldFlag ? ProjectionSwitchMode.Held : null;
        var caller = input.CallerFlag.IsEmpty() ? null : input.CallerFlag;

        return input switch
        {
            { StartFlag: true } => switchovers.StartAsync(name,
                store.DefaultSwitchoverOptions.With(mode ?? store.DefaultSwitchoverOptions.SwitchMode, caller), version,
                database, token),
            { SwitchFlag: true } => switchovers.SwitchAsync(name, version, database, caller, token),
            { BackFlag: true } => switchovers.SwitchBackAsync(name, version, database, caller, token),
            { AbandonFlag: true } => switchovers.AbandonAsync(name, version, database, token),
            { DropOldFlag: true } => switchovers.DropRetiredAsync(name, version, database, token),
            { AcceptFlag: true } => switchovers.AcceptDefinitionAsync(name, version, database, token),
            { CompareFlag: true } => switchovers.CompareDocumentsAsync(name, version, database, token),
            _ => switchovers.SetSwitchModeAsync(name, mode!.Value, version, database, until(input), caller, token)
        };
    }

    private async Task<bool> removeProtectionAsync(ProjectionInput input, IEventStore[] stores, CancellationToken token)
    {
        if (stores.Length > 1) return refuse(input, "Several event stores have projection switchovers. Name the store with --store.");
        if (!input.YesFlag && !_view.Confirm(questionFor(input)!)) return refuse(input, "Nothing was changed.");

        var databases = await stores[0].ProjectionSwitchovers()
            .RemoveProtectionAsync(input.DatabaseFlag.IsEmpty() ? null : input.DatabaseFlag, token).ConfigureAwait(false);
        writeJson(input, JsonSerializer.Serialize(databases.ToArray(), ProjectionCopyJson.Default.ProjectionSwitchoverProtectionArray));
        _view.WriteProtection(databases);
        if (databases.Any(x => x.Problems.Count > 0)) return false;

        // An older node whose daemon takes no lock can't be noticed by the nodes that switch
        if (databases.Any(x => x.IsProtected == false))
        {
            _view.WriteMessage("Before the next switchover, stop every node on an older version, or with switchovers turned off. A switch can't notice all of them.");
        }

        return true;
    }

    private async Task<bool> readStatusAsync(ProjectionInput input, IEventStore[] stores, CancellationToken token)
    {
        var statuses = new List<ProjectionSwitchoverStatus>();
        var databases = new List<ProjectionSwitchoverProtection>();
        foreach (var store in stores)
        {
            databases.AddRange(await store.ProjectionSwitchovers().ReadProtectionAsync(
                input.DatabaseFlag.IsEmpty() ? null : input.DatabaseFlag, token).ConfigureAwait(false));
            statuses.AddRange((await store.ProjectionSwitchovers().ReadStatusAsync(
                    input.ProjectionFlag.IsEmpty() ? null : input.ProjectionFlag,
                    input.DatabaseFlag.IsEmpty() ? null : input.DatabaseFlag, token).ConfigureAwait(false))
                .Where(x => input.VersionFlag == null || x.Version == input.VersionFlag));
        }

        writeJson(input, JsonSerializer.Serialize(statuses.ToArray(), ProjectionCopyJson.Default.ProjectionSwitchoverStatusArray));
        if (statuses.Count == 0)
        {
            _view.WriteMessage(input.ProjectionFlag.IsEmpty()
                ? "There are no switchovers."
                : $"There is no switchover of '{input.ProjectionFlag}'.");
        }
        else
        {
            _view.WriteStatus(statuses);
        }

        // Without a switchover too: before a rollback, that is what somebody looks for
        _view.WriteProtection(databases);
        return true;
    }

    // Whoever reads the file must not find what an earlier call wrote
    private bool refuse(ProjectionInput input, string message)
    {
        _view.WriteError(message);
        writeJson(input, "[]");
        return false;
    }

    private static void writeJson(ProjectionInput input, string json)
    {
        if (input.JsonFlag.IsNotEmpty()) File.WriteAllText(input.JsonFlag!, json);
    }
}

internal class ProjectionSwitchoverView : IProjectionSwitchoverView
{
    public void WriteStatus(IReadOnlyList<ProjectionSwitchoverStatus> statuses)
    {
        foreach (var status in statuses)
        {
            AnsiConsole.MarkupLine(
                $"[bold]{Markup.Escape(status.ProjectionName)}[/] (version {status.Version}) in {Markup.Escape(status.Database)}: {Describe(status)}");
            AnsiConsole.MarkupLine(
                $"  Started {status.StartedAt:u} by {Markup.Escape(status.StartedBy ?? "unknown")}. {Markup.Escape(DescribeMode(status))}");
            if (status.SwitchedAt != null && status.SwitchedBy != null)
            {
                AnsiConsole.MarkupLine($"  Switched {status.SwitchedAt:u} as asked by {Markup.Escape(status.SwitchedBy)}.");
            }

            if (status.State == ProjectionCopyState.Building) write("Not ready", status.NotReady, "yellow");
            write("Notice", status.Notices, "yellow");
            if (status.LastAttempt is { Switched: false } attempt) write("The last attempt gave up", attempt.Problems, "red");
            if (status.LastAttempt is { Switched: true } done) write("Notice of the switch", done.Notices, "yellow");

            if (status.Shards.Count > 0)
            {
                var table = new Table();
                table.AddColumn("Shard");
                table.AddColumn(new TableColumn("Live").RightAligned());
                table.AddColumn(new TableColumn("Copy").RightAligned());
                table.AddColumn(new TableColumn("Behind").RightAligned());
                table.AddColumn(new TableColumn("Parked").RightAligned());
                table.AddColumn("Stage");
                table.AddColumn("Node");
                foreach (var shard in status.Shards)
                {
                    table.AddRow(Markup.Escape(shard.Shard), shard.LivePosition.ToString("N0"),
                        shard.CopyPosition.ToString("N0"), shard.Gap.ToString("N0"), shard.ParkedCount.ToString("N0"),
                        shard.Stage?.ToString() ?? "[gray]not reported[/]", Markup.Escape(shard.Node ?? ""));
                }

                AnsiConsole.Write(table);
            }

            AnsiConsole.WriteLine();
        }
    }

    internal static string DescribeMode(ProjectionSwitchoverStatus status)
    {
        var setBy = status.SwitchModeSetBy == null ? "" : $" Set by {status.SwitchModeSetBy} at {status.SwitchModeSetAt:u}.";
        return status switch
        {
            { SwitchMode: ProjectionSwitchMode.WhenReady, WhenReadyUntil: { } until } =>
                $"The nodes switch when everything is ready, until {until:u}.{setBy}",
            { SwitchMode: ProjectionSwitchMode.WhenReady } => $"The nodes switch when everything is ready.{setBy}",
            { WhenReadyUntil: { } passed } =>
                $"The switch waits for --switch. The nodes could switch by themselves until {passed:u}.{setBy}",
            _ => $"The switch waits for --switch.{setBy}"
        };
    }

    internal static string Describe(ProjectionSwitchoverStatus status) => status switch
    {
        { State: ProjectionCopyState.Building, Ready: true } =>
            $"[green]ready for the switch{(status.Direction == ProjectionCopyDirection.Back ? " back" : "")}[/]",
        { State: ProjectionCopyState.Building, Direction: ProjectionCopyDirection.Back } => "the old tables catch up to go back",
        { State: ProjectionCopyState.Building } => "building the new tables",
        { State: ProjectionCopyState.Switching } => "switching now",
        { State: ProjectionCopyState.Switched, Direction: ProjectionCopyDirection.Back } =>
            $"[green]back on the old tables since {status.SwitchedAt:u}[/]",
        { State: ProjectionCopyState.Switched } =>
            $"[green]switched at {status.SwitchedAt:u}[/]. The old tables are still there: --back returns to them, --drop-old drops them",
        _ => "dropping tables"
    };

    public void WriteResults(IReadOnlyList<ProjectionSwitchoverResult> results)
    {
        foreach (var result in results)
        {
            AnsiConsole.MarkupLine(
                $"{(result.Succeeded ? "[green]Done[/]" : "[red]Refused[/]")}: {Markup.Escape(result.ProjectionName)} in {Markup.Escape(result.Database)}, {(result.State == null ? "no switchover now" : $"the switchover is {result.State} now")}");
            write("Reason", result.Problems, "red");
            write("Notice", result.Notices, "yellow");
        }
    }

    public void WriteProtection(IReadOnlyList<ProjectionSwitchoverProtection> databases)
    {
        foreach (var database in databases)
        {
            if (database.Problems.Count > 0)
            {
                AnsiConsole.MarkupLine($"[red]Refused[/]: the protection in {Markup.Escape(database.Database)} was not changed");
                write("Reason", database.Problems, "red");
                continue;
            }

            AnsiConsole.MarkupLine($"{Markup.Escape(database.Database)}: {database.IsProtected switch
            {
                true => "protected, so nodes on an older version or with switchovers turned off can't write to the projections that were switched",
                false => "not protected, so nodes on an older version or with switchovers turned off can write to every projection",
                null => "this event store has no protection from nodes on an older version"
            }}");
        }
    }

    private static void write(string what, IReadOnlyList<ProjectionCopyProblem> problems, string color)
    {
        foreach (var problem in problems) AnsiConsole.MarkupLine($"  [{color}]{what}: {Markup.Escape(problem.ToString())}[/]");
    }

    public void WriteMessage(string message) => AnsiConsole.MarkupLine(Markup.Escape(message));

    public void WriteError(string message) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(message)}[/]");

    public bool Confirm(string question)
    {
        if (Console.IsInputRedirected)
        {
            WriteError("There's nobody to confirm this change. Run it again with --yes.");
            return false;
        }

        return AnsiConsole.Confirm(Markup.Escape(question), defaultValue: false);
    }
}
