using JasperFx.CommandLine;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

public enum ProjectionAction
{
    list,
    rebuild,
    run,

    /// <summary>
    /// See, pin, set or clear a projection's persisted start floor (jasperfx#1205)
    /// </summary>
    floor,

    /// <summary>
    /// List parked identities, or ask for a replay or discard of them (marten#6003)
    /// </summary>
    parked,

    /// <summary>
    /// Release a projection version that was registered with StartWhenReleased() (marten#6420)
    /// </summary>
    release,

    /// <summary>
    /// List the projection versions registered with StartWhenReleased() and whether they are held (marten#6420)
    /// </summary>
    rollouts,

    /// <summary>
    /// The earlier name of <see cref="definitions" />, which does the same. Build scripts use it, so it
    /// stays, but the help doesn't show it
    /// </summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    fingerprint,

    /// <summary>
    /// slice-index: show what a projection's slice index is good for, or fill it for old events (jasperfx#1571)
    /// </summary>
    slice_index,

    /// <summary>
    /// Build a projection's tables a second time beside the live ones and switch over to them (jasperfx#1572)
    /// </summary>
    switchover,

    /// <summary>
    /// Print every projection's definition, write them to a lock file, or check the build against one
    /// (jasperfx#1575). No database is opened
    /// </summary>
    definitions
}

public class ProjectionInput: NetCoreInput
{
    [Description("Action to execute. Default is to run continuously")]
    public ProjectionAction Action { get; set; } = ProjectionAction.run;

    [Description("The projection to act on. The same as --projection")]
    public string? ProjectionName { get; set; }

    [Description("If specified, only run or rebuild the named projection")]
    public string? ProjectionFlag { get; set; }

    [Description("If specified, only execute against the named event store by a subject uri match. Does not apply with only one store")]
    public string? StoreFlag { get; set; }

    [Description("If specified, only execute against the named event database within the specified store(s). Does not apply with only one database")]
    public string? DatabaseFlag { get; set; }

    [Description("If specified, only executes against the whole database containing this tenant")]
    public string? TenantFlag { get; set; }

    [Description("If specified, use this shard timeout value for daemon")]
    [FlagAlias("shard-timeout", longAliasOnly: true)]
    public string? ShardTimeoutFlag { get; set; }

    [Description("With the run or rebuild action: first advance the high water mark of every selected database to the latest committed event sequence. Any gap below it is skipped for good")]
    public bool AdvanceFlag { get; set; }

    // jasperfx#1205: the floor action's modes. Long-only, because the parser derives one-letter aliases from
    // the first letter with no collision check, and -s is already --store.

    [Description("With the floor action: show the stored start floor. The default when no other floor option is given")]
    [FlagAlias("show", longAliasOnly: true)]
    public bool ShowFlag { get; set; }

    [Description("With the floor action: set the projection's start floor to the current high water mark")]
    [FlagAlias("pin-current", longAliasOnly: true)]
    public bool PinCurrentFlag { get; set; }

    [Description("With the floor action: set the projection's start floor to this sequence")]
    [FlagAlias("set", longAliasOnly: true)]
    public long? SetFlag { get; set; }

    [Description("With the floor action: clear the projection's start floor. The next rebuild replays from 0, or from the floor configured in code")]
    [FlagAlias("clear", longAliasOnly: true)]
    public bool ClearFlag { get; set; }

    // marten#6003: the parked action's modes. Long-only, for the same reason as the floor action's.

    [Description("With the parked action: ask the node that runs the shard to replay parked identities: one named with --identity, or --all, or --oldest N")]
    [FlagAlias("replay", longAliasOnly: true)]
    public bool ReplayFlag { get; set; }

    [Description("With the parked action: ask the node that runs the shard to discard the parked identity named with --identity, dead-lettering each event that still fails")]
    [FlagAlias("discard", longAliasOnly: true)]
    public bool DiscardFlag { get; set; }

    [Description("With the parked action: the parked identity to replay or discard")]
    [FlagAlias("identity", longAliasOnly: true)]
    public string? IdentityFlag { get; set; }

    [Description("With the parked action and --replay: every parked identity of the projection")]
    [FlagAlias("all", longAliasOnly: true)]
    public bool AllFlag { get; set; }

    [Description("With the parked action and --replay: only the N identities parked first")]
    [FlagAlias("oldest", longAliasOnly: true)]
    public int? OldestFlag { get; set; }

    [Description("With the parked action: wait up to this many seconds for the requested identities to be unparked")]
    [FlagAlias("wait", longAliasOnly: true)]
    public int? WaitFlag { get; set; }

    [Description("With the floor or parked action, definitions --accept, or switchover --abandon and --drop-old: don't ask for confirmation before changing anything")]
    [FlagAlias("yes", longAliasOnly: true)]
    public bool YesFlag { get; set; }

    [Description("With the release, rollouts or switchover action: only this version of the projection")]
    [FlagAlias("version", longAliasOnly: true)]
    public uint? VersionFlag { get; set; }

    // jasperfx#1575: the definitions action's modes. Long-only, for the same reason as the floor action's.

    [Description("With the definitions action: write the definition of every projection to this lock file")]
    [FlagAlias("write", longAliasOnly: true)]
    public string? WriteFlag { get; set; }

    [Description("With the definitions action: compare the build with this lock file, and fail when they differ")]
    [FlagAlias("check", longAliasOnly: true)]
    public string? CheckFlag { get; set; }

    [Description("With the definitions action and --check: what fails the check. Any (the default) is any difference, Refold only a change that needs a re-fold or a new version, NewVersion only one that needs a new version")]
    [FlagAlias("fail-on", longAliasOnly: true)]
    public JasperFx.Events.Projections.Definitions.ProjectionCheckFailOn FailOnFlag { get; set; }

    [Description("With the definitions action: report which members of each composite projection could keep their documents under a new version of it, and why the others couldn't. Only a report: a new version still rebuilds every member. Compares with --against, or else with what the databases have recorded")]
    [FlagAlias("keep-report", longAliasOnly: true)]
    public bool KeepReportFlag { get; set; }

    [Description("With the definitions action and --keep-report: compare the build with this lock file. No database is opened")]
    [FlagAlias("against", longAliasOnly: true)]
    public string? AgainstFlag { get; set; }

    [Description("With the definitions action, for one named projection: on an event store that tracks projection definitions, take the definition it runs under now as the one its documents were built under. The one mode of this action that needs a database. Use --database for one database, and --yes to skip the confirmation. With the switchover action: take the definition in this build as the one every node has to have during the switchover")]
    [FlagAlias("accept", longAliasOnly: true)]
    public bool AcceptFlag { get; set; }

    // jasperfx#1572: the switchover action's modes. Long-only, for the same reason as the floor action's.

    [Description("With the switchover action: start building the projection's tables a second time beside the live ones")]
    [FlagAlias("start", longAliasOnly: true)]
    public bool StartFlag { get; set; }

    [Description("With the switchover action: where the switchover of the projection, or of every projection, is")]
    [FlagAlias("status", longAliasOnly: true)]
    public bool StatusFlag { get; set; }

    [Description("With the switchover action: switch to the new tables now, and wait for the outcome")]
    [FlagAlias("switch", longAliasOnly: true)]
    public bool SwitchFlag { get; set; }

    [Description("With the switchover action: go back to the old tables. They catch up first, and then the nodes switch by themselves")]
    [FlagAlias("back", longAliasOnly: true)]
    public bool BackFlag { get; set; }

    [Description("With the switchover action: give up the switchover and drop the new tables. Asks for confirmation")]
    [FlagAlias("abandon", longAliasOnly: true)]
    public bool AbandonFlag { get; set; }

    [Description("With the switchover action: drop the old tables after a switch, which ends the switchover. There is no going back then. Asks for confirmation")]
    [FlagAlias("drop-old", longAliasOnly: true)]
    public bool DropOldFlag { get; set; }

    [Description("With the switchover action, without a projection: let nodes on an older version, or with switchovers turned off, write to the projections that were switched. Do this before you go back to such a version. Asks for confirmation")]
    [FlagAlias("remove-protection", longAliasOnly: true)]
    public bool RemoveProtectionFlag { get; set; }

    [Description("With the switchover action: compare the ids of the documents in the new tables with the live ones now")]
    [FlagAlias("compare", longAliasOnly: true)]
    public bool CompareFlag { get; set; }

    [Description("With the switchover action, together with --start or by itself: the nodes switch by themselves as soon as the new tables are ready")]
    [FlagAlias("when-ready", longAliasOnly: true)]
    public bool WhenReadyFlag { get; set; }

    [Description("With the switchover action, together with --start or by itself: the switch waits for --switch")]
    [FlagAlias("hold", longAliasOnly: true)]
    public bool HoldFlag { get; set; }

    [Description("With the switchover action and --when-ready, with --start or by itself: the nodes switch by themselves only until this time, then the switch waits for --switch again. With an offset, as 2027-01-04T06:00-06:00, or in this machine's time zone")]
    [FlagAlias("until", longAliasOnly: true)]
    public string? UntilFlag { get; set; }

    [Description("With the switchover action: who asks, for the status. The machine and process by default")]
    [FlagAlias("caller", longAliasOnly: true)]
    public string? CallerFlag { get; set; }

    [Description("With the switchover action, or definitions --keep-report: write the status, the results or the report to this file as JSON")]
    [FlagAlias("json", longAliasOnly: true)]
    public string? JsonFlag { get; set; }

    [Description("With the slice-index action: write the rows of the events from before the index was turned on. The projection keeps running, and no document is touched")]
    [FlagAlias("fill", longAliasOnly: true)]
    public bool FillFlag { get; set; }

    [Description("Maximum number of projections to rebuild concurrently within a single database. Caps the per-database rebuild fan-out for one-off operational rebuilds. Default is unbounded.")]
    [FlagAlias("max-concurrent", longAliasOnly: true)]
    public int? MaxConcurrentFlag { get; set; }

    /// <summary>
    /// jasperfx#420: resolve the effective <see cref="ParallelOptions.MaxDegreeOfParallelism"/> for the
    /// per-database rebuild fan-out. Precedence: the <c>--max-concurrent</c> CLI flag wins for one-off
    /// operational rebuilds; otherwise the store's configured
    /// <see cref="IEventStore.MaxConcurrentRebuildsPerDatabase"/> default applies; otherwise the historical
    /// unbounded behavior (<c>-1</c>). A non-positive value at any level is treated as unset/unbounded —
    /// <see cref="ParallelOptions.MaxDegreeOfParallelism"/> of 0 throws, so we must never pass it through.
    /// </summary>
    /// <param name="configuredDefault">
    /// The store-supplied default cap (<see cref="IEventStore.MaxConcurrentRebuildsPerDatabase"/>), or null.
    /// </param>
    public int ResolveMaxDegreeOfParallelism(int? configuredDefault = null)
    {
        if (MaxConcurrentFlag is > 0) return MaxConcurrentFlag.Value;
        if (configuredDefault is > 0) return configuredDefault.Value;
        return -1;
    }
}
