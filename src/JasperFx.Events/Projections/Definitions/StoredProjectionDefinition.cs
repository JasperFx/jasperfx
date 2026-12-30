using System.Text;
using System.Text.Json;

namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// What a store found when it compared a running projection's definition with the one it had stored
/// (marten#6006).
/// </summary>
public enum ProjectionDefinitionFinding
{
    /// <summary>Nothing was stored for this projection and version. The running definition is recorded as clean.</summary>
    FirstSeen,

    /// <summary>
    /// The running definition is the stored one, and the documents were built under it. There is something to store all
    /// the same when the stored one was recorded before all of today's components were part of a definition.
    /// </summary>
    Unchanged,

    /// <summary>
    /// The running definition is the stored one, but the documents were last fully built under an earlier one.
    /// Nothing new happened at this start. The state stays until a rebuild finishes or somebody accepts it.
    /// </summary>
    StillMixed,

    /// <summary>
    /// The running definition differs from the stored one, with the same version. From now on the stored
    /// documents are a mix of two definitions. Not when the comparison answers
    /// <see cref="ProjectionChangeAnswer.Unknown" />: nothing says that they are, so the running definition is stored as
    /// the clean one. Report that once, and don't refuse the projection for it.
    /// </summary>
    Changed,

    /// <summary>
    /// The running definition is one the store has seen replaced by a later one: this node runs older code than
    /// another node has already run. Detected and reported. Nothing is refused and nothing is written.
    /// </summary>
    Superseded
}

/// <summary>
/// The result of <see cref="StoredProjectionDefinition.Evaluate" />.
/// </summary>
/// <param name="Finding">What was found.</param>
/// <param name="ToStore">
/// The state to write, or null when the stored state stands. With <see cref="ProjectionDefinitionFinding.Unchanged" /> it is
/// the same definition with the components that the stored one was recorded without. Nothing changed, and nothing has to be
/// reported. Until it is written, a change to those components goes unnoticed.
/// </param>
/// <param name="AgainstClean">
/// The running definition compared with the one the documents were last fully built under. Null for
/// <see cref="ProjectionDefinitionFinding.FirstSeen" /> and <see cref="ProjectionDefinitionFinding.Unchanged" />.
/// </param>
public sealed record ProjectionDefinitionEvaluation(
    ProjectionDefinitionFinding Finding,
    StoredProjectionDefinition? ToStore,
    ProjectionDefinitionComparison? AgainstClean);

/// <summary>
/// What a store keeps per projection name and version when it tracks definitions (marten#6006), and the rules
/// for it, with no storage of its own: a store reads its row into this, calls <see cref="Evaluate" /> when a
/// shard starts, and writes <see cref="ProjectionDefinitionEvaluation.ToStore" /> back when there is one.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Clean" /> is the definition the documents were last fully built under.
/// <see cref="Current" /> is the one running now. When they differ the documents are <see cref="IsMixed" />: some
/// were written by one definition and some by another. That clears only through <see cref="Accept" />, which a
/// store calls when a rebuild of the projection finishes or when somebody accepts the state by hand. It never
/// clears by itself.
/// </para>
/// <para>
/// <see cref="History" /> holds the definitions that were current before, oldest first, so that a node running
/// one of them can be told apart from a node running something new.
/// </para>
/// </remarks>
public sealed class StoredProjectionDefinition
{
    /// <summary>How many earlier definitions are kept.</summary>
    public const int MaxHistory = 20;

    public StoredProjectionDefinition(ProjectionDefinition clean, ProjectionDefinition current,
        IEnumerable<ProjectionDefinition>? history = null)
    {
        Clean = clean ?? throw new ArgumentNullException(nameof(clean));
        Current = current ?? throw new ArgumentNullException(nameof(current));
        History = (history ?? []).ToArray();
    }

    /// <summary>The definition the stored documents were last fully built under.</summary>
    public ProjectionDefinition Clean { get; }

    /// <summary>The definition that ran last.</summary>
    public ProjectionDefinition Current { get; }

    /// <summary>The definitions that were current before, oldest first, <see cref="MaxHistory" /> at most.</summary>
    public IReadOnlyList<ProjectionDefinition> History { get; }

    /// <summary>Are the stored documents a mix of two definitions?</summary>
    public bool IsMixed => !Clean.IsSameAs(Current);

    /// <summary>
    /// Compare the definition a node is about to run with the stored state.
    /// </summary>
    /// <param name="stored">The stored state, or null when there is none for this projection and version.</param>
    /// <param name="running">The definition of this build.</param>
    public static ProjectionDefinitionEvaluation Evaluate(StoredProjectionDefinition? stored, ProjectionDefinition running)
    {
        ArgumentNullException.ThrowIfNull(running);

        if (stored == null)
        {
            return new ProjectionDefinitionEvaluation(ProjectionDefinitionFinding.FirstSeen,
                new StoredProjectionDefinition(running, running), null);
        }

        if (running.IsSameAs(stored.Current))
        {
            if (stored.IsMixed)
            {
                return new ProjectionDefinitionEvaluation(ProjectionDefinitionFinding.StillMixed, null,
                    ProjectionDefinitionComparison.Compare(stored.Clean, running));
            }

            // marten#5247: recorded before all of today's components were part of a definition. Written again once, so
            // that a change to them is seen from now on. The earlier one goes to the history, because a node of the
            // version that recorded it may still run
            return new ProjectionDefinitionEvaluation(ProjectionDefinitionFinding.Unchanged,
                running.Equals(stored.Current) ? null : new StoredProjectionDefinition(running, running, historyWithCurrent()),
                null);
        }

        // Older code than another node has already run. That includes going back to the clean definition: the
        // documents written in between are still there.
        if (stored.History.Any(x => running.Equals(x) || (running.IsSameAs(x) && !stored.Current.IsSameAs(x))))
        {
            return new ProjectionDefinitionEvaluation(ProjectionDefinitionFinding.Superseded, null,
                ProjectionDefinitionComparison.Compare(stored.Clean, running));
        }

        // The documents are a mix already, and an upgrade of JasperFx.Events must not make that unclear: what is recorded
        // says what changed, and this build's definition can't be compared with it. A rebuild settles both.
        if (stored.IsMixed && ProjectionDefinitionComparison.Compare(stored.Current, running).OnlyTheFormatDiffers)
        {
            return new ProjectionDefinitionEvaluation(ProjectionDefinitionFinding.StillMixed, null,
                ProjectionDefinitionComparison.Compare(stored.Clean, stored.Current));
        }

        var againstClean = ProjectionDefinitionComparison.Compare(stored.Clean, running);

        // Whether anything changed can't be told: a renamed class, or a definition that an earlier version recorded in
        // another format or without seeing the code (marten#6532). That is no reason to call the documents a mix.
        var clean = againstClean.Answer == ProjectionChangeAnswer.Unknown && !stored.IsMixed ? running : stored.Clean;

        return new ProjectionDefinitionEvaluation(ProjectionDefinitionFinding.Changed,
            new StoredProjectionDefinition(clean, running, historyWithCurrent()), againstClean);

        List<ProjectionDefinition> historyWithCurrent()
        {
            var history = stored.History.Append(stored.Current).ToList();
            if (history.Count > MaxHistory) history.RemoveRange(0, history.Count - MaxHistory);
            return history;
        }
    }

    /// <summary>
    /// The state after a rebuild of the projection finished, or after somebody accepted the mixed state: the
    /// current definition becomes the clean one.
    /// </summary>
    public StoredProjectionDefinition Accept() => new(Current, Current, History);

    /// <summary>The history as a JSON array of definitions, for a store that keeps it in one column.</summary>
    public string HistoryToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, ProjectionDefinition.WriterOptions))
        {
            writer.WriteStartArray();
            foreach (var definition in History) definition.WriteTo(writer);
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    /// <summary>
    /// Read the state back from what <see cref="ProjectionDefinition.ToJson" /> and
    /// <see cref="HistoryToJson" /> wrote.
    /// </summary>
    public static StoredProjectionDefinition FromJson(string clean, string current, string? history)
    {
        var earlier = new List<ProjectionDefinition>();

        if (!string.IsNullOrWhiteSpace(history))
        {
            try
            {
                using var document = JsonDocument.Parse(history);
                foreach (var element in document.RootElement.EnumerateArray())
                {
                    earlier.Add(ProjectionDefinition.ReadFrom(element));
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                throw new FormatException("This is not a history of projection definitions: " + e.Message, e);
            }
        }

        return new StoredProjectionDefinition(ProjectionDefinition.FromJson(clean), ProjectionDefinition.FromJson(current), earlier);
    }
}
