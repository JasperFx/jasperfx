using System.Text;
using System.Text.Json;
using JasperFx.Events.Subscriptions;

namespace JasperFx.Events.Projections.Definitions;

/// <summary>Why a member of a composite projection couldn't keep its documents (marten#5247).</summary>
public enum CompositeKeepReasonKind
{
    /// <summary>The earlier version of the composite has no member of this name.</summary>
    NewMember,

    /// <summary>The member's definition isn't the one the earlier version had.</summary>
    Changed,

    /// <summary>The member was given a new version of its own.</summary>
    VersionChanged,

    /// <summary>Not all of the member's code can be compared, so a change to it can't be ruled out.</summary>
    CodeNotVisible,

    /// <summary>The earlier definition was recorded by a version that left out what has to be compared.</summary>
    NotRecorded,

    /// <summary>The member runs in another stage than before, and other members may depend on that.</summary>
    Moved,

    /// <summary>The composite itself changed in a way that reaches every member, such as its event types.</summary>
    CompositeChanged,

    /// <summary>The documents of the earlier version are a mix of two definitions.</summary>
    Mixed,

    /// <summary>An event projection, a flat table, an explicit projection or a nested composite.</summary>
    NotAnAggregation,

    /// <summary>The member is resolved from the application's container.</summary>
    RegisteredWithServices,

    /// <summary>The event store says that it can't copy this member's documents.</summary>
    NotSupportedByStore,

    /// <summary>It reads documents of a member that is rebuilt.</summary>
    Reads,

    /// <summary>A member that is rebuilt reads its documents.</summary>
    ReadBy,

    /// <summary>It writes the same documents as a member that is rebuilt.</summary>
    SameDocuments,

    /// <summary>It read documents of a member that the composite no longer has.</summary>
    ReadsRemovedMember,

    /// <summary>It could read any other member, and doesn't say whether it does.</summary>
    SaysNothingAboutReads,

    /// <summary>Another member could read it, and doesn't say whether it does.</summary>
    CouldBeRead
}

/// <summary>One reason why a member couldn't keep its documents.</summary>
/// <param name="Kind">The kind of reason.</param>
/// <param name="Text">The reason for a person to read, such as <c>reads OrderReturn</c>.</param>
/// <param name="Members">The other members the reason is about, by name.</param>
public sealed record CompositeKeepReason(
    CompositeKeepReasonKind Kind,
    string Text,
    IReadOnlyList<string> Members);

/// <summary>One member of a composite in a <see cref="CompositeKeepReport" />.</summary>
/// <param name="Name">The member's name.</param>
/// <param name="Stage">The stage it runs in now.</param>
/// <param name="CouldKeep">Could it keep the documents of the earlier version?</param>
/// <param name="CouldKeepOnceDeclared">
/// Could it, when every member that says nothing about its reads said <see cref="AsyncOptions.ReadsNoOtherMember" />?
/// That is the best case: a member that turns out to read another one takes that one with it.
/// </param>
/// <param name="ConnectedTo">The members it reads, is read by, or shares documents with, as far as that is known.</param>
/// <param name="CouldReadBecause">
/// How it could read documents of other members, when it doesn't say whether it does. Null when it says so, or can't.
/// </param>
/// <param name="Reasons">Why it couldn't keep its documents. Empty when it could.</param>
public sealed record CompositeMemberKeepReport(
    string Name,
    int Stage,
    bool CouldKeep,
    bool CouldKeepOnceDeclared,
    IReadOnlyList<string> ConnectedTo,
    string? CouldReadBecause,
    IReadOnlyList<CompositeKeepReason> Reasons);

/// <summary>
/// Which members of a composite projection could keep their documents when it gets a new version, and why the others
/// couldn't (marten#5247). <b>It only reports.</b> Nothing keeps documents because of it: a new version of a composite
/// still rebuilds every member. See <see cref="NothingIsKept" />.
/// </summary>
/// <remarks>
/// It compares the composite of this build with the definition of an earlier version, from a lock file or from a
/// database, so it can be read before the build is deployed. A member can only keep its documents together with every
/// member it is connected with by reads, in either direction and whatever their stages.
/// </remarks>
/// <param name="Store">The event store, as its <see cref="IEventStore.Subject" />, when known.</param>
/// <param name="Database">The database the earlier definition came from, or null for a lock file.</param>
/// <param name="Name">The composite's name.</param>
/// <param name="FromVersion">The version it is compared with.</param>
/// <param name="ToVersion">
/// The version of this build. The same as <paramref name="FromVersion" /> when it wasn't raised yet: the report is then
/// about the next one.
/// </param>
/// <param name="Members">Every member of this build, by stage and name.</param>
/// <param name="Notes">What the report takes for granted, and declarations that look wrong.</param>
public sealed record CompositeKeepReport(
    string? Store,
    string? Database,
    string Name,
    uint FromVersion,
    uint ToVersion,
    IReadOnlyList<CompositeMemberKeepReport> Members,
    IReadOnlyList<string> Notes)
{
    /// <summary>What every report says first, so that nobody takes the numbers for something that happens.</summary>
    public const string NothingIsKept =
        "Nothing is kept yet. This is only a report: a new version of a composite still rebuilds every member.";

    /// <summary>Do the members in this report really keep their documents? Not in this version.</summary>
    public bool KeepsDocuments => false;

    /// <summary>How many members could keep their documents.</summary>
    public int CouldKeep => Members.Count(x => x.CouldKeep);

    /// <summary>
    /// How many at most, when the members that say nothing about their reads said that they read no other member.
    /// </summary>
    public int CouldKeepOnceDeclared => Members.Count(x => x.CouldKeepOnceDeclared);

    /// <summary>
    /// The report on one composite against an earlier definition of it. Null when <paramref name="source" /> is no
    /// composite projection. It touches no database.
    /// </summary>
    /// <param name="source">The composite as this build registers it.</param>
    /// <param name="earlier">Its definition at an earlier version, or at the same one.</param>
    /// <param name="mixed">The documents of the earlier version are a mix of two definitions (marten#6006).</param>
    /// <param name="whyNot">
    /// The event store's own reason why it couldn't copy the documents of a member, or null when it could. It is asked
    /// for aggregations only.
    /// </param>
    public static CompositeKeepReport? For(ISubscriptionSource source, ProjectionDefinition earlier, bool mixed = false,
        Func<ISubscriptionSource, string?>? whyNot = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(earlier);

        return source is ICompositeWithMembers composite
            ? new CompositeKeepAnalysis(source, composite, earlier, mixed, whyNot).Run()
            : null;
    }

    /// <summary>
    /// The reports on every composite in <paramref name="sources" /> that has an earlier definition in
    /// <paramref name="earlier" />. Each is compared with its highest version below this build's, or with the same
    /// version when there is none below.
    /// </summary>
    public static IReadOnlyList<CompositeKeepReport> ForAll(IEnumerable<ISubscriptionSource> sources,
        IEnumerable<ProjectionDefinition> earlier, Func<ISubscriptionSource, string?>? whyNot = null)
    {
        var definitions = earlier.ToArray();
        var reports = new List<CompositeKeepReport>();
        foreach (var source in composites(sources))
        {
            if (PickEarlier(definitions, x => x, source) is { } before && For(source, before, false, whyNot) is { } report)
            {
                reports.Add(report);
            }
        }

        return reports;
    }

    /// <summary>The composites among these sources, by name and version, each once.</summary>
    private static IEnumerable<ISubscriptionSource> composites(IEnumerable<ISubscriptionSource> sources)
        => sources.Where(x => x is ICompositeWithMembers)
            .DistinctBy(x => (x.Name, x.Version))
            .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Version);

    /// <summary>
    /// Of several recorded definitions, the one a composite is compared with: its highest version below this build's, or
    /// the same version when there is none below.
    /// </summary>
    public static T? PickEarlier<T>(IEnumerable<T> recorded, Func<T, ProjectionDefinition> definitionOf,
        ISubscriptionSource composite) where T : class
    {
        return recorded
            .Where(x => definitionOf(x).Name == composite.Name && definitionOf(x).Version <= composite.Version)
            .OrderBy(x => definitionOf(x).Version == composite.Version)
            .ThenByDescending(x => definitionOf(x).Version)
            .FirstOrDefault();
    }

    /// <summary>The report as text. The first lines say that nothing is kept yet.</summary>
    public string Describe()
    {
        var builder = new StringBuilder();
        var to = FromVersion == ToVersion ? "the next version" : ToVersion.ToString();

        builder.Append(Name).Append(' ').Append(FromVersion).Append(" -> ").Append(to).Append(": ")
            .Append(CouldKeep).Append(" of ").Append(Members.Count).Append(" members could keep their documents");
        if (Database != null) builder.Append(" in database ").Append(Database);
        builder.Append(".\n").Append(NothingIsKept).Append('\n');

        var rebuilt = Members.Where(x => !x.CouldKeep).ToArray();
        var kept = Members.Where(x => x.CouldKeep).ToArray();
        var width = Members.Count == 0 ? 0 : Members.Max(x => x.Name.Length);

        if (rebuilt.Length > 0)
        {
            builder.Append("Couldn't keep them:\n");
            foreach (var member in rebuilt)
            {
                builder.Append("  ").Append(member.Name.PadRight(width + 2))
                    .Append(string.Join("; ", member.Reasons.Select(x => x.Text))).Append('\n');
            }
        }

        if (kept.Length > 0)
        {
            builder.Append("Could keep them: ").Append(string.Join(", ", kept.Select(x => x.Name))).Append('\n');
        }

        var silent = Members.Where(x => x.CouldReadBecause != null).ToArray();
        if (silent.Length > 0)
        {
            if (CouldKeepOnceDeclared > CouldKeep)
            {
                builder.Append("At most ").Append(CouldKeepOnceDeclared).Append(" of ").Append(Members.Count)
                    .Append(" could, once these members say what they read:\n");
            }
            else
            {
                builder.Append("These members don't say what they read:\n");
            }

            foreach (var member in silent)
            {
                builder.Append("  ").Append(member.Name.PadRight(width + 2)).Append(member.CouldReadBecause).Append('\n');
            }

            builder.Append("  ").Append(HowToDeclare).Append('\n');
        }

        foreach (var note in Notes) builder.Append("Note: ").Append(note).Append('\n');

        return builder.ToString().TrimEnd('\n');
    }

    internal const string HowToDeclare =
        $"Say it on the member's options, with {nameof(AsyncOptions.ReadsDocumentsOf)}<T>() for each document type it reads that another member writes, or with {nameof(AsyncOptions.ReadsNoOtherMember)}().";

    public override string ToString() => Describe();

    /// <summary>These reports as one JSON object, for a script or a monitoring tool.</summary>
    public static string ToJson(IEnumerable<CompositeKeepReport> reports)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ProjectionDefinition.WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", 1);
            writer.WriteBoolean("keepsDocuments", false);
            writer.WriteString("message", NothingIsKept);
            writer.WriteStartArray("composites");
            foreach (var report in reports) report.writeTo(writer);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private void writeTo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        if (Store != null) writer.WriteString("store", Store);
        if (Database != null) writer.WriteString("database", Database);
        writer.WriteString("name", Name);
        writer.WriteNumber("fromVersion", FromVersion);
        writer.WriteNumber("toVersion", ToVersion);
        writer.WriteBoolean("keepsDocuments", KeepsDocuments);
        writer.WriteNumber("memberCount", Members.Count);
        writer.WriteNumber("couldKeep", CouldKeep);
        writer.WriteNumber("couldKeepOnceDeclared", CouldKeepOnceDeclared);

        writer.WriteStartArray("members");
        foreach (var member in Members)
        {
            writer.WriteStartObject();
            writer.WriteString("name", member.Name);
            writer.WriteNumber("stage", member.Stage);
            writer.WriteBoolean("couldKeep", member.CouldKeep);
            writer.WriteBoolean("couldKeepOnceDeclared", member.CouldKeepOnceDeclared);
            writeNames(writer, "connectedTo", member.ConnectedTo);
            if (member.CouldReadBecause != null) writer.WriteString("couldReadBecause", member.CouldReadBecause);

            writer.WriteStartArray("reasons");
            foreach (var reason in member.Reasons)
            {
                writer.WriteStartObject();
                writer.WriteString("kind", reason.Kind.ToString());
                writer.WriteString("text", reason.Text);
                writeNames(writer, "members", reason.Members);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
        writeNames(writer, "notes", Notes);
        writer.WriteEndObject();
    }

    private static void writeNames(Utf8JsonWriter writer, string property, IReadOnlyList<string> names)
    {
        writer.WriteStartArray(property);
        foreach (var name in names) writer.WriteStringValue(name);
        writer.WriteEndArray();
    }
}
