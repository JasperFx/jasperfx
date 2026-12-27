using JasperFx.Events.Appending;
using JasperFx.MultiTenancy;

namespace JasperFx.Events.InMemory;

public partial class InMemoryEventOperations
{
    /// <summary>
    /// The version each stream's pending events were stamped from by <c>ProjectLatestForCommit</c>, which the commit
    /// must still start them from (jasperfx#1524).
    /// </summary>
    private readonly Dictionary<StreamAction, long> _versionsPinnedForCommit = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Project the aggregate <typeparamref name="T" /> for the stream, including the events pending in this session,
    /// exactly as <c>SaveChangesAsync()</c> will write it: the pending events are given now the versions, event ids,
    /// timestamps and session metadata that the commit then keeps. Nothing is stored. Behaves as
    /// <see cref="ProjectLatest{T}(Guid,CancellationToken)" /> when the stream has no pending events.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Marten's, Polecat's and Fisher's <c>ProjectLatestForCommit</c>, so their shared compliance facts run here
    /// (jasperfx#1524). It rests on the commit keeping what is already set: the client-side append plan leaves an
    /// event's id, timestamp and metadata alone, and re-derives the same versions or refuses the commit on the
    /// expected version.
    /// </para>
    /// <para>
    /// Throws <see cref="InvalidOperationException" /> when the stream's version is not known before the commit: start
    /// it with <c>StartStream</c>, fetch it with <c>FetchForWriting</c>, or append with an expected version. The
    /// commit refuses a stream whose expected version changed after the call; call this again after the last change.
    /// Events appended after the call are not covered by it, and session metadata not set at the call is filled in at
    /// commit.
    /// </para>
    /// </remarks>
    public ValueTask<T?> ProjectLatestForCommit<T>(Guid id, CancellationToken cancellation = default) where T : class
    {
        assertGuidIdentity();
        prepareEventsAsTheCommitWill(id);
        return projectLatestAsync<T>(id, cancellation);
    }

    /// <inheritdoc cref="ProjectLatestForCommit{T}(Guid,CancellationToken)" />
    public ValueTask<T?> ProjectLatestForCommit<T>(string id, CancellationToken cancellation = default) where T : class
    {
        assertStringIdentity();
        prepareEventsAsTheCommitWill(id);
        return projectLatestAsync<T>(id, cancellation);
    }

    private void prepareEventsAsTheCommitWill(object streamId)
    {
        if (!_streams.TryGetValue(streamId, out var stream) || stream.Events.Count == 0) return;

        long startingVersion;
        if (stream.ActionType == StreamActionType.Start)
        {
            startingVersion = 0;
        }
        else if (stream.ExpectedVersionOnServer is { } expected)
        {
            startingVersion = expected;
        }
        else
        {
            throw new InvalidOperationException(
                $"ProjectLatestForCommit() cannot know the versions of the events pending for stream '{streamId}' " +
                "until the session commits. Use FetchForWriting(), StartStream(), or Append() with an expected " +
                "version, or ProjectLatest() if the event metadata is not needed.");
        }

        // The tenant the commit gives every event, so the stamp below leaves it as the commit will
        foreach (var @event in stream.Events)
        {
            @event.TenantId = _session.TenantId;
        }

        var row = stream.ActionType == StreamActionType.Start
            ? StreamRowSnapshot.Missing
            : StreamRowSnapshot.Live(startingVersion);

        ClientSideAppendPlanner.NumberAhead([stream], _ => row, new ClientSideAppendContext
        {
            Metadata = _session,
            Timestamp = Registry.TimeProvider.GetUtcNow(),
            AppendMode = EventAppendMode.Rich,
            Tenancy = TenancyStyle.Single
        });

        _versionsPinnedForCommit[stream] = startingVersion;
    }

    /// <summary>
    /// Refuse a commit whose stream changed its expected version after <c>ProjectLatestForCommit</c>, before anything
    /// is written. Without it the commit would go through with versions the returned aggregate does not have.
    /// </summary>
    internal void AssertVersionsPinnedForCommitAreUnchanged()
    {
        if (_versionsPinnedForCommit.Count == 0) return;

        foreach (var (stream, pinned) in _versionsPinnedForCommit)
        {
            // A stream ejected or replaced since the call is no longer part of this commit
            if (!_streams.Values.Contains(stream)) continue;

            var current = stream.ActionType == StreamActionType.Start ? 0 : stream.ExpectedVersionOnServer;
            if (current != pinned)
            {
                throw new InvalidOperationException(
                    $"The expected version of stream '{(object?)stream.Key ?? stream.Id}' changed from {pinned} to " +
                    $"{current?.ToString() ?? "none"} after ProjectLatestForCommit(), by fetching it for writing " +
                    "again or appending with a new expected version, so the aggregate it returned no longer matches " +
                    "this commit. Call ProjectLatestForCommit() again after the last change to the stream.");
            }
        }
    }
}
