namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// jasperfx#1569: what one database has recorded for one projection name and version, for a monitoring tool. Read with
/// <see cref="IEventStore.FetchRecordedProjectionDefinitionsAsync" />. The same for every store.
/// </summary>
/// <param name="DatabaseIdentifier">The database the definition is recorded in.</param>
/// <param name="Name">The projection's name.</param>
/// <param name="Version">The projection's version.</param>
/// <param name="Stored">
///     The definition the documents were last fully built under, the one that ran last, and the ones before it.
/// </param>
/// <param name="RegisteredBy">
///     The assembly that holds the projection, with its informational version, as the node that wrote the current
///     definition saw it. For display only. Null when the store doesn't record it.
/// </param>
/// <param name="CreatedAt">When the projection was first seen in this database.</param>
/// <param name="ChangedAt">When the current definition was stored.</param>
/// <param name="CleanAt">When the clean definition was stored: first seen, a finished rebuild, or an accepted change.</param>
public sealed record RecordedProjectionDefinition(
    string DatabaseIdentifier,
    string Name,
    uint Version,
    StoredProjectionDefinition Stored,
    string? RegisteredBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset ChangedAt,
    DateTimeOffset CleanAt)
{
    /// <summary>
    /// Are the stored documents a mix of two definitions? True from a change without a version bump until the
    /// projection is rebuilt or the change is accepted.
    /// </summary>
    public bool IsMixed => Stored.IsMixed;

    /// <summary>
    /// What changed between the definition the documents were built under and the one that ran last, or null when the
    /// documents are not mixed.
    /// </summary>
    public RecordedDefinitionChange? Change =>
        IsMixed ? RecordedDefinitionChange.From(ProjectionDefinitionComparison.Compare(Stored.Clean, Stored.Current)) : null;

    /// <summary>
    /// For a composite projection, one entry for each member of the definition that ran last: whether its documents are
    /// mixed, and whether the composite's version kept them or rebuilt them. Empty for any other projection.
    /// </summary>
    public IReadOnlyList<RecordedMemberDefinition> Members { get; init; } = [];

    /// <summary>
    /// The members of <paramref name="recorded" />'s composite projections, filled in from the other rows of the same
    /// database. A store calls this before it hands the rows out.
    /// </summary>
    /// <param name="recorded">What one database has recorded.</param>
    /// <param name="keepsUnchangedMembers">
    ///     Does the store let a member of this composite, by name, keep its documents when the composite gets a new
    ///     version? False for a store that rebuilds every member with its composite.
    /// </param>
    public static IReadOnlyList<RecordedProjectionDefinition> WithMembers(
        IReadOnlyList<RecordedProjectionDefinition> recorded, Func<string, bool> keepsUnchangedMembers)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        ArgumentNullException.ThrowIfNull(keepsUnchangedMembers);

        return recorded.Select(row =>
        {
            var current = row.Stored.Current;
            if (current.Members.Count == 0) return row;

            // The version this one replaced, as this database has recorded it
            var earlier = recorded
                .Where(x => x.DatabaseIdentifier == row.DatabaseIdentifier && x.Name == row.Name && x.Version < row.Version)
                .MaxBy(x => x.Version)?.Stored.Current;
            var keeps = earlier != null && keepsUnchangedMembers(row.Name);

            var members = current.Members.Select(member =>
            {
                var clean = row.Stored.Clean.Members.FirstOrDefault(x => x.Name == member.Name);
                var before = earlier?.Members.FirstOrDefault(x => x.Name == member.Name);

                var documents = before == null ? MemberDocuments.New
                    : keeps && before.IsSameAs(member) ? MemberDocuments.Kept
                    : MemberDocuments.Rebuilt;

                return new RecordedMemberDefinition(member.Name, clean != null && !clean.IsSameAs(member), documents);
            }).ToArray();

            return row with { Members = members };
        }).ToArray();
    }
}

/// <summary>What became of a composite member's documents when its composite got the version it has now.</summary>
public enum MemberDocuments
{
    /// <summary>The composite has no earlier version in this database, or the member wasn't part of it.</summary>
    New,

    /// <summary>The member was rebuilt with the composite. On a store that doesn't keep members, that is every member.</summary>
    Rebuilt,

    /// <summary>
    /// The member's definition is the same as in the earlier version, and the store let it keep its documents
    /// (<c>KeepUnchangedMembers</c> on a composite with one stage). Told from the recorded definitions and the store's
    /// rules. Nothing looks at the tables.
    /// </summary>
    Kept
}

/// <summary>One member of a recorded composite projection.</summary>
/// <param name="Name">The member's name.</param>
/// <param name="IsMixed">Did the member's definition change since the composite's documents were last fully built?</param>
/// <param name="Documents">Whether the composite's version kept the member's documents or rebuilt them.</param>
public sealed record RecordedMemberDefinition(string Name, bool IsMixed, MemberDocuments Documents);

/// <summary>
/// jasperfx#1569: a comparison of two definitions in a form a console or a tool can show without reading text: the
/// changed components, the answer, and its caveat.
/// </summary>
/// <param name="Answer">What the change needs.</param>
/// <param name="AnswerLabel">The answer as a short label: Unknown, Nothing, Backfill a member, Re-fold, New version.</param>
/// <param name="Caveat">The answer, why, and how far to trust it, in one sentence or two. Empty when there is nothing to say.</param>
/// <param name="Recommendation">What to do about it, for somebody who doesn't read components. Empty when there is none.</param>
/// <param name="Changes">The components that differ, in ordinal order of the key.</param>
/// <param name="Notes">What was not compared, and why.</param>
/// <param name="CodeCompared">Was the code compared, or only the structure?</param>
/// <param name="Members">For a composite, the members that are not the same, each compared in the same way.</param>
public sealed record RecordedDefinitionChange(
    ProjectionChangeAnswer Answer,
    string AnswerLabel,
    string Caveat,
    string Recommendation,
    IReadOnlyList<ComponentChange> Changes,
    IReadOnlyList<string> Notes,
    bool CodeCompared,
    IReadOnlyList<RecordedMemberChange> Members)
{
    /// <summary>The same, from a comparison.</summary>
    public static RecordedDefinitionChange From(ProjectionDefinitionComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        return new RecordedDefinitionChange(comparison.Answer, ProjectionDefinitionComparison.Label(comparison.Answer),
            comparison.Advice, comparison.Recommendation, comparison.Changes, comparison.Notes, comparison.CodeCompared,
            comparison.Members.Select(x => new RecordedMemberChange(x.Name, From(x))).ToArray());
    }
}

/// <summary>One member of a composite in a <see cref="RecordedDefinitionChange" />.</summary>
public sealed record RecordedMemberChange(string Name, RecordedDefinitionChange Change);

/// <summary>
/// jasperfx#1569: what <see cref="IEventStore.FetchRecordedProjectionDefinitionsAsync" /> found in one database.
/// </summary>
/// <param name="DatabaseIdentifier">The database.</param>
/// <param name="Definitions">What the database has recorded, every name and version.</param>
/// <param name="NotRecorded">
///     The projections of this build that the database has no definition of yet, by name and version: a projection that
///     hasn't started there since the store began to track definitions.
/// </param>
public sealed record DatabaseProjectionDefinitions(
    string DatabaseIdentifier,
    IReadOnlyList<RecordedProjectionDefinition> Definitions,
    IReadOnlyList<ProjectionDefinitionKey> NotRecorded);

/// <summary>A projection's name and version.</summary>
public sealed record ProjectionDefinitionKey(string Name, uint Version);
