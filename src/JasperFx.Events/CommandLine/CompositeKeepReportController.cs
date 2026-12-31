using JasperFx.Core;
using JasperFx.Events.Projections.Definitions;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

/// <summary>
/// What <c>projections definitions --keep-report</c> writes to the operator. Split out so it can be tested.
/// </summary>
public interface ICompositeKeepReportView
{
    void WriteReport(string text);

    void WriteError(string message);
}

/// <summary>
/// <c>projections definitions --keep-report</c> (marten#5247): for every composite projection, which members could keep
/// their documents under a new version of it, and why the others couldn't. It is only a report: a new version of a
/// composite still rebuilds every member.
/// </summary>
/// <remarks>
/// With <c>--against</c> the build is compared with a lock file, and no database is opened. Without it, with what each
/// database of a store that tracks projection definitions has recorded. The command fails when there is no report to make,
/// and never because of what a report says.
/// </remarks>
public class CompositeKeepReportController
{
    private readonly IReadOnlyList<IEventStore> _stores;
    private readonly ICompositeKeepReportView _view;

    public CompositeKeepReportController(IReadOnlyList<IEventStore> stores, ICompositeKeepReportView view)
    {
        _stores = stores;
        _view = view;
    }

    public async Task<bool> ExecuteAsync(ProjectionInput input, CancellationToken token = default)
    {
        if (input.WriteFlag.IsNotEmpty() || input.CheckFlag.IsNotEmpty() || input.AcceptFlag)
        {
            return fail(input, "Use --keep-report by itself, without --write, --check or --accept. To name a lock file, use --against.");
        }

        if (input.TenantFlag.IsNotEmpty())
        {
            return fail(input, "Definitions are recorded for a database, not for one tenant, so --tenant doesn't apply. Use --database to name one database.");
        }

        if (input.AgainstFlag.IsNotEmpty() && input.DatabaseFlag.IsNotEmpty())
        {
            return fail(input, "Use either --against or --database: the definitions to compare with come from a lock file or from a database.");
        }

        ProjectionDefinitionLock? recorded = null;
        if (input.AgainstFlag.IsNotEmpty())
        {
            try
            {
                recorded = ProjectionDefinitionLock.ReadFrom(input.AgainstFlag);
            }
            catch (Exception e) when (e is FileNotFoundException or FormatException)
            {
                return fail(input, e.Message);
            }
        }

        IEnumerable<IEventStore> stores = _stores;
        if (_stores.Count > 1 && input.StoreFlag.IsNotEmpty())
        {
            stores = stores.Where(x => ProjectionSelection.MatchesStore(x.Subject, input.StoreFlag));
        }

        var selected = stores.ToArray();
        if (selected.Length == 0) return fail(input, "No event store in this application matches.");

        var reports = new List<CompositeKeepReport>();
        string? notSupported = null;
        foreach (var store in selected)
        {
            try
            {
                reports.AddRange(recorded != null
                    ? store.CompositeKeepReports(recorded.Entries.Where(x => x.Store == store.Subject.ToString()).Select(x => x.Definition))
                    : await store.CompositeKeepReportsAsync(input.DatabaseFlag.IsNotEmpty() ? input.DatabaseFlag : null, token)
                        .ConfigureAwait(false));
            }
            catch (NotSupportedException e)
            {
                notSupported ??= e.Message;
            }
        }

        if (input.ProjectionFlag.IsNotEmpty())
        {
            reports.RemoveAll(x => !x.Name.EqualsIgnoreCase(input.ProjectionFlag));
        }

        if (reports.Count == 0)
        {
            return fail(input, notSupported ?? (recorded != null
                ? $"Nothing to report: no composite projection of this application is in {input.AgainstFlag}."
                : "Nothing to report: no database has recorded a definition of a composite projection of this application."));
        }

        writeJson(input, reports);
        _view.WriteReport(string.Join("\n\n", reports.Select(x => describe(x, selected.Length > 1))));

        return true;
    }

    private static string describe(CompositeKeepReport report, bool severalStores)
        => severalStores && report.Store != null ? $"[{report.Store}]\n{report.Describe()}" : report.Describe();

    // Whoever reads the file must not find what an earlier call wrote
    private bool fail(ProjectionInput input, string message)
    {
        _view.WriteError(message);
        writeJson(input, []);
        return false;
    }

    private static void writeJson(ProjectionInput input, IReadOnlyList<CompositeKeepReport> reports)
    {
        if (input.JsonFlag.IsNotEmpty()) File.WriteAllText(input.JsonFlag!, CompositeKeepReport.ToJson(reports));
    }
}

internal class CompositeKeepReportView : ICompositeKeepReportView
{
    // Not through Spectre, which wraps at the width of the console
    public void WriteReport(string text) => Console.Out.WriteLine(text);

    public void WriteError(string message) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(message)}[/]");
}
