using JasperFx.Core;
using JasperFx.Events.Projections.Definitions;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

/// <summary>
/// What the fingerprint action writes to the operator. Split out so the action can be tested.
/// </summary>
public interface IProjectionFingerprintView
{
    void WriteDefinitions(ProjectionDefinitionLock definitions);
    void WriteCheck(ProjectionDefinitionCheck check, bool failed);
    void WriteMessage(string message);
    void WriteError(string message);
}

/// <summary>
/// <c>projections fingerprint</c> (jasperfx#1575): print the definition of every projection in the application,
/// write them to a lock file with <c>--write</c>, or compare the build with a lock file with <c>--check</c> and
/// fail when they differ. It asks each event store for <see cref="IEventStore.ProjectionDefinitions" /> and
/// nothing else: no database is opened, no daemon is started and the host is never started.
/// </summary>
/// <remarks>
/// The check is for a pull request. A change to a projection that leaves the lock file as it was fails the
/// build, and the output says, per projection, which components changed and what the change needs: nothing, a
/// backfill of a member, a re-fold, or a new version.
/// </remarks>
public class ProjectionFingerprintController
{
    private readonly IReadOnlyList<IEventStore> _stores;
    private readonly IProjectionFingerprintView _view;

    public ProjectionFingerprintController(IReadOnlyList<IEventStore> stores, IProjectionFingerprintView view)
    {
        _stores = stores;
        _view = view;
    }

    public bool Execute(ProjectionInput input)
    {
        if (input.WriteFlag.IsNotEmpty() && input.CheckFlag.IsNotEmpty())
        {
            _view.WriteError("Use either --write or --check, not both.");
            return false;
        }

        if (input.TenantFlag.IsNotEmpty() || input.DatabaseFlag.IsNotEmpty())
        {
            _view.WriteError("A projection's definition is the same for every database and tenant, so --tenant and --database don't apply.");
            return false;
        }

        var filtered = input.ProjectionFlag.IsNotEmpty() || (_stores.Count > 1 && input.StoreFlag.IsNotEmpty());
        if (filtered && (input.WriteFlag.IsNotEmpty() || input.CheckFlag.IsNotEmpty()))
        {
            _view.WriteError("A lock file holds every projection of the application, so --projection and --store don't apply with --write or --check.");
            return false;
        }

        IEnumerable<IEventStore> stores = _stores;
        if (_stores.Count > 1 && input.StoreFlag.IsNotEmpty())
        {
            stores = stores.Where(x => ProjectionSelection.MatchesStore(x.Subject, input.StoreFlag));
        }

        var selected = stores.ToArray();
        if (selected.Length == 0)
        {
            _view.WriteError("No event store in this application matches.");
            return false;
        }

        ProjectionDefinitionLock current;
        try
        {
            current = ProjectionDefinitionLock.For(selected);
        }
        catch (NotSupportedException e)
        {
            _view.WriteError(e.Message);
            return false;
        }

        if (input.WriteFlag.IsNotEmpty())
        {
            current.WriteTo(input.WriteFlag);
            _view.WriteMessage($"Wrote the definitions of {current.Entries.Count} projection(s) to {input.WriteFlag}");
            return true;
        }

        if (input.CheckFlag.IsNotEmpty())
        {
            ProjectionDefinitionLock recorded;
            try
            {
                recorded = ProjectionDefinitionLock.ReadFrom(input.CheckFlag);
            }
            catch (Exception e) when (e is FileNotFoundException or FormatException)
            {
                _view.WriteError(e.Message);
                return false;
            }

            var check = current.CheckAgainst(recorded);
            var failed = check.Fails(input.FailOnFlag);
            _view.WriteCheck(check, failed);

            if (failed)
            {
                _view.WriteMessage(
                    $"When the change is intended, bump the version of the projection where the answer asks for it, then write the lock file again: projections fingerprint --write {input.CheckFlag}");
            }

            return !failed;
        }

        if (input.ProjectionFlag.IsNotEmpty())
        {
            current = new ProjectionDefinitionLock(current.Entries.Where(x => x.Definition.Name.EqualsIgnoreCase(input.ProjectionFlag)));
            if (current.Entries.Count == 0)
            {
                _view.WriteError($"No projection named '{input.ProjectionFlag}' is registered.");
                return false;
            }
        }

        _view.WriteDefinitions(current);
        return true;
    }
}

internal class ProjectionFingerprintView : IProjectionFingerprintView
{
    public void WriteDefinitions(ProjectionDefinitionLock definitions)
    {
        if (definitions.Entries.Count == 0)
        {
            AnsiConsole.MarkupLine("[gray]No projections are registered.[/]");
            return;
        }

        var severalStores = definitions.Entries.Select(x => x.Store).Distinct().Count() > 1;

        foreach (var entry in definitions.Entries)
        {
            writeDefinition(entry.Definition, severalStores ? $"[[{Markup.Escape(entry.Store)}]] " : string.Empty, string.Empty);
        }
    }

    private static void writeDefinition(ProjectionDefinition definition, string prefix, string indent)
    {
        var code = definition.Code switch
        {
            ProjectionCodeVisibility.Visible => "[green]code visible[/]",
            ProjectionCodeVisibility.Partial => "[yellow]code partly visible[/]",
            _ => "[yellow]code not visible[/]"
        };

        AnsiConsole.MarkupLine($"{indent}{prefix}[bold]{Markup.Escape(definition.Name)}[/] (version {definition.Version}), {code}");

        foreach (var note in definition.CodeNotes)
        {
            AnsiConsole.MarkupLine($"{indent}  [yellow]{Markup.Escape(note)}[/]");
        }

        foreach (var component in definition.Components)
        {
            AnsiConsole.MarkupLine($"{indent}  {Markup.Escape(component.Key)} = {Markup.Escape(component.Value)}");
        }

        foreach (var member in definition.Members)
        {
            writeDefinition(member, string.Empty, indent + "  ");
        }

        AnsiConsole.WriteLine();
    }

    public void WriteCheck(ProjectionDefinitionCheck check, bool failed)
    {
        // Plain text: the report goes to a CI log as often as to a terminal
        Console.Out.Write(check.Describe());

        if (failed)
        {
            AnsiConsole.MarkupLine("[red]The projection definitions differ from the lock file.[/]");
        }
        else if (check.HasDifferences)
        {
            AnsiConsole.MarkupLine("[yellow]The projection definitions differ from the lock file, by less than --fail-on asks for.[/]");
        }
    }

    public void WriteMessage(string message) => AnsiConsole.MarkupLine($"[gray]{Markup.Escape(message)}[/]");

    public void WriteError(string message) => AnsiConsole.MarkupLine($"[red]{Markup.Escape(message)}[/]");
}
