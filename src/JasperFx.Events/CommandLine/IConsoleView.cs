using JasperFx.Events.Descriptors;

namespace JasperFx.Events.CommandLine;

public interface IConsoleView
{
    void DisplayNoStoresMessage();
    void ListShards(IReadOnlyList<EventStoreUsage> usages);
    void DisplayEmptyEventsMessage(EventStoreDatabaseIdentifier usage);

    void DisplayNoAsyncProjections();
    void DisplayRebuildIsComplete();
    void DisplayInvalidShardTimeoutValue();
    void WriteStartingToRebuildProjections(ProjectionSelection selection, string databaseName);

    /// <summary>
    ///     A rebuild of <paramref name="database" /> failed with <paramref name="exception" />. jasperfx#1310.
    /// </summary>
    /// <remarks>
    ///     Default-implemented so an <see cref="IConsoleView" /> outside JasperFx keeps compiling.
    /// </remarks>
    void DisplayRebuildFailure(EventStoreDatabaseIdentifier database, Exception exception)
        => ConsoleView.WriteRebuildFailure(Spectre.Console.AnsiConsole.Console, database, exception);
}
