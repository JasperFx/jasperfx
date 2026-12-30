using System.Text;
using System.Text.Json;

namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// What makes a check of projection definitions fail (jasperfx#1575).
/// </summary>
public enum ProjectionCheckFailOn
{
    /// <summary>Any difference from the lock file, also one that needs nothing. The default.</summary>
    Any,

    /// <summary>Only a change that needs a re-fold or a new version.</summary>
    Refold,

    /// <summary>Only a change that needs a new version.</summary>
    NewVersion
}

/// <summary>
/// The definitions of every projection of an application, as a file that is checked in (jasperfx#1575). A build
/// is compared with the file by <see cref="CheckAgainst" />: a pull request that changes a projection without
/// touching the file fails, and the diff of the file tells a reviewer what kind of change it is.
/// </summary>
/// <remarks>
/// The file is JSON with keys in ordinal order and one component per line, and it is the same text for the same
/// definitions on every machine. Building it needs no database.
/// </remarks>
public sealed class ProjectionDefinitionLock
{
    /// <summary>The format of the file. Not the hashing scheme: each definition carries its own.</summary>
    public const int CurrentFormat = 1;

    /// <summary>The conventional name of the file.</summary>
    public const string DefaultFileName = "projections.lock.json";

    private readonly List<Entry> _entries;

    /// <summary>One projection of one event store.</summary>
    /// <param name="Store">The store, as its <see cref="IEventStore.Subject" />.</param>
    /// <param name="Definition">The projection's definition.</param>
    public sealed record Entry(string Store, ProjectionDefinition Definition);

    public ProjectionDefinitionLock(IEnumerable<Entry> entries)
    {
        _entries = entries
            .OrderBy(x => x.Store, StringComparer.Ordinal)
            .ThenBy(x => x.Definition.Name, StringComparer.Ordinal)
            .ThenBy(x => x.Definition.Version)
            .ToList();
    }

    /// <summary>Every projection, by store, name and version.</summary>
    public IReadOnlyList<Entry> Entries => _entries;

    /// <summary>
    /// The definitions of every projection registered with these event stores. No database is touched.
    /// </summary>
    public static ProjectionDefinitionLock For(IEnumerable<IEventStore> stores)
    {
        var entries = new List<Entry>();
        foreach (var store in stores)
        {
            var subject = store.Subject.ToString();
            entries.AddRange(store.ProjectionDefinitions().Select(x => new Entry(subject, x)));
        }

        return new ProjectionDefinitionLock(entries);
    }

    /// <inheritdoc cref="For(IEnumerable{IEventStore})" />
    public static ProjectionDefinitionLock For(params IEventStore[] stores) => For((IEnumerable<IEventStore>)stores);

    /// <summary>The file's text. Ends with a line feed.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ProjectionDefinition.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", CurrentFormat);
            writer.WriteStartArray("projections");

            foreach (var entry in _entries) entry.Definition.WriteTo(writer, entry.Store);

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length) + "\n";
    }

    /// <summary>Read the text of a lock file.</summary>
    /// <exception cref="FormatException">The text is not a lock file this version can read.</exception>
    public static ProjectionDefinitionLock Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("projections", out var projections) ||
                projections.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("A projection lock file is a JSON object with a \"projections\" array.");
            }

            if (root.TryGetProperty("format", out var format) && format.TryGetInt32(out var number) && number > CurrentFormat)
            {
                throw new FormatException(
                    $"This projection lock file has format {number}. This version of JasperFx.Events reads format {CurrentFormat}: write the file again with the version that checks it.");
            }

            var entries = new List<Entry>();
            foreach (var element in projections.EnumerateArray())
            {
                var store = element.TryGetProperty("store", out var storeElement) ? storeElement.GetString() ?? string.Empty : string.Empty;
                entries.Add(new Entry(store, ProjectionDefinition.ReadFrom(element)));
            }

            return new ProjectionDefinitionLock(entries);
        }
        catch (JsonException e)
        {
            throw new FormatException("This is not a projection lock file: " + e.Message, e);
        }
    }

    /// <summary>Write the file as UTF-8 without a byte order mark, creating its directory if needed.</summary>
    public void WriteTo(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        File.WriteAllText(path, ToJson(), new UTF8Encoding(false));
    }

    /// <summary>Read a lock file.</summary>
    /// <exception cref="FileNotFoundException">There is no file at <paramref name="path" />.</exception>
    public static ProjectionDefinitionLock ReadFrom(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"There is no projection lock file at {Path.GetFullPath(path)}. Write one with: projections definitions --write {path}", path);
        }

        return Parse(File.ReadAllText(path));
    }

    /// <summary>
    /// Compare these definitions, the ones of this build, with the ones recorded in a lock file.
    /// </summary>
    public ProjectionDefinitionCheck CheckAgainst(ProjectionDefinitionLock recorded)
    {
        var results = new List<ProjectionDefinitionCheck.Result>();

        var keys = _entries.Select(x => (x.Store, x.Definition.Name))
            .Union(recorded._entries.Select(x => (x.Store, x.Definition.Name)))
            .OrderBy(x => x.Store, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal);

        foreach (var (store, name) in keys)
        {
            var before = pick(recorded._entries, store, name);
            var after = pick(_entries, store, name);

            results.Add(new ProjectionDefinitionCheck.Result(store, ProjectionDefinitionComparison.Compare(before, after)));
        }

        return new ProjectionDefinitionCheck(results);
    }

    // A lock file holds one version of a projection. Where a build registers two side by side (blue/green), the
    // highest is the one a change is made to.
    private static ProjectionDefinition? pick(List<Entry> entries, string store, string name)
    {
        return entries.Where(x => x.Store == store && x.Definition.Name == name)
            .OrderByDescending(x => x.Definition.Version)
            .Select(x => x.Definition)
            .FirstOrDefault();
    }
}

/// <summary>
/// The result of comparing a build's projection definitions with a lock file (jasperfx#1575).
/// </summary>
public sealed class ProjectionDefinitionCheck
{
    /// <summary>One projection of one store, compared.</summary>
    public sealed record Result(string Store, ProjectionDefinitionComparison Comparison);

    internal ProjectionDefinitionCheck(IReadOnlyList<Result> results)
    {
        Results = results;
    }

    /// <summary>Every projection in the build or in the lock file, the same ones included.</summary>
    public IReadOnlyList<Result> Results { get; }

    /// <summary>The projections that differ from the lock file.</summary>
    public IEnumerable<Result> Differences => Results.Where(x => !x.Comparison.IsSame);

    /// <summary>Does any projection differ from the lock file?</summary>
    public bool HasDifferences => Results.Any(x => !x.Comparison.IsSame);

    /// <summary>The most any projection needs.</summary>
    public ProjectionChangeAnswer WorstAnswer =>
        Results.Select(x => x.Comparison.Answer).DefaultIfEmpty(ProjectionChangeAnswer.Nothing)
            .MaxBy(ProjectionDefinitionComparison.Rank);

    /// <summary>Does the check fail under this rule?</summary>
    public bool Fails(ProjectionCheckFailOn failOn = ProjectionCheckFailOn.Any) => failOn switch
    {
        ProjectionCheckFailOn.Any => HasDifferences,
        ProjectionCheckFailOn.Refold => WorstAnswer >= ProjectionChangeAnswer.Refold,
        _ => WorstAnswer >= ProjectionChangeAnswer.NewVersion
    };

    /// <summary>
    /// The report: per projection that differs, the components that changed and the answer, then what the check
    /// cannot see. One line when nothing differs.
    /// </summary>
    public string Describe()
    {
        var builder = new StringBuilder();
        var differences = Differences.Where(x => !x.Comparison.OnlyTheFormatDiffers).ToArray();
        var earlierFormat = Differences.Where(x => x.Comparison.OnlyTheFormatDiffers).Select(x => x.Comparison.Name).ToArray();

        if (differences.Length == 0)
        {
            if (earlierFormat.Length > 0) builder.Append(Results.Count - earlierFormat.Length).Append(" of ");
            builder.Append(Results.Count).Append(" projection definition(s) match the lock file.\n");
        }
        else
        {
            builder.Append(differences.Length).Append(" of ").Append(Results.Count)
                .Append(" projection definition(s) differ from the lock file.\n");

            var severalStores = Results.Select(x => x.Store).Distinct().Count() > 1;

            foreach (var difference in differences)
            {
                builder.Append('\n');
                if (severalStores) builder.Append('[').Append(difference.Store).Append("] ");
                builder.Append(difference.Comparison.Describe()).Append('\n');
            }

            builder.Append('\n').Append("Most needed: ").Append(ProjectionDefinitionComparison.Label(WorstAnswer)).Append(".\n");
        }

        // Once for all of them: an upgrade does this to every projection with code
        if (earlierFormat.Length > 0)
        {
            builder.Append('\n').Append(earlierFormat.Length).Append(" projection definition(s) were recorded by another version of JasperFx.Events, which hashes code differently: ")
                .Append(string.Join(", ", earlierFormat))
                .Append(".\nTheir structure is the same. Whether their code changed can't be told, so write the file again from code that is deployed, and compare your changes with that.\n\n");
        }

        // A difference prints its own notes
        var recordedEarlier = Results.Where(x => x.Comparison.IsSame &&
                                                 x.Comparison.Notes.Contains(ProjectionDefinitionComparison.RecordedEarlier))
            .Select(x => x.Comparison.Name).ToArray();
        if (recordedEarlier.Length > 0)
        {
            builder.Append(string.Join(", ", recordedEarlier)).Append(": ")
                .Append(ProjectionDefinitionComparison.RecordedEarlier).Append('\n');
        }

        builder.Append(ProjectionDefinitionComparison.BlindSpots).Append('\n');

        return builder.ToString();
    }

    public override string ToString() => Describe();
}
