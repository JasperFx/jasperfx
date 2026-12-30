using JasperFx.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

[Description("Asynchronous projection and projection rebuilds")]
public class ProjectionsCommand: JasperFxAsyncCommand<ProjectionInput>
{
    public ProjectionsCommand()
    {
        Usage("Just run the projections!");
        Usage("Run a specific action").Arguments(x => x.Action);
        Usage("Run a specific action for one projection").Arguments(x => x.Action, x => x.ProjectionName);
    }

    public override async Task<bool> Execute(ProjectionInput input)
    {
        if (!TryUseProjectionName(input))
        {
            AnsiConsole.MarkupLine("[red]The projection is named twice, with different names. Use either the argument or --projection[/]");
            return false;
        }

        if (input.HostBuilder != null)
        {
            input.HostBuilder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddDebug();
            });
        }
        
        using var host = input.BuildHost();

        // jasperfx#1575: print, write or check the projection definitions. The host is built and never started,
        // and nothing is asked of a store but its registered projections, so no database is opened. Only --accept
        // (marten#6006) writes to one, and only --keep-report without --against (marten#5247) reads one.
        if (input.Action is ProjectionAction.definitions or ProjectionAction.fingerprint)
        {
            var stores = host.Services.GetServices<IEventStore>().ToArray();

            // marten#5247: only a report. It reads a database when it isn't given a lock file
            if (input.KeepReportFlag)
            {
                return await new CompositeKeepReportController(stores, new CompositeKeepReportView())
                    .ExecuteAsync(input).ConfigureAwait(false);
            }

            return await new ProjectionFingerprintController(stores, new ProjectionFingerprintView())
                .ExecuteAsync(input).ConfigureAwait(false);
        }

        // jasperfx#1205: see and manage a projection's persisted start floor. No daemon involved.
        if (input.Action == ProjectionAction.floor)
        {
            if (input.AdvanceFlag)
            {
                AnsiConsole.MarkupLine("[yellow]--advance only applies to the run and rebuild actions. No high water mark was moved[/]");
            }

            var stores = host.Services.GetServices<IEventStore>().ToArray();
            return await new ProjectionFloorController(stores, new ProjectionFloorView()).ExecuteAsync(input)
                .ConfigureAwait(false);
        }

        // marten#6003: list parked identities, or write durable replay/discard requests. No daemon involved.
        if (input.Action == ProjectionAction.parked)
        {
            var stores = host.Services.GetServices<IEventStore>().ToArray();
            return await new ParkedIdentityController(stores, new ParkedIdentityView()).ExecuteAsync(input)
                .ConfigureAwait(false);
        }

        // jasperfx#1572: writes requests into the database and waits for the nodes to carry them out. No daemon here.
        if (input.Action == ProjectionAction.switchover)
        {
            var stores = host.Services.GetServices<IEventStore>().ToArray();
            return await new ProjectionSwitchoverController(stores, new ProjectionSwitchoverView()).ExecuteAsync(input)
                .ConfigureAwait(false);
        }

        // marten#6420: release a held projection version, or list them. No daemon involved.
        if (input.Action is ProjectionAction.release or ProjectionAction.rollouts)
        {
            var stores = host.Services.GetServices<IEventStore>().ToArray();
            return await new ProjectionRolloutController(stores, new ProjectionRolloutView()).ExecuteAsync(input)
                .ConfigureAwait(false);
        }

        // jasperfx#1571: show a slice index, or fill it for old events. The daemon it uses never starts a shard.
        if (input.Action == ProjectionAction.slice_index)
        {
            var stores = host.Services.GetServices<IEventStore>().ToArray();
            return await new SliceIndexController(stores, new SliceIndexView()).ExecuteAsync(input)
                .ConfigureAwait(false);
        }

        var controller = new ProjectionController(new ProjectionHost(host), new ConsoleView());

        return await controller.Execute(input).ConfigureAwait(false);
    }

    // The projection can be named as an argument with every action. An action that ignored it would run for every
    // projection, which is the opposite of what was asked.
    internal static bool TryUseProjectionName(ProjectionInput input)
    {
        if (string.IsNullOrEmpty(input.ProjectionName)) return true;

        if (string.IsNullOrEmpty(input.ProjectionFlag))
        {
            input.ProjectionFlag = input.ProjectionName;
            return true;
        }

        return string.Equals(input.ProjectionFlag, input.ProjectionName, StringComparison.OrdinalIgnoreCase);
    }
}