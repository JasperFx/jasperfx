using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

/// <summary>One slice index in one database (jasperfx#1571).</summary>
public record SliceIndexRow(Uri Store, string Database, SliceIndexStatus Status);

/// <summary>What the slice-index action writes to the operator. Split out so the action can be tested.</summary>
public interface ISliceIndexView
{
    void WriteIndexes(IReadOnlyList<SliceIndexRow> rows);
    void WriteMessage(string message);
    void WriteError(string message);
}

/// <summary>
/// <c>projections slice-index</c>: what the slice index of a projection is good for, and with <c>--fill</c> its rows for
/// the events from before it was turned on (jasperfx#1571). Filling needs one named projection. It asks for no
/// confirmation, because it only adds rows that a rebuild would write as well.
/// </summary>
public class SliceIndexController(IReadOnlyList<IEventStore> stores, ISliceIndexView view)
{
    public async Task<bool> ExecuteAsync(ProjectionInput input, CancellationToken token = default)
    {
        if (input.FillFlag && input.ProjectionFlag.IsEmpty())
        {
            view.WriteError("Name the projection whose slice index to fill: projections slice-index Trip --fill");
            return false;
        }

        var usages = new List<EventStoreUsage>();
        foreach (var store in stores)
        {
            if (await store.TryCreateUsage(token).ConfigureAwait(false) is { } usage) usages.Add(usage);
        }

        var rows = new List<SliceIndexRow>();
        var matched = false;
        var succeeded = true;
        foreach (var selection in ProjectionSelection.FilterForAsyncOnly(ProjectionSelection.Filter(usages, input)))
        {
            var store = stores.FirstOrDefault(x => x.Subject == selection.Storage.SubjectUri);
            if (store == null) continue;

            foreach (var database in selection.DatabaseIdentifiers)
            {
                using var daemon = await store.BuildProjectionDaemonAsync(database).ConfigureAwait(false);
                foreach (var projection in selection.Subscriptions.Select(x => x.Name).Distinct())
                {
                    try
                    {
                        // A subscription has no slice index
                        if (selection.Subscriptions.First(x => x.Name == projection).SubscriptionType ==
                            SubscriptionType.Subscription)
                        {
                            continue;
                        }

                        matched = true;
                        if (input.FillFlag)
                        {
                            var filled = await daemon.FillSliceIndexAsync(projection, null, token)
                                .ConfigureAwait(false);
                            view.WriteMessage(filled == 0
                                ? $"{projection} in {database}: nothing was missing."
                                : $"{projection} in {database}: {filled} old events got their rows.");
                        }

                        rows.AddRange(
                            (await daemon.ReadSliceIndexStatusAsync(projection, null, token).ConfigureAwait(false))
                            .Select(x => new SliceIndexRow(store.Subject, database, x)));
                    }
                    catch (Exception e) when (e is SliceIndexFillRefusedException or NotSupportedException)
                    {
                        view.WriteError($"{projection} in {database}: {e.Message}");
                        succeeded = false;
                    }
                }
            }
        }

        if (!matched)
        {
            view.WriteMessage("No asynchronous projections or databases match the selected filters.");
            return !input.FillFlag;
        }

        if (rows.Count > 0)
        {
            view.WriteIndexes(rows);
        }
        else if (succeeded)
        {
            view.WriteMessage($"None of the selected projections has a slice index. Turn it on with {nameof(AsyncOptions.UseSliceIndex)}().");
        }

        return succeeded;
    }

    /// <summary>One line for the operator about what the index is good for.</summary>
    public static string Describe(SliceIndexStatus status) => status.State switch
    {
        SliceIndexState.Complete when status.Retention.IsFull => "complete, a rebuild can go by identity",
        SliceIndexState.Complete => "has every row so far, but doesn't keep them",
        SliceIndexState.Partial when status.Retention.IsFull =>
            $"has no rows up to sequence {status.StartsAfter}. Fill them with --fill",
        SliceIndexState.Partial => $"has no rows up to sequence {status.StartsAfter}",
        SliceIndexState.NotStarted when status is { PreviousVersion: { } version, CarriesOver: true } =>
            $"not started. The first rebuild by identity takes the index of version {version} along",
        SliceIndexState.NotStarted when status.PreviousVersion is { } version =>
            $"not started. Version {version} has a complete one from the same grouping: {nameof(SliceIndexOptions.CarryOverFromPreviousVersion)}() takes it along",
        SliceIndexState.NotStarted => "not started, the projection hasn't run with it yet",
        SliceIndexState.Interrupted => "has a gap, the projection ran without it. A rebuild by sequence writes it again",
        _ => "written by another grouping. A rebuild by sequence writes it again"
    };
}

internal class SliceIndexView : ISliceIndexView
{
    public void WriteIndexes(IReadOnlyList<SliceIndexRow> rows)
    {
        var table = new Table();
        table.AddColumn("Store");
        table.AddColumn("Database");
        table.AddColumn("Shard");
        table.AddColumn("Keeps");
        table.AddColumn("Slice Index");

        foreach (var row in rows)
        {
            var keeps = row.Status.Retention.Window is { } window ? window.ToString() : "everything";
            table.AddRow(Markup.Escape(row.Store.ToString()), Markup.Escape(row.Database),
                Markup.Escape(row.Status.Shard.Identity), keeps,
                Markup.Escape(SliceIndexController.Describe(row.Status)));
        }

        AnsiConsole.Write(table);
    }

    public void WriteMessage(string message) => AnsiConsole.MarkupLine(Markup.Escape(message));

    public void WriteError(string message) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(message)}[/]");
}
