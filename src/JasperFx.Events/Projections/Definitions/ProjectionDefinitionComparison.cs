using System.Text;

namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// What a change to a projection's definition needs (jasperfx#1575), from least to most.
/// </summary>
public enum ProjectionChangeAnswer
{
    /// <summary>
    /// The comparison can't tell. Nothing that it could compare needs a rebuild, and something it couldn't compare may
    /// have changed, such as the code of a projection class that was renamed. Whoever made the change has to decide.
    /// </summary>
    /// <remarks>
    /// Below <see cref="Nothing" /> as a number, so that code which asks for <c>&gt;= Refold</c> doesn't take it for a
    /// need. Among several answers it counts for more than <see cref="Nothing" /> and less than the others.
    /// </remarks>
    Unknown = -1,

    /// <summary>The stored documents are as this definition would build them. No rebuild.</summary>
    Nothing = 0,

    /// <summary>
    /// Only members were added to the document. The existing documents lack the new members and are right in
    /// everything else.
    /// </summary>
    BackfillMember = 1,

    /// <summary>
    /// A handler, a mapping or a member the documents still carry changed. The documents have to be built again
    /// from their events, in place.
    /// </summary>
    Refold = 2,

    /// <summary>
    /// The structure changed in a way that affects every document: a new version of the projection, or a
    /// rebuild in place.
    /// </summary>
    NewVersion = 3
}

/// <summary>How one definition stands against another.</summary>
public enum ProjectionDefinitionStatus
{
    /// <summary>Every component is the same.</summary>
    Same,

    /// <summary>At least one component differs. See <see cref="ProjectionDefinitionComparison.Changes" />.</summary>
    Changed,

    /// <summary>The projection is new: there was no definition to compare with.</summary>
    Added,

    /// <summary>The projection is gone: there is no definition now.</summary>
    Removed
}

public enum ComponentChangeKind
{
    Added,
    Removed,
    Changed
}

/// <summary>
/// One component that differs between two definitions, and what that difference needs by itself.
/// </summary>
/// <param name="Key">The component's key. See <see cref="DefinitionKeys" />.</param>
/// <param name="Kind">Whether the component was added, removed or changed.</param>
/// <param name="Before">The value before, or null for an added component.</param>
/// <param name="After">The value now, or null for a removed component.</param>
/// <param name="Needs">
/// What this change needs when it is the only one. The answer for the projection can be lower: a changed handler
/// beside an added member reads as a backfill.
/// </param>
public sealed record ComponentChange(
    string Key,
    ComponentChangeKind Kind,
    string? Before,
    string? After,
    ProjectionChangeAnswer Needs)
{
    public override string ToString() => Kind switch
    {
        ComponentChangeKind.Added => $"added    {Key} = {After}",
        ComponentChangeKind.Removed => $"removed  {Key} (was {Before})",
        _ => $"changed  {Key}: {Before} -> {After}"
    };
}

/// <summary>
/// The result of comparing a projection's definition with an earlier one (jasperfx#1575, marten#6006): the
/// components that differ and one answer for what the change needs.
/// </summary>
/// <remarks>
/// <para>How far each answer can be trusted is part of the result, in <see cref="Advice" /> and
/// <see cref="Notes" />:</para>
/// <list type="bullet">
/// <item><see cref="ProjectionChangeAnswer.Nothing" /> is reliable for what a definition holds. It is blind to
/// helper methods outside the class, base classes in other assemblies, lambdas passed at registration outside
/// the class, and F#.</item>
/// <item><see cref="ProjectionChangeAnswer.NewVersion" /> is exact for structural changes.</item>
/// <item><see cref="ProjectionChangeAnswer.Refold" /> for a changed handler body cannot tell a refactor from a
/// change in behaviour.</item>
/// <item><see cref="ProjectionChangeAnswer.BackfillMember" /> is advice. The comparison cannot tell whether the
/// handlers that changed only set the new member.</item>
/// </list>
/// </remarks>
public sealed class ProjectionDefinitionComparison
{
    /// <summary>What every <see cref="ProjectionChangeAnswer.Nothing" /> is blind to.</summary>
    public const string BlindSpots =
        "A definition sees the code of the projection class and of its document class, with their base classes in your own projects. It does not see code in any other class that they use: a helper, an extension method, a service, a helper that several groupers share, or the class of a document's member. Nor does it see base classes in other assemblies, lambdas passed at registration outside the class, or F# code. A change there changes no component.";

    /// <summary>
    /// The advice for <see cref="ProjectionChangeAnswer.BackfillMember" /> until a member can be backfilled
    /// without a version bump (marten#5632).
    /// </summary>
    public const string BackfillAdvice =
        "Backfilling a member without a version bump is not available yet (marten#5632): re-fold the projection or bump its version.";

    /// <summary>
    /// The note on a composite projection that an alpha of 3.44 recorded (marten#5247). It isn't a change.
    /// </summary>
    public const string RecordedEarlier =
        "The event types of the composite and the versions of its members are not compared, because one of the two definitions was recorded before they were part of it. Record it again.";

    /// <summary>The advice for a projection that ran inline and is async now.</summary>
    public const string InlineToAsyncAdvice =
        $"the lifecycle changed from Inline to Async. An async projection without progress starts at the first event, and applies every event again to the documents that are there. Call {nameof(AsyncOptions.SubscribeAsInlineToAsync)}() on its options, so that it starts at the latest event instead, or rebuild it. With that call nothing else is needed.";

    private ProjectionDefinitionComparison(string name, ProjectionDefinition? before, ProjectionDefinition? after)
    {
        Name = name;
        Before = before;
        After = after;
    }

    /// <summary>The projection's name.</summary>
    public string Name { get; }

    /// <summary>The earlier definition: the stored one, or the one in the lock file. Null for a new projection.</summary>
    public ProjectionDefinition? Before { get; }

    /// <summary>The definition now. Null for a projection that is gone.</summary>
    public ProjectionDefinition? After { get; }

    public ProjectionDefinitionStatus Status { get; private init; }

    /// <summary>
    /// What the change needs. A worst case: the least that is certain to be enough for what was compared.
    /// </summary>
    public ProjectionChangeAnswer Answer { get; private init; }

    /// <summary>Are the two definitions the same in every component?</summary>
    public bool IsSame => Status == ProjectionDefinitionStatus.Same;

    /// <summary>The components that differ, in ordinal order of the key. A composite's members are in <see cref="Members" />.</summary>
    public IReadOnlyList<ComponentChange> Changes { get; private init; } = [];

    /// <summary>
    /// Was the code half compared? False when either definition has no code the source generator saw, or when
    /// the two were hashed under different schemes. The answer is then from structure alone.
    /// </summary>
    public bool CodeCompared { get; private init; }

    /// <summary>
    /// True when <see cref="Answer" /> is <see cref="ProjectionChangeAnswer.Refold" /> only because event types
    /// were added: if the store holds no events of <see cref="AddedEventTypes" />, nothing is needed. A caller
    /// that has a database settles it with <see cref="WithStoredEvents" />.
    /// </summary>
    public bool DependsOnStoredEvents { get; private init; }

    /// <summary>The event types the definition now handles and did not before.</summary>
    public IReadOnlyList<string> AddedEventTypes { get; private init; } = [];

    /// <summary>The document members that were added.</summary>
    public IReadOnlyList<string> AddedMembers { get; private init; } = [];

    /// <summary>One sentence or two: the answer, why, and how far to trust it.</summary>
    public string Advice { get; private init; } = string.Empty;

    /// <summary>
    /// When the version differs, everything else compared as if it didn't: what the change would have needed without the
    /// new version. Null when the version is the same. <see cref="Changes" />, <see cref="Members" /> and
    /// <see cref="Notes" /> hold what was found here too.
    /// </summary>
    public ProjectionDefinitionComparison? BesidesTheVersion { get; private init; }

    /// <summary>
    /// True when the only difference is that the two definitions were recorded with different ways of hashing code, because
    /// JasperFx.Events was upgraded in between. Their structure is the same, and whether the code changed can't be told
    /// (<see cref="ProjectionChangeAnswer.Unknown" />). Record the definition again.
    /// </summary>
    public bool OnlyTheFormatDiffers { get; private init; }

    // A member is rebuilt with its composite, whose version it is that somebody decides about
    private bool _isMember;

    // Code that may have changed and could not be compared. No code on either side is not that: nothing is known to
    // differ, and Notes says that nobody looked.
    internal bool CodeUnknown { get; private init; }

    // From least to most, for picking one answer out of several
    internal static int Rank(ProjectionChangeAnswer answer) => answer switch
    {
        ProjectionChangeAnswer.Nothing => 0,
        ProjectionChangeAnswer.Unknown => 1,
        _ => (int)answer + 1
    };

    /// <summary>What was not compared, and why.</summary>
    public IReadOnlyList<string> Notes { get; private init; } = [];

    /// <summary>For a composite projection, the comparison of each member that is not the same.</summary>
    public IReadOnlyList<ProjectionDefinitionComparison> Members { get; private init; } = [];

    /// <summary>
    /// Compare the definition a build has now with an earlier one of the same projection.
    /// </summary>
    /// <param name="before">The stored definition, or the one in the lock file. Null when there is none.</param>
    /// <param name="after">The definition of this build. Null when the projection is gone.</param>
    public static ProjectionDefinitionComparison Compare(ProjectionDefinition? before, ProjectionDefinition? after)
    {
        if (before == null && after == null) throw new ArgumentNullException(nameof(after), "There is no definition to compare.");

        if (before == null)
        {
            return new ProjectionDefinitionComparison(after!.Name, null, after)
            {
                Status = ProjectionDefinitionStatus.Added,
                Answer = ProjectionChangeAnswer.Nothing,
                CodeCompared = false,
                Advice = "New projection. It builds its documents from the start, so nothing is needed for existing ones."
            };
        }

        if (after == null)
        {
            return new ProjectionDefinitionComparison(before.Name, before, null)
            {
                Status = ProjectionDefinitionStatus.Removed,
                Answer = ProjectionChangeAnswer.Nothing,
                CodeCompared = false,
                Advice = "The projection is no longer registered. Nothing rebuilds. Its documents and progress stay until they are removed."
            };
        }

        if (before.Version != after.Version)
        {
            // A new version is what was done about a change. What the change was is worth knowing all the same: whether
            // the version was needed, and which members of a composite are rebuilt without one
            var besides = compareSameVersion(atVersion(before, before.Version, after.Version), after);

            return new ProjectionDefinitionComparison(after.Name, before, after)
            {
                Status = ProjectionDefinitionStatus.Changed,
                Answer = ProjectionChangeAnswer.NewVersion,
                BesidesTheVersion = besides,
                CodeCompared = besides.CodeCompared,
                CodeUnknown = besides.CodeUnknown,
                Changes =
                [
                    new ComponentChange("version", ComponentChangeKind.Changed, before.Version.ToString(),
                        after.Version.ToString(), ProjectionChangeAnswer.NewVersion),
                    ..besides.Changes
                ],
                AddedEventTypes = besides.AddedEventTypes,
                AddedMembers = besides.AddedMembers,
                Notes = besides.Notes,
                Members = besides.Members,
                Advice =
                    $"New version, already declared: {before.Version} -> {after.Version}. The new version builds its own documents from the start."
            };
        }

        return compareSameVersion(before, after);
    }

    /// <summary>
    /// Settle <see cref="DependsOnStoredEvents" /> with what a database knows: whether the store holds any event
    /// of <see cref="AddedEventTypes" />. With none, an addition of event types needs nothing.
    /// </summary>
    public ProjectionDefinitionComparison WithStoredEvents(bool anyEventsOfTheAddedTypes)
    {
        if (!DependsOnStoredEvents) return this;

        var types = string.Join(", ", AddedEventTypes);
        var unknown = CodeUnknown || Changes.Any(x => x.Needs == ProjectionChangeAnswer.Unknown) ||
                      Members.Any(x => x.Answer == ProjectionChangeAnswer.Unknown);

        return new ProjectionDefinitionComparison(Name, Before, After)
        {
            Status = Status,
            Changes = Changes,
            CodeCompared = CodeCompared,
            AddedEventTypes = AddedEventTypes,
            AddedMembers = AddedMembers,
            Notes = Notes,
            Members = Members,
            CodeUnknown = CodeUnknown,
            OnlyTheFormatDiffers = OnlyTheFormatDiffers,
            _isMember = _isMember,
            DependsOnStoredEvents = false,
            Answer = anyEventsOfTheAddedTypes ? ProjectionChangeAnswer.Refold
                : unknown ? ProjectionChangeAnswer.Unknown
                : ProjectionChangeAnswer.Nothing,
            Advice = anyEventsOfTheAddedTypes
                ? $"Re-fold: the projection now handles {types}, and the store holds events of those types that the documents never saw."
                : unknown
                    ? $"Unknown: the store holds no events of the added types ({types}), but something else could not be told. See the notes."
                    : $"Nothing: the projection now handles {types}, and the store holds no events of those types."
        };
    }

    /// <summary>
    /// The answer as a short label: <c>Unknown</c>, <c>Nothing</c>, <c>Backfill a member</c>, <c>Re-fold</c>, <c>New version</c>.
    /// </summary>
    public static string Label(ProjectionChangeAnswer answer) => answer switch
    {
        ProjectionChangeAnswer.Unknown => "Unknown",
        ProjectionChangeAnswer.Nothing => "Nothing",
        ProjectionChangeAnswer.BackfillMember => "Backfill a member",
        ProjectionChangeAnswer.Refold => "Re-fold",
        _ => "New version"
    };

    /// <summary>
    /// The comparison as text: the projection, the answer, each changed component on its own line, then the
    /// advice and the notes.
    /// </summary>
    public string Describe()
    {
        var builder = new StringBuilder();
        writeTo(builder, string.Empty);
        return builder.ToString().TrimEnd('\n');
    }

    public override string ToString() => $"{Name}: {Label(Answer)} ({Status})";

    private void writeTo(StringBuilder builder, string indent)
    {
        var version = (After ?? Before)!.Version;
        builder.Append(indent).Append(Name).Append(" (version ").Append(version).Append("): ")
            .Append(statusLabel()).Append('\n');

        foreach (var change in Changes)
        {
            builder.Append(indent).Append("  ").Append(change).Append('\n');
        }

        if (Advice.Length > 0) builder.Append(indent).Append("  ").Append(Advice).Append('\n');
        if (Recommendation.Length > 0) builder.Append(indent).Append("  Recommendation: ").Append(Recommendation).Append('\n');

        foreach (var note in Notes)
        {
            builder.Append(indent).Append("  Note: ").Append(note).Append('\n');
        }

        foreach (var member in Members)
        {
            member.writeTo(builder, indent + "  ");
        }
    }

    /// <summary>
    /// What to do about it in one or two sentences, for somebody who doesn't read components: how many members of a
    /// composite changed and how many are rebuilt without a change, or whether a new version was needed. Empty when the
    /// definitions are the same, when the projection is new or gone, and for a member of a composite, which has no version
    /// to decide about.
    /// </summary>
    /// <remarks>
    /// It knows what the definition holds and no more, and says so wherever a change that a definition doesn't see
    /// (<see cref="BlindSpots" />) would make it wrong.
    /// </remarks>
    public string Recommendation => Status != ProjectionDefinitionStatus.Changed || OnlyTheFormatDiffers || _isMember
        ? string.Empty
        : After!.Members.Count > 0
            ? recommendForComposite()
            : recommendForProjection();

    private string recommendForComposite()
    {
        var total = After!.Members.Count;
        var changed = Members.Where(x => x.After != null && !x.OnlyTheFormatDiffers).ToArray();
        var unknown = changed.Count(x => x.Answer == ProjectionChangeAnswer.Unknown) +
                      Members.Count(x => x.OnlyTheFormatDiffers);
        var known = changed.Count(x => x.Answer != ProjectionChangeAnswer.Unknown);
        var harmless = changed.Count(x => x is { Status: ProjectionDefinitionStatus.Changed, Answer: ProjectionChangeAnswer.Nothing });
        var same = total - known - unknown;

        var builder = new StringBuilder();
        builder.Append(known).Append(" of ").Append(total).Append(" members changed");
        if (harmless > 0) builder.Append(" (").Append(harmless).Append(" of them in a way that changes no document)");
        if (unknown > 0) builder.Append(", for ").Append(unknown).Append(" it can't be told");

        if (BesidesTheVersion != null)
        {
            builder.Append(", ").Append(same).Append(same == 1 ? " is" : " are").Append(" rebuilt without a change");
        }

        builder.Append(", as far as the definition shows.");

        // What the composite is itself reaches every member
        var own = Changes.Where(x => x.Key != "version" && x.Needs != ProjectionChangeAnswer.Nothing).ToArray();
        if (own.Length > 0) builder.Append(" The composite itself changed too: ").Append(list(own)).Append('.');

        if (BesidesTheVersion is { Answer: ProjectionChangeAnswer.Nothing })
        {
            builder.Append(" So the new version was probably not needed. ").Append(UnlessSomethingElse);
        }
        else if (BesidesTheVersion == null && Rank(Answer) >= Rank(ProjectionChangeAnswer.BackfillMember))
        {
            builder.Append(" A composite has one version, so a new one rebuilds all ").Append(total).Append('.');
        }

        return builder.ToString();
    }

    private string recommendForProjection()
    {
        if (BesidesTheVersion is { } besides)
        {
            return besides switch
            {
                { IsSame: true } =>
                    $"Nothing else changed as far as the definition shows, so the new version was probably not needed. {UnlessSomethingElse}",
                { OnlyTheFormatDiffers: true } or { Answer: ProjectionChangeAnswer.Unknown } =>
                    "Whether the new version was needed can't be told.",
                { Answer: ProjectionChangeAnswer.Nothing } =>
                    $"Only {list(besides.Changes)} changed as far as the definition shows, which changes no stored document. So the new version was probably not needed. {UnlessSomethingElse}",
                { DependsOnStoredEvents: true } =>
                    $"The new version is only needed when the store holds events of the added types ({string.Join(", ", AddedEventTypes)}), as far as the definition shows. Without them, only new events are affected.",
                _ => $"Without the new version, this change would have needed: {Label(besides.Answer)}."
            };
        }

        if (Answer == ProjectionChangeAnswer.Nothing)
        {
            return Changes.Any(x => DefinitionKeys.IsCodeBesideTheDocuments(x.Key))
                ? "Keep the version. Only what the projection does with new events or how it runs changed, as far as the definition shows."
                : "Keep the version, as far as the definition shows.";
        }

        if (DependsOnStoredEvents)
        {
            return "Keep the version when the store holds no events of the added types: only new events are affected then, as far as the definition shows.";
        }

        return Answer switch
        {
            ProjectionChangeAnswer.Unknown => "Decide by what you changed. The definition can't tell.",
            ProjectionChangeAnswer.Refold when Changes.All(x => DefinitionKeys.IsCode(x.Key) || x.Needs == ProjectionChangeAnswer.Nothing) =>
                "A new version or a rebuild, unless the change gives the same documents for the same events.",
            _ => "A new version or a rebuild."
        };
    }

    private const string UnlessSomethingElse =
        "Unless you changed something that a definition doesn't see, such as a helper in another class.";

    private string statusLabel() => Status switch
    {
        ProjectionDefinitionStatus.Same => "same",
        ProjectionDefinitionStatus.Added => "new projection",
        ProjectionDefinitionStatus.Removed => "removed",
        _ => DependsOnStoredEvents ? "Nothing or Re-fold" : Label(Answer)
    };

    // The members of a composite have its version, unless the store leaves them their own
    private static ProjectionDefinition atVersion(ProjectionDefinition definition, uint from, uint to)
        => definition.With(to, members: definition.Members
            .Select(x => x.Version == from ? atVersion(x, from, to) : x).ToArray());

    private static ProjectionDefinitionComparison compareSameVersion(ProjectionDefinition before, ProjectionDefinition after)
    {
        // marten#6532: an earlier version could not see into this projection, and recorded only that it is there.
        // Everything would read as added, the document too, and that is not a change to the projection
        if (holdsNothing(before) && !holdsNothing(after) && before.Components.GetValueOrDefault(DefinitionKeys.Kind) ==
            after.Components.GetValueOrDefault(DefinitionKeys.Kind))
        {
            return new ProjectionDefinitionComparison(after.Name, before, after)
            {
                Status = ProjectionDefinitionStatus.Changed,
                Answer = ProjectionChangeAnswer.Unknown,
                CodeUnknown = true,
                Advice =
                    "Unknown: the earlier definition holds nothing about this projection, because the version that recorded it could not see it. If the projection was not changed in this build, nothing is needed. Record the definition again."
            };
        }

        var notes = new List<string>();
        var codeCompared = canCompareCode(before, after, notes);

        var formatDiffers = before.HasCode && after.HasCode && before.Scheme != after.Scheme;

        // An owner (a class) whose code is in one definition and not in the other was not seen on one side. Its
        // components are not "removed" or "added": they are not comparable.
        var ownersBefore = codeOwners(before);
        var ownersAfter = codeOwners(after);

        var ownersOnOneSide = new HashSet<string>(ownersBefore, StringComparer.Ordinal);
        ownersOnOneSide.SymmetricExceptWith(ownersAfter);

        // Not when a class that is visible had nothing to hash before
        var codeUnknown = codeCompared
            ? ownersOnOneSide.Count > 0 && before.HasCode && after.HasCode
            : (before.HasCode || after.HasCode) && (before.HasCode || before.Code != ProjectionCodeVisibility.Visible) &&
              (after.HasCode || after.Code != ProjectionCodeVisibility.Visible);

        if (codeCompared)
        {
            foreach (var owner in ownersBefore.Except(ownersAfter, StringComparer.Ordinal).Concat(ownersAfter.Except(ownersBefore, StringComparer.Ordinal))
                         .OrderBy(x => x, StringComparer.Ordinal))
            {
                notes.Add($"The code of {owner} is in one definition and not in the other, so it was not compared.");
            }
        }

        // A class in an assembly that was built with another source generator than the last time
        var ownersOfAnotherScheme = codeCompared
            ? before.Components.Where(x => DefinitionKeys.IsCode(x.Key) &&
                                           after.Components.TryGetValue(x.Key, out var now) &&
                                           DefinitionKeys.SchemeOfHash(x.Value) != DefinitionKeys.SchemeOfHash(now))
                .Select(x => DefinitionKeys.CodeOwner(x.Key)).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (var owner in ownersOfAnotherScheme.OrderBy(x => x, StringComparer.Ordinal))
        {
            codeUnknown = true;
            notes.Add($"The code of {owner} was hashed by another version of the source generator, so it was not compared.");
        }

        var changes = new List<ComponentChange>();
        var addedEvents = addedKeys(before, after, DefinitionKeys.Event);

        foreach (var key in before.Components.Keys.Union(after.Components.Keys, StringComparer.Ordinal)
                     .OrderBy(x => x, StringComparer.Ordinal))
        {
            var had = before.Components.TryGetValue(key, out var old);
            var has = after.Components.TryGetValue(key, out var now);

            if (had && has && old == now) continue;

            // Recorded before this was part of a definition: nothing is known about it, and that isn't a change
            if (had != has && DefinitionKeys.IsMissingWhenRecordedEarlier(key))
            {
                if (key == DefinitionKeys.EventTypeFilter) notes.Add(RecordedEarlier);
                continue;
            }

            if (DefinitionKeys.IsCode(key))
            {
                if (!codeCompared) continue;

                var owner = DefinitionKeys.CodeOwner(key);
                if (!ownersBefore.Contains(owner) || !ownersAfter.Contains(owner)) continue;

                if (ownersOfAnotherScheme.Contains(owner)) continue;
            }

            var kind = !had ? ComponentChangeKind.Added : !has ? ComponentChangeKind.Removed : ComponentChangeKind.Changed;
            changes.Add(new ComponentChange(key, kind, old, now, needs(key, kind, old, now, addedEvents)));
        }

        // Also beside a change that needs more: what is done about that one may not be a rebuild
        if (changes.Count > 1 && changes.Any(x => x.Key == DefinitionKeys.Lifecycle && isInlineToAsync(x.Before, x.After)))
        {
            notes.Add(char.ToUpperInvariant(InlineToAsyncAdvice[0]) + InlineToAsyncAdvice[1..]);
        }

        var members = compareMembers(before, after);

        if (changes.Count == 0 && members.Count == 0)
        {
            if (before.IsSameAs(after))
            {
                return new ProjectionDefinitionComparison(after.Name, before, after)
                {
                    Status = ProjectionDefinitionStatus.Same,
                    Answer = ProjectionChangeAnswer.Nothing,
                    CodeCompared = codeCompared,
                    Notes = notes,
                    Advice = codeCompared
                        ? string.Empty
                        : "The structure is the same. The code was not compared."
                };
            }

            // The definitions differ only in what could not be compared: code that one side does not have, or
            // hashes under another scheme. That is a difference to record, and not a known change to the
            // projection.
            return new ProjectionDefinitionComparison(after.Name, before, after)
            {
                Status = ProjectionDefinitionStatus.Changed,
                Answer = ProjectionChangeAnswer.Unknown,
                CodeUnknown = true,
                CodeCompared = codeCompared,
                OnlyTheFormatDiffers = formatDiffers,
                Notes = notes,
                Advice = formatDiffers
                    ? "Unknown for the code: another version of JasperFx.Events recorded the earlier definition, and it hashes code differently. The structure is the same. That is no change to the projection by itself. Record the definition again."
                    : codeCompared && ownersOnOneSide.Count > 0
                        ? "Unknown: the structure is the same. Whether the code changed can't be told, because a class was renamed, moved, added or removed. If only its name changed, nothing is needed. Record the definition again."
                        : "Unknown: the structure is the same. Whether the code changed is unknown, because part of it could not be compared. Record the definition again."
            };
        }

        var addedMembers = changes
            .Where(x => x.Kind == ComponentChangeKind.Added && x.Key.StartsWith(DefinitionKeys.DocumentMember, StringComparison.Ordinal))
            .Select(x => x.Key[DefinitionKeys.DocumentMember.Length..]).ToArray();

        var addedEventTypes = addedEvents.Select(x => x[DefinitionKeys.Event.Length..])
            .OrderBy(x => x, StringComparer.Ordinal).ToList();

        // From a list of event types to every event type
        if (after.Components.ContainsKey(DefinitionKeys.Events) && !before.Components.ContainsKey(DefinitionKeys.Events))
        {
            addedEventTypes.Add("every event type");
        }

        var (answer, dependsOnEvents, advice) = changes.Count == 0
            ? (ProjectionChangeAnswer.Nothing, false, "Nothing for the projection itself: only its members differ, in ways that change no stored document.")
            : decide(changes, addedMembers, addedEventTypes.ToArray(), codeCompared);

        if (answer == ProjectionChangeAnswer.Nothing && codeUnknown)
        {
            answer = ProjectionChangeAnswer.Unknown;
            advice = changes.Count == 0
                ? "Unknown: part of the code could not be compared, so it may have changed."
                : $"Unknown: {list(changes)} changed, which changes no stored document. But part of the code could not be compared, so it may have changed too.";
        }

        foreach (var member in members)
        {
            if (Rank(member.Answer) > Rank(answer))
            {
                answer = member.Answer;
                dependsOnEvents = member.DependsOnStoredEvents;
                advice = answer == ProjectionChangeAnswer.Unknown
                    ? $"Unknown: whether member {member.Name} changed can't be told."
                    : $"Member {member.Name} needs the most: {Label(member.Answer)}. A composite has one version for all of its members.";
            }
        }

        return new ProjectionDefinitionComparison(after.Name, before, after)
        {
            Status = ProjectionDefinitionStatus.Changed,
            Answer = answer,
            Changes = changes,
            CodeCompared = codeCompared,
            CodeUnknown = codeUnknown,

            // A composite whose members are all that differs
            OnlyTheFormatDiffers = changes.Count == 0 && (formatDiffers || !codeUnknown) &&
                                   members.All(x => x.OnlyTheFormatDiffers),
            DependsOnStoredEvents = dependsOnEvents,
            AddedEventTypes = addedEventTypes,
            AddedMembers = addedMembers,
            Advice = advice,
            Notes = notes,
            Members = members
        };
    }

    // The kind, the lifecycle, and what the registration says by itself. No document, no handlers and no code
    private static bool holdsNothing(ProjectionDefinition definition)
    {
        return !definition.HasCode && definition.Code != ProjectionCodeVisibility.Visible && definition.Members.Count == 0
               && !definition.Components.ContainsKey(DefinitionKeys.Document)
               && !definition.Components.ContainsKey(DefinitionKeys.Events)
               && definition.Components.All(x =>
                   !x.Key.StartsWith(DefinitionKeys.Event, StringComparison.Ordinal) || x.Value == "handled");
    }

    private static bool canCompareCode(ProjectionDefinition before, ProjectionDefinition after, List<string> notes)
    {
        if (!before.HasCode && !after.HasCode)
        {
            if (before.Code != ProjectionCodeVisibility.Visible || after.Code != ProjectionCodeVisibility.Visible)
            {
                notes.Add("Code not compared: the source generator did not see this projection's code. " +
                          describeNotes(after.CodeNotes.Count > 0 ? after : before));
                return false;
            }

            // Visible, and nothing to hash: a framework projection class over a document without handlers
            return true;
        }

        if (!before.HasCode || !after.HasCode)
        {
            var missing = before.HasCode ? after : before;
            var side = before.HasCode ? "the definition now" : "the earlier definition";
            notes.Add($"Code not compared: {side} has no code hashes. " + describeNotes(missing));
            return false;
        }

        if (before.Scheme != after.Scheme)
        {
            notes.Add(
                $"Code not compared: the way of hashing it changed ({before.Scheme} -> {after.Scheme}) with a version of JasperFx.Events. That is no change to the projection.");
            return false;
        }

        if (before.Code != ProjectionCodeVisibility.Visible || after.Code != ProjectionCodeVisibility.Visible)
        {
            notes.Add("Code partly compared: " + describeNotes(after.CodeNotes.Count > 0 ? after : before));
        }

        return true;
    }

    private static string describeNotes(ProjectionDefinition definition)
    {
        return definition.CodeNotes.Count == 0
            ? "The answer is from structure alone."
            : string.Join("; ", definition.CodeNotes) + ". The answer is from structure alone for that part.";
    }

    private static HashSet<string> codeOwners(ProjectionDefinition definition)
    {
        return definition.Components.Keys.Where(DefinitionKeys.IsCode).Select(DefinitionKeys.CodeOwner)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static HashSet<string> addedKeys(ProjectionDefinition before, ProjectionDefinition after, string prefix)
    {
        return after.Components.Keys
            .Where(x => x.StartsWith(prefix, StringComparison.Ordinal) && !before.Components.ContainsKey(x))
            .ToHashSet(StringComparer.Ordinal);
    }

    // What one changed component needs when it is the only change
    private static ProjectionChangeAnswer needs(string key, ComponentChangeKind kind, string? old, string? now,
        HashSet<string> addedEvents)
    {
        // A rebuild runs no side effects, and these options never decide what is in a document
        if (DefinitionKeys.IsCodeBesideTheDocuments(key)) return ProjectionChangeAnswer.Nothing;

        if (DefinitionKeys.IsCode(key)) return ProjectionChangeAnswer.Refold;

        // It depends on where the projection starts, and that isn't in a definition
        if (key == DefinitionKeys.Lifecycle && isInlineToAsync(old, now)) return ProjectionChangeAnswer.Unknown;

        if (DefinitionKeys.SaysNothingAboutDocuments(key)) return ProjectionChangeAnswer.Nothing;

        if (key is DefinitionKeys.Kind or DefinitionKeys.Document or DefinitionKeys.Identity
            or DefinitionKeys.StreamTypeFilter)
        {
            return ProjectionChangeAnswer.NewVersion;
        }

        if (key.StartsWith(DefinitionKeys.DocumentMember, StringComparison.Ordinal))
        {
            return kind switch
            {
                ComponentChangeKind.Added => ProjectionChangeAnswer.BackfillMember,
                // Old documents still carry the member, and old JSON still reads
                ComponentChangeKind.Removed => ProjectionChangeAnswer.Refold,
                _ => ProjectionChangeAnswer.NewVersion
            };
        }

        if (key.StartsWith(DefinitionKeys.Event, StringComparison.Ordinal))
        {
            return kind switch
            {
                ComponentChangeKind.Added => ProjectionChangeAnswer.Refold,
                ComponentChangeKind.Removed => ProjectionChangeAnswer.NewVersion,
                // A kind of handler taken away is a handler removed. One added is new behaviour for stored events.
                _ => kinds(old).IsSubsetOf(kinds(now)) ? ProjectionChangeAnswer.Refold : ProjectionChangeAnswer.NewVersion
            };
        }

        if (key == DefinitionKeys.Events)
        {
            // From some event types to every one adds event types. The other way removes handlers.
            return kind == ComponentChangeKind.Added ? ProjectionChangeAnswer.Refold : ProjectionChangeAnswer.NewVersion;
        }

        if (key.StartsWith(DefinitionKeys.IdentityRule, StringComparison.Ordinal))
        {
            // A rule for an event type the projection did not handle before changes no stored document by itself
            var subject = key[DefinitionKeys.IdentityRule.Length..];
            return kind == ComponentChangeKind.Added && addedEvents.Contains(DefinitionKeys.Event + subject)
                ? ProjectionChangeAnswer.Refold
                : ProjectionChangeAnswer.NewVersion;
        }

        // Which events are read, a composite's stages, and any component a store added that this version of
        // JasperFx.Events does not know: the documents may differ, and their shape is not known to have changed.
        return ProjectionChangeAnswer.Refold;
    }

    private static bool isInlineToAsync(string? old, string? now)
        => old == nameof(ProjectionLifecycle.Inline) && now == nameof(ProjectionLifecycle.Async);

    private static HashSet<string> kinds(string? value)
    {
        return (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static (ProjectionChangeAnswer Answer, bool DependsOnStoredEvents, string Advice) decide(
        List<ComponentChange> changes, string[] addedMembers, string[] addedEventTypes, bool codeCompared)
    {
        var codeSuffix = codeCompared ? string.Empty : " The code was not compared, so a changed handler is not in this answer.";

        var newVersion = changes.Where(x => x.Needs == ProjectionChangeAnswer.NewVersion).ToArray();
        if (newVersion.Length > 0)
        {
            return (ProjectionChangeAnswer.NewVersion, false,
                $"New version, or a rebuild in place: {list(newVersion)} changed, which affects every stored document. That much is exact. Whether it becomes a new version or a rebuild in place is a deployment choice.{codeSuffix}");
        }

        var code = changes.Where(x => DefinitionKeys.IsCode(x.Key) && x.Needs != ProjectionChangeAnswer.Nothing).ToArray();
        var changedCode = code.Where(x => x.Kind != ComponentChangeKind.Added).ToArray();

        // Structure that needs a re-fold whatever the code did. An added event type, and an identity rule or a new
        // handler for it, is weighed after the members.
        var refold = changes.Where(x => x.Needs == ProjectionChangeAnswer.Refold && !DefinitionKeys.IsCode(x.Key)
                                        && !isPartOfAnAddedEventType(x)).ToArray();
        if (refold.Length > 0)
        {
            var removed = refold.Where(x => x.Kind == ComponentChangeKind.Removed &&
                                            x.Key.StartsWith(DefinitionKeys.DocumentMember, StringComparison.Ordinal)).ToArray();

            var why = removed.Length == refold.Length
                ? $"{list(removed)} removed or renamed. Stored documents still carry the old member until they are folded again. Old JSON still reads."
                : $"{list(refold)} changed.";

            return (ProjectionChangeAnswer.Refold, false, $"Re-fold: {why}{codeSuffix}");
        }

        if (addedMembers.Length > 0)
        {
            var handlers = code.Length > 0 ? $" Changed with it: {list(code)}." : string.Empty;
            var events = addedEventTypes.Length > 0 ? $" Newly handled: {string.Join(", ", addedEventTypes)}." : string.Empty;

            return (ProjectionChangeAnswer.BackfillMember, false,
                $"Backfill a member: {string.Join(", ", addedMembers)} added, nothing removed.{handlers}{events} This is advice: the check cannot tell whether the changed handlers only set the new member. {BackfillAdvice}{codeSuffix}");
        }

        if (changedCode.Length > 0)
        {
            return (ProjectionChangeAnswer.Refold, false,
                $"Re-fold if behaviour changed: {list(changedCode)} changed and the structure is the same. The check cannot tell a refactor from a change in behaviour, and a rename trips it too.");
        }

        if (addedEventTypes.Length > 0)
        {
            return (ProjectionChangeAnswer.Refold, true,
                $"Nothing if the store holds no events of the added types ({string.Join(", ", addedEventTypes)}), otherwise re-fold. This check has no database, so it cannot tell which.{codeSuffix}");
        }

        if (code.Length == 0 && changes.Any(x => x.Needs == ProjectionChangeAnswer.Unknown))
        {
            return (ProjectionChangeAnswer.Unknown, false, "Unknown: " + InlineToAsyncAdvice + codeSuffix);
        }

        if (code.Length > 0)
        {
            return (ProjectionChangeAnswer.Refold, false,
                $"Re-fold if behaviour changed: {list(code)} added and the structure is the same. The check cannot tell a refactor from a change in behaviour.");
        }

        return (ProjectionChangeAnswer.Nothing, false,
            $"Nothing: {list(changes)} changed, which changes no stored document.{codeSuffix}");
    }

    private static bool isPartOfAnAddedEventType(ComponentChange change)
    {
        return change.Kind == ComponentChangeKind.Added
               && (change.Key.StartsWith(DefinitionKeys.Event, StringComparison.Ordinal)
                   || change.Key.StartsWith(DefinitionKeys.IdentityRule, StringComparison.Ordinal)
                   || change.Key == DefinitionKeys.Events);
    }

    private static string list(IEnumerable<ComponentChange> changes)
    {
        return string.Join(", ", changes.Select(x => x.Key));
    }

    private static IReadOnlyList<ProjectionDefinitionComparison> compareMembers(ProjectionDefinition before,
        ProjectionDefinition after)
    {
        if (before.Members.Count == 0 && after.Members.Count == 0) return [];

        var result = new List<ProjectionDefinitionComparison>();
        var names = before.Members.Select(x => x.Name).Union(after.Members.Select(x => x.Name), StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal);

        foreach (var name in names)
        {
            var comparison = Compare(before.Members.FirstOrDefault(x => x.Name == name),
                after.Members.FirstOrDefault(x => x.Name == name));

            comparison._isMember = true;
            if (!comparison.IsSame) result.Add(comparison);
        }

        return result;
    }
}
