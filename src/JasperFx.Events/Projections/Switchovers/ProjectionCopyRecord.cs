using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.Events.Projections.Definitions;

namespace JasperFx.Events.Projections.Switchovers;

/// <summary>
///     What is going on with the second set of tables of a projection (jasperfx#1572).
/// </summary>
public enum ProjectionCopyState
{
    /// <summary>
    ///     The tables that are not live are being filled, or are following the live shards. The live shards run as
    ///     usual. The copy stays here until somebody starts the switch.
    /// </summary>
    Building,

    /// <summary>
    ///     A switch was started. The live shards are held until it is done or given up.
    /// </summary>
    Switching,

    /// <summary>
    ///     The tables were switched. The ones that were live before are kept until they are dropped.
    /// </summary>
    Switched,

    /// <summary>
    ///     The tables that are not live are being dropped.
    /// </summary>
    Removing
}

/// <summary>
///     Which set of tables takes over at the switch.
/// </summary>
public enum ProjectionCopyDirection
{
    /// <summary>The new copy takes over from the tables that were live when it was started.</summary>
    Forward,

    /// <summary>The retired tables take over again.</summary>
    Back
}

/// <summary>
///     Who starts the switch once a copy is ready.
/// </summary>
public enum ProjectionSwitchMode
{
    /// <summary>
    ///     A person, from the command line or through <see cref="ProjectionSwitchovers" />. The default. Every event is
    ///     processed twice, for the live tables and for the copy, until somebody switches or abandons the copy.
    /// </summary>
    Held,

    /// <summary>The nodes that run the projection, as soon as the copy is ready.</summary>
    WhenReady
}

/// <summary>
///     How a switch, or the attempt at one, ended.
/// </summary>
public sealed record ProjectionSwitchAttempt
{
    public required Guid SwitchId { get; init; }
    public required ProjectionCopyDirection Direction { get; init; }
    public DateTimeOffset RequestedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }

    /// <summary>
    ///     Who asked for it: the caller's name, or the machine and process of a caller that gave none. For a switch that
    ///     a node began by itself, that node. Null in an attempt that an older version wrote.
    /// </summary>
    public string? RequestedBy { get; init; }

    /// <summary>The switch went through. False when it was refused, given up or ran out of time.</summary>
    public required bool Switched { get; init; }

    /// <summary>Why it did not go through.</summary>
    public IReadOnlyList<ProjectionCopyProblem> Problems { get; init; } = [];

    /// <summary>What somebody should know about it, whether it went through or not.</summary>
    public IReadOnlyList<ProjectionCopyProblem> Notices { get; init; } = [];
}

/// <summary>
///     A member of a composite projection that has a copy. It has progression rows of its own.
/// </summary>
public sealed record ProjectionCopyMember(string Name, uint Version);

/// <summary>
///     How the documents of the copy differed from the live ones the last time they were compared
///     (<see cref="IProjectionCopyStorage.CompareDocumentsAsync" />).
/// </summary>
public sealed record ProjectionCopyComparison
{
    public DateTimeOffset ComparedAt { get; init; }
    public IReadOnlyList<ProjectionCopyProblem> Notices { get; init; } = [];
}

/// <summary>
///     The one record that a store keeps in a database for a projection version while it has a second set of tables
///     (jasperfx#1572). Every node reads it, and every change goes through
///     <see cref="IProjectionCopyStorage.TryUpdateAsync" />. A store writes <see cref="ProjectionName" />,
///     <see cref="Version" /> and <see cref="Revision" /> into columns and the rest as <see cref="ToJson" />.
/// </summary>
public sealed record ProjectionCopyRecord
{
    public required string ProjectionName { get; init; }
    public required uint Version { get; init; }

    /// <summary>
    ///     Counts the changes of the record. The store's column is the one that counts, so a store sets this from the
    ///     column after <see cref="FromJson" />.
    /// </summary>
    public long Revision { get; init; }

    /// <summary>One copy, from its start until its tables are dropped.</summary>
    public Guid CopyId { get; init; }

    /// <summary>
    ///     The members of a composite projection, which is copied and switched as a whole. Empty for any other projection.
    /// </summary>
    public IReadOnlyList<ProjectionCopyMember> Members { get; init; } = [];

    public ProjectionCopyState State { get; init; }
    public ProjectionCopyDirection Direction { get; init; }
    public ProjectionSwitchMode SwitchMode { get; init; }

    /// <summary>
    ///     The most events a shard of the copy may be behind when a switch begins. Counts events, not time.
    /// </summary>
    public long MaxGap { get; init; } = SwitchoverOptions.DefaultMaxGap;

    /// <summary>How long the live shards may be held until every shard of the copy has caught up.</summary>
    public TimeSpan CatchUpTimeout { get; init; } = SwitchoverOptions.DefaultCatchUpTimeout;

    /// <summary>How long the store's switch may take after that.</summary>
    public TimeSpan SwitchTimeout { get; init; } = SwitchoverOptions.DefaultSwitchTimeout;

    /// <summary>See <see cref="SwitchoverOptions.CompareDocumentsAge" />.</summary>
    public TimeSpan CompareDocumentsAge { get; init; } = SwitchoverOptions.DefaultCompareDocumentsAge;

    /// <summary>See <see cref="SwitchoverOptions.CompareDocumentsTimeout" />.</summary>
    public TimeSpan CompareDocumentsTimeout { get; init; } = SwitchoverOptions.DefaultCompareDocumentsTimeout;

    public DateTimeOffset StartedAt { get; init; }
    public string? StartedBy { get; init; }

    /// <summary>Since when the copy has been ready for the switch, or null while it isn't.</summary>
    public DateTimeOffset? ReadySince { get; init; }

    public Guid? SwitchId { get; init; }
    public DateTimeOffset? SwitchRequestedAt { get; init; }
    public string? SwitchRequestedBy { get; init; }
    public DateTimeOffset? SwitchedAt { get; init; }

    /// <summary>Who asked for the last switch that went through. A node, when the switch began by itself.</summary>
    public string? SwitchedBy { get; init; }

    /// <summary>Who set <see cref="SwitchMode" /> last, with the start, a change or going back.</summary>
    public string? SwitchModeSetBy { get; init; }

    public DateTimeOffset? SwitchModeSetAt { get; init; }

    /// <summary>
    ///     With <see cref="ProjectionSwitchMode.WhenReady" />: the nodes begin a switch by themselves only before this time,
    ///     by the database's clock. After it a node sets the mode to <see cref="ProjectionSwitchMode.Held" />, and this
    ///     stays to say why. A switch that began before it goes on. Null for no limit.
    /// </summary>
    public DateTimeOffset? WhenReadyUntil { get; init; }

    public ProjectionSwitchAttempt? LastAttempt { get; init; }
    public ProjectionCopyComparison? LastComparison { get; init; }

    /// <summary>
    ///     The dead letters under the names of the copy when going back began. They belong to the tables that are live
    ///     now, so they are not events that going back skipped.
    /// </summary>
    public long SkippedBefore { get; init; }

    /// <summary>
    ///     The definition that every node that runs the projection has to have, as
    ///     <see cref="ProjectionDefinition.ToJson" />. Null when the store has no definition of it.
    /// </summary>
    public string? Definition { get; init; }

    /// <summary>The definition that wrote the retired tables last.</summary>
    public string? RetiredDefinition { get; init; }

    /// <summary>The shards have to be caught up by now, or the switch is given up.</summary>
    [JsonIgnore]
    public DateTimeOffset? CatchUpDeadline => SwitchRequestedAt + CatchUpTimeout;

    /// <summary>The switch has to be done by now, or it is given up.</summary>
    [JsonIgnore]
    public DateTimeOffset? SwitchDeadline => SwitchRequestedAt + CatchUpTimeout + SwitchTimeout;

    /// <summary>Copy agents run in these states.</summary>
    [JsonIgnore]
    public bool RunsCopy => State is ProjectionCopyState.Building or ProjectionCopyState.Switching;

    public string ToJson() => JsonSerializer.Serialize(this, ProjectionCopyJson.Default.ProjectionCopyRecord);

    public static ProjectionCopyRecord FromJson(string json)
        => JsonSerializer.Deserialize(json, ProjectionCopyJson.Default.ProjectionCopyRecord)
           ?? throw new FormatException("This is not the record of a projection's copy.");

    internal bool IsFor(ShardName shard) => IsSameVersion(shard.Version, Version) && shard.ForLive().Name == ProjectionName;

    /// <summary>
    ///     A composite has version 0 as long as nobody gives it another. The names of its rows don't show that, so they are
    ///     read back with version 1.
    /// </summary>
    internal static bool IsSameVersion(uint one, uint other) => RowVersion(one) == RowVersion(other);

    internal static uint RowVersion(uint version) => Math.Max(1, version);

    /// <summary>The names and versions that have progression rows: the projection, and a composite's members.</summary>
    internal IEnumerable<ProjectionCopyMember> WithMembers()
        => Members.Prepend(new ProjectionCopyMember(ProjectionName, Version));

    /// <summary>Do the nodes begin a switch by themselves at this time?</summary>
    internal bool SwitchesByItselfAt(DateTimeOffset now)
        => SwitchMode == ProjectionSwitchMode.WhenReady && !(WhenReadyUntil <= now);

    internal bool NeedsComparison(DateTimeOffset now)
        => LastComparison == null || now - LastComparison.ComparedAt > CompareDocumentsAge;
}

/// <summary>
///     Where one shard of a copy is.
/// </summary>
public enum ProjectionCopyStage
{
    /// <summary>The copy's agent doesn't run. <see cref="ProjectionCopyShard.Problem" /> says why.</summary>
    Waiting,

    /// <summary>The copy's agent runs.</summary>
    Following,

    /// <summary>The live agent is stopped for the switch, and the copy catches up.</summary>
    LiveStopped,

    /// <summary>The copy is at the position the live agent stopped at, and both are stopped.</summary>
    CaughtUp,

    /// <summary>The node runs no agent of the copy any more.</summary>
    Released,

    /// <summary>
    ///     The copy's documents are built one identity at a time (<see cref="RebuildStrategy.ByIdentity" />), up to where the
    ///     live shard was at the start. The copy's position stays at 0 until all of them are done, and then it follows.
    /// </summary>
    BuildingByIdentity
}

/// <summary>
///     What the node that runs a live shard says about that shard of the copy (jasperfx#1572). Keyed by the projection,
///     its version and the identity of the live shard.
/// </summary>
public sealed record ProjectionCopyShard
{
    public required string ProjectionName { get; init; }
    public required uint Version { get; init; }

    /// <summary>The identity of the live shard, with its tenant.</summary>
    public required string ShardIdentity { get; init; }

    /// <summary>When it was written, by the database's clock. The store sets it.</summary>
    public DateTimeOffset? ReportedAt { get; init; }

    public Guid CopyId { get; init; }

    /// <summary>The switch this report belongs to, while there is one.</summary>
    public Guid? SwitchId { get; init; }

    [JsonConverter(typeof(ProjectionCopyStageConverter))]
    public ProjectionCopyStage Stage { get; init; }

    /// <summary>The last committed position of the live shard.</summary>
    public long LivePosition { get; init; }

    /// <summary>The last committed position of the copy.</summary>
    public long CopyPosition { get; init; }

    /// <summary>How long after <see cref="ReportedAt" /> this counts. The node writes it again well before that.</summary>
    public TimeSpan ValidFor { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>The node that wrote this.</summary>
    public string Node { get; init; } = string.Empty;

    /// <summary>What keeps the copy's agent from running, or went wrong with it last.</summary>
    public ProjectionCopyProblem? Problem { get; init; }

    /// <summary>
    ///     How many identities of the live shard are parked. A switch is refused while there are any, because their events
    ///     are in the copy's documents already and a replay would apply them again.
    /// </summary>
    public int ParkedCount { get; init; }

    /// <summary>What is wrong with the live shard. It doesn't keep a copy from being ready.</summary>
    public string? LiveProblem { get; init; }

    /// <summary>When the copy's agent is started again after it failed.</summary>
    public DateTimeOffset? NextTry { get; init; }

    /// <summary>
    ///     How far the live shard itself is behind the last event. Null when its agent doesn't run, and in the report of a
    ///     node that doesn't write it.
    /// </summary>
    public long? LiveGap { get; init; }

    /// <summary>
    ///     How far the copy was behind at <see cref="EarlierGapAt" />, some minutes ago. Null until it has been too far
    ///     behind for a switch for that long.
    /// </summary>
    public long? EarlierGap { get; init; }

    /// <summary>When <see cref="EarlierGap" /> was measured, by the database's clock.</summary>
    public DateTimeOffset? EarlierGapAt { get; init; }

    /// <summary>How many identities are done, in a copy that is built by identity.</summary>
    public long? IdentitiesDone { get; init; }

    /// <summary>How many there are to do, in a copy that is built by identity.</summary>
    public long? IdentitiesTotal { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, ProjectionCopyJson.Default.ProjectionCopyShard);

    public static ProjectionCopyShard FromJson(string json)
        => JsonSerializer.Deserialize(json, ProjectionCopyJson.Default.ProjectionCopyShard)
           ?? throw new FormatException("This is not the report of a copy's shard.");

    internal bool IsValidAt(DateTimeOffset now) => ReportedAt >= now - ValidFor;

    internal bool IsFor(ProjectionCopyRecord record)
        => ProjectionName == record.ProjectionName && Version == record.Version && CopyId == record.CopyId;
}

/// <summary>
///     One reason against a copy or a switch, or one thing to know about it.
/// </summary>
/// <param name="Code">Text that stays the same from release to release, for a machine. See <see cref="ProjectionCopyCodes" />.</param>
/// <param name="Message">The same for a person.</param>
public sealed record ProjectionCopyProblem(string Code, string Message)
{
    /// <summary>The projection it is about, when it isn't the one that was asked about.</summary>
    public string? Projection { get; init; }

    /// <summary>The identity of the live shard it is about, when it is about one.</summary>
    public string? Shard { get; init; }

    /// <summary>The tenant it is about, when it is about one.</summary>
    public string? Tenant { get; init; }

    /// <summary>The member of a composite projection it is about, when it is about one.</summary>
    public string? Member { get; init; }

    /// <summary>How many there are, when it is about something that can be counted, such as parked identities.</summary>
    public long? Count { get; init; }

    /// <summary>
    ///     On a notice: somebody has to look at this before the switch. A person can switch anyway, but
    ///     <see cref="ProjectionSwitchMode.WhenReady" /> doesn't.
    /// </summary>
    public bool NeedsPerson { get; init; }

    internal ProjectionCopyProblem On(ShardName shard) => this with { Shard = shard.Identity, Tenant = shard.TenantId };

    public override string ToString() => Shard == null ? $"{Message} ({Code})" : $"{Shard}: {Message} ({Code})";
}

/// <summary>
///     The codes that JasperFx gives a <see cref="ProjectionCopyProblem" />. A store has more of its own.
/// </summary>
public static class ProjectionCopyCodes
{
    public const string NotSupported = "not-supported";
    public const string UnknownProjection = "unknown-projection";
    public const string UnsupportedProjection = "unsupported-projection";
    public const string CopyExists = "copy-exists";
    public const string NoCopy = "no-copy";
    public const string WrongState = "wrong-state";
    public const string NotReported = "not-reported";
    public const string CopyNotRunning = "copy-not-running";
    public const string LiveNotRunning = "live-not-running";
    public const string Behind = "behind";
    public const string DefinitionDiffers = "definition-differs";
    public const string DefinitionNotVisible = "definition-not-visible";
    public const string NotCaughtUp = "not-caught-up";
    public const string NotSamePosition = "not-same-position";
    public const string MemberPositionsSet = "member-positions-set";
    public const string ParkedIdentities = "parked-identities";
    public const string TimedOut = "timed-out";
    public const string WaitingForOtherDatabases = "waiting-for-other-databases";
    public const string Error = "error";
    public const string SkippedEvents = "skipped-events";
    public const string DocumentsOnlyInCopy = "documents-only-in-copy";
    public const string DocumentsOnlyInLive = "documents-only-in-live";
    public const string DocumentsNotCompared = "documents-not-compared";
    public const string OwnSessions = "own-sessions";
    public const string NeedsPerson = "needs-person";
    public const string DeadlinePassed = "deadline-passed";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProjectionCopyRecord))]
[JsonSerializable(typeof(ProjectionCopyShard))]
[JsonSerializable(typeof(ProjectionSwitchoverStatus[]))]
[JsonSerializable(typeof(ProjectionSwitchoverResult[]))]
[JsonSerializable(typeof(ProjectionSwitchoverProtection[]))]
internal sealed partial class ProjectionCopyJson : JsonSerializerContext;

/// <summary>
///     During a rolling deployment a node reads the reports of nodes on a later version. A stage it doesn't know counts as
///     <see cref="ProjectionCopyStage.Waiting" />, so the copy isn't ready. Failing to read it would keep every live shard
///     of this node from starting, because each start reads the reports.
/// </summary>
internal sealed class ProjectionCopyStageConverter : JsonConverter<ProjectionCopyStage>
{
    public override ProjectionCopyStage Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType == JsonTokenType.String && Enum.TryParse<ProjectionCopyStage>(reader.GetString(), out var stage) &&
           Enum.IsDefined(stage)
            ? stage
            : ProjectionCopyStage.Waiting;

    public override void Write(Utf8JsonWriter writer, ProjectionCopyStage value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}
