using JasperFx.Core;
using JasperFx.Events.Descriptors;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

internal class ConsoleView: IConsoleView
{
    public void DisplayNoStoresMessage()
    {
        AnsiConsole.Markup("[gray]No document stores in this application.[/]");
    }

    public void ListShards(IReadOnlyList<EventStoreUsage> usages)
    {
        var tree = new Tree("Projections and Subscriptions");
        
        foreach (var usage in usages)
        {
            var storeNode = tree.AddNode(usage.SubjectUri.ToString());
            if (usage.Subscriptions.Any())
            {
                var table = new Table();
                table.AddColumn("Name");
                table.AddColumn(new TableColumn("Version").RightAligned());
                table.AddColumn("Type");
                table.AddColumn("Shards");
                table.AddColumn("Lifecycle");

                foreach (var subscription in usage.Subscriptions.OrderBy(x => x.Name))
                {
                    var shards = subscription.ShardNames.Select(x => x.Identity).Join(", ");
                    table.AddRow(subscription.Name, subscription.Version.ToString(),
                        subscription.SubscriptionType.ToString(), shards, subscription.Lifecycle.ToString());
                }

                storeNode.AddNode(table);
            }
            else
            {
                storeNode.AddNode("[gray]No projections in this store.[/]");
            }
        }

        AnsiConsole.Write(tree);
        AnsiConsole.WriteLine();
    }

    public void DisplayEmptyEventsMessage(EventStoreDatabaseIdentifier usage)
    {
        AnsiConsole.MarkupLine($"[bold]The event storage for {usage.SubjectUri}, database {usage.DatabaseIdentifier} is empty, aborting.[/]");
    }

    public void DisplayRebuildIsComplete()
    {
        AnsiConsole.Markup("[green]Projection Rebuild complete![/]");
        AnsiConsole.WriteLine();
        AnsiConsole.WriteLine();
        AnsiConsole.WriteLine();
    }

    public void DisplayRebuildFailure(EventStoreDatabaseIdentifier database, Exception exception)
        => WriteRebuildFailure(AnsiConsole.Console, database, exception);

    internal static void WriteRebuildFailure(IAnsiConsole console, EventStoreDatabaseIdentifier database,
        Exception exception)
    {
        console.MarkupLine(
            $"[red]Errors detected while rebuilding projections in database '{database.DatabaseIdentifier.EscapeMarkup()}' of {database.SubjectUri.ToString().EscapeMarkup()}[/]");

        // ProjectionHost.TryRebuildShardsAsync writes each projection's failure out as it happens, then rethrows
        // them together. Writing that aggregate out again would repeat every one of them.
        if (exception is AggregateException aggregate)
        {
            console.MarkupLine(
                $"[red]{aggregate.InnerExceptions.Count} projection rebuild(s) failed, each written out above[/]");
            return;
        }

        ConsoleExceptions.Write(console, exception);
    }

    public void DisplayInvalidShardTimeoutValue()
    {
        AnsiConsole.Markup("[red]Invalid Shard Timeout.[/]");
    }

    public void WriteStartingToRebuildProjections(ProjectionSelection selection, string databaseName)
    {
        AnsiConsole.WriteLine($"Starting to rebuild projections {selection.Subscriptions.Select(x => x.Name).Join(", ")} in {databaseName}");
    }

    public void DisplayNoAsyncProjections()
    {
        AnsiConsole.Markup("[gray]No asynchronous projections match the criteria.[/]");
        AnsiConsole.WriteLine();
    }

}
