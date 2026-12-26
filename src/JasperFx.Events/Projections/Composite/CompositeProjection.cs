using System.Diagnostics.CodeAnalysis;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JasperFx.Events.Projections.Composite;

public class CompositeProjection<TOperations, TQuerySession> : ProjectionBase, IJasperFxProjection<TOperations>, IProjectionSource<TOperations, TQuerySession>, ISubscriptionFactory<TOperations, TQuerySession>, IHasIdentityAccess where TOperations : TQuerySession, IStorageOperations
{
    /// <summary>
    /// marten#6003: a composite projection does not park in this version. A parked upstream document would feed stale
    /// data to the stages after it, so a member that fails pauses the whole composite (or skips the event, if the error
    /// action is skip).
    /// </summary>
    public IdentityAccess IdentityAccess { get; } = IdentityAccess.NotSupported(
        "A composite projection does not park: a member that fails pauses the composite (or skips the event when the error action is Skip).");

    public CompositeProjection(string name)
    {
        Name = name;
        Version = 0;
        
        Stages.Add(new ProjectionStage<TOperations, TQuerySession>(1));
    }

    public IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> AllProjections() =>
        Stages.SelectMany(x => x.Projections).ToList();

    /// <summary>
    /// jasperfx#684: let the members that did not change keep their documents and their progress when this composite
    /// replays from the start after a version bump. Off by default, which replays and rebuilds every member, as before.
    ///
    /// <para>Each member already runs under its own progression row, named for the member's own
    /// <see cref="ProjectionBase.Version" />. With this on, bump the version of each member you changed <i>and</i> the
    /// version of the composite. The composite then replays from the start. A member whose row for its current version
    /// is ahead of the composite's position skips every event at or below that row, and the members you changed
    /// (whose new version has no row yet) replay from the start in the same pass. A rebuild works the same way:
    /// <see cref="MembersToTearDownAsync" /> leaves the kept members standing.</para>
    ///
    /// <para>It only applies to a composite with a single stage. A member in a later stage reads the in-flight
    /// output of the stages before it, which a kept member would not produce, so a multi-stage composite replays every
    /// member as before (and logs a warning saying so). Turning it on also says that no member enriches itself from
    /// the stored documents of another member of this composite: a kept member's documents are already at their latest
    /// state while the changed members replay, so such an enrichment would read the future.</para>
    /// </summary>
    public bool KeepUnchangedMembers { get; set; }

    /// <summary>
    /// <see cref="KeepUnchangedMembers" /> is on and this composite has the single stage it needs.
    /// </summary>
    internal bool KeepsUnchangedMembers => KeepUnchangedMembers && Stages.Count(x => x.Projections.Count > 0) <= 1;

    /// <summary>
    /// jasperfx#684: the members a rebuild of this composite has to tear down, documents and progression rows both. That
    /// is every member, unless <see cref="KeepUnchangedMembers" /> applies, in which case a member whose progression row
    /// for its current version is ahead of the composite's own row is left out: it changed neither version nor code since
    /// it last ran, and the replay skips it up to that row. A member that is itself a composite is always included.
    ///
    /// <para>Stores call this from their teardown <b>before</b> deleting any progression row, and must leave a kept
    /// member's documents and progression row exactly as they are. Removing either one loses the position the replay
    /// skips it to.</para>
    /// </summary>
    /// <param name="database">The database being rebuilt</param>
    /// <param name="parent">
    /// The composite's shard name, carrying any tenant binding. Defaults to the store-global name this composite registers.
    /// </param>
    /// <param name="token"></param>
    public async Task<IReadOnlyList<IProjectionSource<TOperations, TQuerySession>>> MembersToTearDownAsync(
        IEventDatabase database, ShardName? parent = null, CancellationToken token = default)
    {
        var members = AllProjections();
        if (!KeepsUnchangedMembers || members.Count == 0) return members;

        parent ??= ShardName.Compose(Name, version: Version);
        var compositePosition = await database.ProjectionProgressFor(parent, token).ConfigureAwait(false);

        var stage = Stages.First(x => x.Projections.Count > 0);
        var toTearDown = new List<IProjectionSource<TOperations, TQuerySession>>();
        foreach (var member in members)
        {
            if (member is CompositeProjection<TOperations, TQuerySession>)
            {
                toTearDown.Add(member);
                continue;
            }

            var position = await database.ProjectionProgressFor(stage.MemberShardName(member, parent), token)
                .ConfigureAwait(false);
            if (position <= compositePosition) toTearDown.Add(member);
        }

        return toTearDown;
    }

    /// <summary>
    /// The shard name each member projection runs under — and so the name of the progression row it writes —
    /// when this composite runs as <paramref name="parent"/> (jasperfx#1080). A member that is itself a
    /// composite contributes its own members as well. The composite's own name is not included.
    /// </summary>
    /// <param name="parent">
    /// The composite's own shard name, carrying any tenant binding. Defaults to the store-global name this
    /// composite registers.
    /// </param>
    public IReadOnlyList<ShardName> ConstituentShardNames(ShardName? parent = null)
    {
        parent ??= ShardName.Compose(Name, version: Version);
        if (parent.Version != Version && parent.Version == PriorVersion) return Prior!.ConstituentShardNames(parent);

        var names = new List<ShardName>();
        foreach (var stage in Stages)
        {
            foreach (var projection in stage.Projections)
            {
                var name = stage.MemberShardName(projection, parent);
                names.Add(name);
                if (projection is CompositeProjection<TOperations, TQuerySession> nested)
                {
                    names.AddRange(nested.ConstituentShardNames(name));
                }
            }
        }

        return names;
    }

    private readonly Lock _priorLock = new();

    // What the members were up to and including a version. One of these comes with the number in KeepPriorVersion()
    private readonly List<Difference> _differences = [];

    private sealed record Difference(uint Version, PriorCompositeVersion<TOperations, TQuerySession> Members, bool IsOfKeptVersion);

    private PriorComposite? _prior;

    private sealed record PriorComposite(
        uint Version,
        IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> BuiltFrom,
        CompositeProjection<TOperations, TQuerySession> Composite,
        IReadOnlyList<PriorCompositeMember<TOperations, TQuerySession>> Members);

    /// <summary>
    /// Keep running <paramref name="version" /> of this composite next to the current <see cref="ProjectionBase.Version" />,
    /// and keep serving readers from it while the current version is built. Remove this call in a later deployment, once
    /// the current version has caught up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every member runs in both versions, with documents and progression of its own in each. A stage only sees what the
    /// stages before it produced in the same version. The current code runs both versions, and only the current version
    /// processes history again. Use <paramref name="configure" /> for a member whose current code can't do that.
    /// </para>
    /// <para>
    /// The prior version performs the side effects of all members. The current version builds silently.
    /// </para>
    /// </remarks>
    /// <param name="version">The version that is being served, lower than <see cref="ProjectionBase.Version" /></param>
    /// <param name="configure">What is different about the members of the prior version</param>
    public void KeepPriorVersion(uint version,
        Action<PriorCompositeVersion<TOperations, TQuerySession>>? configure = null)
    {
        var prior = new PriorCompositeVersion<TOperations, TQuerySession>();
        configure?.Invoke(prior);
        keepPriorVersion(version, prior);
    }

    /// <summary>
    /// For a store that has its own ways to add a member to a prior version
    /// </summary>
    protected void keepPriorVersion(uint version, PriorCompositeVersion<TOperations, TQuerySession> configuration)
    {
        lock (_priorLock)
        {
            PriorVersion = version;
            KeepsServedVersion = false;
            _differences.RemoveAll(x => x.IsOfKeptVersion);
            _differences.Add(new Difference(version, configuration, true));
            _prior = null;
        }
    }

    /// <summary>
    /// The same as <see cref="KeepPriorVersion(uint,Action{PriorCompositeVersion{TOperations,TQuerySession}})" />, for
    /// whichever version is being served when the application starts. The store knows which one that is, so this line can
    /// stay when <see cref="ProjectionBase.Version" /> is raised again, and does nothing for as long as it is not raised.
    /// </summary>
    /// <remarks>
    /// When a member is new, gone or replaced, say so with <see cref="UpToVersion" />.
    /// </remarks>
    public void KeepPriorVersion()
    {
        lock (_priorLock)
        {
            PriorVersion = null;
            KeepsServedVersion = true;
            _differences.RemoveAll(x => x.IsOfKeptVersion);
            _prior = null;
        }
    }

    /// <summary>
    /// The members of this composite changed after <paramref name="version" />. It says what was different in that version
    /// and in every version before it, so one release fits environments that serve different versions. Use it once for each
    /// version after which something changed, and remove it when nothing serves that version anymore.
    /// </summary>
    /// <remarks>
    /// It is about the members as they were in the version right after it. It only matters while a prior version is kept,
    /// see <see cref="KeepPriorVersion()" />.
    /// </remarks>
    /// <param name="version">The last version with these differences</param>
    /// <param name="configure">What was different about the members</param>
    public void UpToVersion(uint version, Action<PriorCompositeVersion<TOperations, TQuerySession>> configure)
    {
        var prior = new PriorCompositeVersion<TOperations, TQuerySession>();
        configure(prior);
        upToVersion(version, prior);
    }

    /// <summary>
    /// For a store that has its own ways to add a member to a prior version
    /// </summary>
    protected void upToVersion(uint version, PriorCompositeVersion<TOperations, TQuerySession> configuration)
    {
        lock (_priorLock)
        {
            _differences.Add(new Difference(version, configuration, false));
            _prior = null;
        }
    }

    /// <inheritdoc />
    public override void UsePriorVersion(uint? version)
    {
        lock (_priorLock)
        {
            PriorVersion = version;
            _prior = null;
        }
    }

    /// <summary>
    /// The members of the prior version that this composite keeps, which is empty when it keeps none. A member that has
    /// the same projection object in both versions is in <see cref="AllProjections" /> too.
    /// </summary>
    public IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> PriorProjections() =>
        Prior?.AllProjections() ?? [];

    /// <summary>
    /// The members that a version had according to the configuration, whether that version is kept here or not. A member
    /// that has not changed since is the one that is in <see cref="AllProjections" />.
    /// </summary>
    public IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> PriorProjectionsOf(uint version) =>
        membersOf(version, []).Select(x => x.Projection).ToArray();

    /// <summary>
    /// The names of members of the prior version that nothing keeps up to date any more, because the configuration says so
    /// </summary>
    public IReadOnlyCollection<string> AbandonedPriorMembers
    {
        get
        {
            if (PriorVersion is not { } version) return [];

            var names = AllProjections().Concat(PriorProjections()).Select(x => x.Name);
            return differencesSince(version).SelectMany(x => x.Members.Abandoned)
                .Except(names, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    /// <summary>
    /// The projections of every version that the configuration says something about, whether that version is kept or not
    /// </summary>
    protected IEnumerable<IProjectionSource<TOperations, TQuerySession>> DescribedPriorProjections()
    {
        lock (_priorLock) return _differences.SelectMany(x => x.Members.Projections).ToArray();
    }

    /// <summary>
    /// marten#6420: the prior version as a composite of its own, with the same name. It runs the shard of the prior
    /// version. Null when this composite does not keep one.
    /// </summary>
    internal CompositeProjection<TOperations, TQuerySession>? Prior => assemblePrior()?.Composite;

    // The projection that Replace() paired with this one, in the other version
    internal IProjectionSource<TOperations, TQuerySession>? CounterpartOf(
        IProjectionSource<TOperations, TQuerySession> member) => assemblePrior()?.Members
        .Where(x => x.Current != null && !ReferenceEquals(x.Current, x.Projection) &&
                    (ReferenceEquals(x.Current, member) || ReferenceEquals(x.Projection, member)))
        .Select(x => ReferenceEquals(x.Current, member) ? x.Projection : x.Current).FirstOrDefault();

    /// <summary>
    /// What is wrong with what the configuration says about any version, also one that is not kept here
    /// </summary>
    internal IReadOnlyList<string> PriorProblems
    {
        get
        {
            var problems = differencesSince(0).Where(x => x.Version >= Version)
                .Select(x => $"it says what is different up to version {x.Version}, and that is not a version before {Version}")
                .ToList();
            membersOf(0, problems);
            return problems;
        }
    }

    // From the newest to the oldest, because each is about the members of the version after it
    private IReadOnlyList<Difference> differencesSince(uint version)
    {
        lock (_priorLock) return _differences.Where(x => x.Version >= version).OrderByDescending(x => x.Version).ToArray();
    }

    private List<PriorCompositeMember<TOperations, TQuerySession>> membersOf(uint version, List<string> problems)
    {
        var members = Stages.SelectMany(stage => stage.Projections.Select(x =>
            new PriorCompositeMember<TOperations, TQuerySession>(stage.Order, x, x))).ToList();
        foreach (var difference in differencesSince(version)) difference.Members.ApplyTo(members, problems);
        return members;
    }

    /// <summary>
    /// The configuration is complete, so anything that asked for the prior version before that asks again
    /// </summary>
    internal void ResetPrior()
    {
        lock (_priorLock) _prior = null;
    }

    // Members can be added after KeepPriorVersion(), so this is built when somebody asks, and again when there are more
    private PriorComposite? assemblePrior()
    {
        if (PriorVersion is not { } version) return null;

        var current = _prior;
        if (current != null && isUpToDate(current)) return current;

        lock (_priorLock)
        {
            if (_prior != null && isUpToDate(_prior)) return _prior;

            var prior = new CompositeProjection<TOperations, TQuerySession>(Name)
            {
                Version = version, Lifecycle = Lifecycle, Logger = Logger,
                StreamType = StreamType, IncludeArchivedEvents = IncludeArchivedEvents, IncludeEventTags = IncludeEventTags
            };
            prior.replaceOptions(Options);
            prior.IncludedEventTypes.AddRange(IncludedEventTypes);
            prior.Stages.Clear();

            var now = AllProjections();
            var members = membersOf(version, []).Select(ownInstance).ToArray();
            foreach (var stage in members.GroupBy(x => x.Stage).OrderBy(x => x.Key))
            {
                var priorStage = new ProjectionStage<TOperations, TQuerySession>(stage.Key) { RunsAsOneVersion = true };
                foreach (var member in stage) priorStage.Add(member.Projection);
                prior.Stages.Add(priorStage);
            }

            // A projection that both versions share keeps the version of the code, see ProjectionStage.RunsAsOneVersion
            foreach (var projection in prior.AllProjections().Except(now)) projection.OverwriteVersion(version);

            return _prior = new PriorComposite(version, now, prior, members);
        }

        // Of a member that is the same in both versions. It has no counterpart then, because it is the same projection
        PriorCompositeMember<TOperations, TQuerySession> ownInstance(PriorCompositeMember<TOperations, TQuerySession> member)
        {
            if (member.Current == null || !ReferenceEquals(member.Current, member.Projection)) return member;

            var another = Stages.Single(x => x.Order == member.Stage).AnotherInstanceOf(member.Projection);
            return another == null ? member : member with { Current = another, Projection = another };
        }

        bool isUpToDate(PriorComposite candidate) => candidate.Version == version && candidate.BuiltFrom.SequenceEqual(AllProjections());
    }

    protected internal List<ProjectionStage<TOperations, TQuerySession>> Stages { get; } = new();

    protected internal ProjectionStage<TOperations, TQuerySession> StageFor(int stageNumber)
    {
        if (stageNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(stageNumber),
                "The stages of a CompositeProjection are 1-based");
        }
        
        var stage = Stages.FirstOrDefault(x => x.Order == stageNumber);
        if (stage == null)
        {
            stage = new ProjectionStage<TOperations, TQuerySession>(stageNumber);
            Stages.Add(stage);
        }

        return stage;
    }

    bool IProjectionSource<TOperations, TQuerySession>.TryBuildReplayExecutor(IEventStore<TOperations, TQuerySession> store, IEventDatabase database, [NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = null;
        if (!IsEligibleForReplay())
        {
            return false;
        }

        var shardName = ShardName.Compose(Name, version: Version);
        var execution = this.As<ISubscriptionFactory<TOperations, TQuerySession>>()
            .BuildExecution(store, database, Logger ?? NullLogger.Instance, shardName);

        return execution.TryBuildReplayExecutor(out executor);
    }

    /// <summary>
    /// A composite supports a single-pass rebuild only when it has at least one member and every member
    /// fans cleanly into one ordered pass (no custom-grouped/sliced members). See jasperfx#407 Phase A.
    /// </summary>
    internal bool IsEligibleForReplay()
    {
        var members = AllChildren().ToList();
        return members.Count > 0 && members.All(x => x.CanParticipateInCompositeReplay);
    }

    IInlineProjection<TOperations> IProjectionSource<TOperations, TQuerySession>.BuildForInline()
    {
        throw new NotSupportedException("Composite Projections must run asynchronously");
    }

    public override IEnumerable<Type> PublishedTypes()
    {
        // The composite's own declarations belong to no member, so nothing else would report them (fisher#63).
        // They come last because the stores read a projection's first published type as its state type.
        return Stages.SelectMany(stage => stage.Projections.SelectMany(x => x.PublishedTypes()))
            .Concat(base.PublishedTypes())
            .Distinct()
            .ToArray();
    }

    SubscriptionType ISubscriptionSource.Type => SubscriptionType.CompositeProjection;

    ShardName[] ISubscriptionSource.ShardNames()
    {
        return [ShardName.Compose(Name, version: Version)];
    }

    Type ISubscriptionSource.ImplementationType => GetType();

    SubscriptionDescriptor ISubscriptionSource.Describe(IEventStore store)
    {
        var descriptor = new SubscriptionDescriptor(this, store);
        var stages = descriptor.AddChildSet(nameof(Stages));
        foreach (var stage in Stages)
        {
            stages.Rows.Add(stage.ToDescription(store));
        }

        if (Prior is { } prior)
        {
            var priorStages = descriptor.AddChildSet("PriorStages");
            foreach (var stage in prior.Stages) priorStages.Rows.Add(stage.ToDescription(store, prior.Version));
        }

        return descriptor;
    }

    ISubscriptionExecution ISubscriptionFactory<TOperations, TQuerySession>.BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILoggerFactory loggerFactory,
        ShardName shardName)
    {
        var logger = loggerFactory.CreateLogger(GetType());
        reportIgnoredMemberSettings(logger);
        var executionStages = Stages.Select(x => x.BuildExecution(store, database, loggerFactory, shardName)).ToArray();
        return new CompositeExecution<TOperations, TQuerySession>(shardName, Options, store, database, this,
            logger, executionStages, IsEligibleForReplay())
        {
            KeepsUnchangedMembers = KeepsUnchangedMembers
        };
    }

    ISubscriptionExecution ISubscriptionFactory<TOperations, TQuerySession>.BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILogger logger, ShardName shardName)
    {
        reportIgnoredMemberSettings(logger);
        var executionStages = Stages.Select(x => x.BuildExecution(store, database, logger, shardName)).ToArray();
        return new CompositeExecution<TOperations, TQuerySession>(shardName, Options, store, database, this,
            logger, executionStages, IsEligibleForReplay())
        {
            KeepsUnchangedMembers = KeepsUnchangedMembers
        };
    }

    IReadOnlyList<AsyncShard<TOperations, TQuerySession>> ISubscriptionSource<TOperations, TQuerySession>.Shards()
    {
        var shardName = ShardName.Compose(Name, version: Version);
        return
        [
            new AsyncShard<TOperations, TQuerySession>(Options, ShardRole.Projection, shardName, this, this)
        ];
    }

    Task IJasperFxProjection<TOperations>.ApplyAsync(TOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        throw new NotSupportedException();
    }

    private int _ignoredMemberSettingsReported;

    // Once per composite, not per shard: a composite runs one shard per tenant and database.
    private void reportIgnoredMemberSettings(ILogger logger)
    {
        if (Interlocked.Exchange(ref _ignoredMemberSettingsReported, 1) == 1) return;

        if (KeepUnchangedMembers && !KeepsUnchangedMembers)
        {
            logger.LogWarning(
                "Composite projection '{Composite}' has KeepUnchangedMembers turned on, but it has more than one stage, so every member replays when it does. A member in a later stage reads the output of the stages before it as they replay, which a member that kept its progress would not produce",
                Name);
        }

        foreach (var (member, settings) in MembersWithIgnoredShardSettings())
        {
            logger.LogWarning(
                "Projection '{Member}' is a member of composite projection '{Composite}', which runs it in the composite's shard, so {Settings} on the member's Options has no effect. Set it on the composite's Options instead",
                member.Name, Name, string.Join(", ", settings));
        }
    }

    /// <summary>
    /// The members whose own options change a setting that only the shard reads. This composite's shard is
    /// built from its own <see cref="ProjectionBase.Options" />, so those member settings are never used. A
    /// nested composite reports its own members when it builds its execution.
    /// </summary>
    internal IEnumerable<(IProjectionSource<TOperations, TQuerySession> Member, IReadOnlyList<string> Settings)>
        MembersWithIgnoredShardSettings()
    {
        foreach (var member in AllChildren())
        {
            var settings = member.Options.ChangedShardSettings();
            if (settings.Count > 0) yield return (member, settings);
        }
    }

    internal IEnumerable<IProjectionSource<TOperations, TQuerySession>> AllChildren()
    {
        return Stages.SelectMany(x => x.Projections);
    }
}