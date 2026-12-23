using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

public class ProjectionController
{
    private readonly IProjectionHost _host;
    private readonly IConsoleView _view;

    public ProjectionController(IProjectionHost host, IConsoleView view)
    {
        _host = host;
        _view = view;
    }

    public async Task<bool> Execute(ProjectionInput input)
    {
        if (input.Action == ProjectionAction.floor)
        {
            // ProjectionsCommand hands the floor action to ProjectionFloorController; it never runs a daemon
            AnsiConsole.MarkupLine("[red]The floor action is run by ProjectionFloorController[/]");
            return false;
        }

        if (input.Action == ProjectionAction.parked)
        {
            // ProjectionsCommand hands the parked action to ParkedIdentityController; it never runs a daemon
            AnsiConsole.MarkupLine("[red]The parked action is run by ParkedIdentityController[/]");
            return false;
        }

        if (input.Action is ProjectionAction.release or ProjectionAction.rollouts)
        {
            // ProjectionsCommand hands these to ProjectionRolloutController; they never run a daemon
            AnsiConsole.MarkupLine("[red]The release and rollouts actions are run by ProjectionRolloutController[/]");
            return false;
        }

        if (input.Action == ProjectionAction.cleanup)
        {
            // ProjectionsCommand hands this to ProjectionCleanupController; it never runs a daemon
            AnsiConsole.MarkupLine("[red]The cleanup action is run by ProjectionCleanupController[/]");
            return false;
        }

        TimeSpan? shardTimeout = null;
        try
        {
            shardTimeout = !string.IsNullOrEmpty(input.ShardTimeoutFlag)
                ? input.ShardTimeoutFlag.ToTime()
                : null;
        }
        catch (Exception)
        {
            _view.DisplayInvalidShardTimeoutValue();
            return false;
        }

        var usages = await _host.AllStoresAsync();

        if (!usages.Any())
        {
            _view.DisplayNoStoresMessage();
            return true;
        }

        if (input.Action == ProjectionAction.list)
        {
            if (input.AdvanceFlag)
            {
                AnsiConsole.MarkupLine("[yellow]--advance only applies to the run and rebuild actions. No high water mark was moved[/]");
            }

            _view.ListShards(usages);
            return true;
        }


        var selections = ProjectionSelection.Filter(usages, input);
        if (!selections.Any())
        {
            AnsiConsole.MarkupLine("[bold]No projections or databases match the selected filters[/]");
            return true;
        }

        // jasperfx#1210: advance every selected database's high water mark before anything runs, so a rebuild
        // or a daemon held behind a gap that will never fill starts from the latest committed sequence
        if (input.AdvanceFlag && !await advanceHighWaterMarks(selections).ConfigureAwait(false))
        {
            return false;
        }

        if (input.Action == ProjectionAction.rebuild)
        {
            _host.ListenForUserTriggeredExit();

            // Every selection, not just the first: one per event store
            var success = true;
            foreach (var selection in selections)
            {
                success &= await ExecuteRebuilds(input, selection, shardTimeout).ConfigureAwait(false);
            }

            return success;
        }

        // RunContinuously starts every selection, then waits for the user to exit. Keep what --advance reported
        // on screen rather than clearing it away.
        await RunContinuously(selections, clearConsole: !input.AdvanceFlag).ConfigureAwait(false);

        return true;
    }

    private async Task<bool> advanceHighWaterMarks(IReadOnlyList<ProjectionSelection> selections)
    {
        foreach (var selection in selections)
        {
            try
            {
                await _host.AdvanceHighWaterMarkToLatestAsync(selection, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                AnsiConsole.MarkupLine(
                    $"[red]Could not advance the high water mark for event store {selection.Storage.SubjectUri.ToString().EscapeMarkup()}, so nothing was run[/]");
                ConsoleExceptions.Write(AnsiConsole.Console, e);
                return false;
            }
        }

        return true;
    }

    public async Task<bool> ExecuteRebuilds(ProjectionInput input, ProjectionSelection selection,
        TimeSpan? shardTimeout)
    {
        var stopwatch = Stopwatch.StartNew();
        
        foreach (var database in selection.DatabaseIdentifiers)
        {
            _view.WriteStartingToRebuildProjections(selection, database);

            var databaseIdentifier = new EventStoreDatabaseIdentifier(selection.Storage.SubjectUri, database);

            try
            {
                // #4711: a Live-lifecycle projection has no persisted state, so there is nothing to
                // rebuild — and replaying it across the whole event store runs its aggregation over
                // unrelated streams (which lack its events) and throws. Exclude Live here so both
                // rebuild-all and an explicitly named Live projection are skipped. Inline and Async
                // both have stored state and remain rebuildable.
                //
                // Also exclude pure subscriptions (SubscriptionType.Subscription, e.g. Wolverine's
                // PublishEventsToWolverine): a subscription has no persisted projected state to rebuild,
                // it is a forward-only event relay, and the daemon's RebuildProjectionAsync only resolves
                // PROJECTION names (TryFindProjection searches the projection list, not subscriptions), so
                // feeding a subscription name into a rebuild throws "No registered projection matches...".
                // Rebuilding a subscription would also re-publish every historical event — never desired,
                // and directly contrary to a SubscribeFromPresent() registration.
                var subscriptionNames = selection.Subscriptions
                    .Where(x => x.Lifecycle != ProjectionLifecycle.Live)
                    .Where(x => x.SubscriptionType != SubscriptionType.Subscription)
                    .Select(x => x.Name).ToArray();
                var status = await _host.TryRebuildShardsAsync(databaseIdentifier, input, subscriptionNames ,shardTimeout).ConfigureAwait(false);

                if (status == RebuildStatus.NoData)
                {
                    _view.DisplayEmptyEventsMessage(databaseIdentifier);
                }
                else
                {
                    _view.DisplayRebuildIsComplete();
                    // jasperfx#1435: WriteLine prints markup literally, MarkupLine renders it
                    AnsiConsole.MarkupLine($"[purple]Finished rebuild in {stopwatch.ElapsedMilliseconds} ms[/]");
                }
            }
            catch (Exception e)
            {
                // jasperfx#1310: this used to print "Errors detected" and drop the exception, so a failure to
                // build the daemon at all (polecat#1152's unknown tenant) reached the user as two words
                _view.DisplayRebuildFailure(databaseIdentifier, e);

                return false;
            }
        }

        return true;
    }

    private async Task RunContinuously(IReadOnlyList<ProjectionSelection> selections, bool clearConsole)
    {
        if (clearConsole)
        {
            AnsiConsole.Clear();
        }

        selections = ProjectionSelection.FilterForAsyncOnly(selections);
        if (!selections.Any())
        {
            _view.DisplayNoAsyncProjections();
            return;
        }
    
        foreach (var selection in selections)
        {
            var projectionNames = selection.Subscriptions.Select(x => x.Name).ToArray();
            
            foreach (var databaseName in selection.DatabaseIdentifiers)
            {
                await _host.StartShardsAsync(new EventStoreDatabaseIdentifier(selection.Storage.SubjectUri, databaseName), projectionNames);
            }
        }

        await _host.WaitForExitAsync().ConfigureAwait(false);
    }
}
