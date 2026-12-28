using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JasperFx.Events.Projections;
using Shouldly;
using Xunit;

namespace JasperFx.Events.ComplianceTests;

#region ProjectLatestForCommit events and aggregates (jasperfx#1524)

public record CommitTraceOpened(string Origin);

public record CommitTraceScanned(string Place);

/// <summary>What the ProjectLatestForCommit facts read off a trace, whichever identity keys it.</summary>
public interface IComplianceCommitTrace
{
    /// <summary>Each scan as <c>place@version;</c>, in order.</summary>
    string Scans { get; }

    long LastVersion { get; }
    DateTimeOffset LastTimestamp { get; }
    Guid LastEventId { get; }
    string? LastCorrelationId { get; }
    string? LastUserName { get; }
}

/// <summary>
/// Copies the envelope of the last event it applied, so a fact can compare what <c>ProjectLatestForCommit</c> returned
/// with what the commit stored, metadata included, by comparing two records. Marten's <c>Shipment</c>, Polecat's
/// <c>CommitShipment</c> and Fisher's <c>CommitTrace</c>, merged.
/// </summary>
public partial record ComplianceCommitTrace : IComplianceCommitTrace
{
    public Guid Id { get; set; }
    public string Scans { get; set; } = string.Empty;
    public long LastVersion { get; set; }
    public DateTimeOffset LastTimestamp { get; set; }
    public Guid LastEventId { get; set; }
    public string? LastCorrelationId { get; set; }
    public string? LastUserName { get; set; }

    // The identity is set from the event, so no comparison depends on whether a read path sets it
    public static ComplianceCommitTrace Create(IEvent<CommitTraceOpened> e)
        => new ComplianceCommitTrace { Id = e.StreamId }.record(e);

    public void Apply(IEvent<CommitTraceScanned> e)
    {
        Scans += $"{e.Data.Place}@{e.Version};";
        record(e);
    }

    private ComplianceCommitTrace record(IEvent e)
    {
        LastVersion = e.Version;
        LastTimestamp = e.Timestamp;
        LastEventId = e.Id;
        LastCorrelationId = e.CorrelationId;
        LastUserName = e.UserName;
        return this;
    }
}

/// <summary><see cref="ComplianceCommitTrace" /> on a string-keyed store.</summary>
public partial record StringComplianceCommitTrace : IComplianceCommitTrace
{
    public string Id { get; set; } = string.Empty;
    public string Scans { get; set; } = string.Empty;
    public long LastVersion { get; set; }
    public DateTimeOffset LastTimestamp { get; set; }
    public Guid LastEventId { get; set; }
    public string? LastCorrelationId { get; set; }
    public string? LastUserName { get; set; }

    public static StringComplianceCommitTrace Create(IEvent<CommitTraceOpened> e)
        => new StringComplianceCommitTrace { Id = e.StreamKey! }.record(e);

    public void Apply(IEvent<CommitTraceScanned> e)
    {
        Scans += $"{e.Data.Place}@{e.Version};";
        record(e);
    }

    private StringComplianceCommitTrace record(IEvent e)
    {
        LastVersion = e.Version;
        LastTimestamp = e.Timestamp;
        LastEventId = e.Id;
        LastCorrelationId = e.CorrelationId;
        LastUserName = e.UserName;
        return this;
    }
}

/// <summary>How a <c>ProjectLatestForCommit</c> fact gets events pending for the stream.</summary>
public enum CommitPendingShape
{
    /// <summary><c>FetchForWriting</c> on an existing stream, then <c>AppendOne</c>.</summary>
    FetchForWriting,

    /// <summary><c>StartStream</c> of a new stream.</summary>
    StartStream,

    /// <summary><c>Append</c> to an existing stream with an expected version.</summary>
    AppendWithExpectedVersion
}

#endregion

// jasperfx#1524: ProjectLatestForCommit, in every cell of the FetchLatest suite (inline, live and async, Guid and string
// keyed). Merged from Marten's project_latest_for_commit_tests, Polecat's project_latest_for_commit_tests and Fisher's
// project_latest_for_commit. Only the rules the three agree on are facts; see the README for what stays local.
public abstract partial class FetchLatestComplianceBase<TFixture, TOperations, TQuerySession, TTab>
{
    // Long enough for the clock to move on, at Fisher's millisecond precision too, so a timestamp the commit stamped
    // again would differ from the one the call stamped
    private Task theClockMovesOn() => Task.Delay(50, Cancellation);

    private void skipUnlessProjectLatestForCommit()
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsProjectLatestForCommit,
            "This event store does not implement ProjectLatestForCommit.");
    }

    private Task<T?> projectLatestForCommitAsync<T>(TOperations session, object streamId) where T : class
        => theFixture.ProjectLatestForCommitAsync<T>(session, streamId, Cancellation).AsTask();

    private Task<IReadOnlyList<IEvent>> fetchStreamAsync(IEventStoreOperations events, object streamId)
        => streamId is Guid id
            ? events.FetchStreamAsync(id, token: Cancellation)
            : events.FetchStreamAsync((string)streamId, token: Cancellation);

    private void stamp(TOperations session, string suffix)
    {
        SetCorrelationId(session, "correlation-" + suffix);
        SetUserName(session, "user-" + suffix);
    }

    /// <summary>A trace committed as opened at York and scanned at Selby, so its stream is at version 2.</summary>
    private async Task<object> aCommittedTraceAsync<TTrace>() where TTrace : class
    {
        var streamId = ComplianceStreams.NewKey(Identity, "trace");

        await using var session = OpenSession();
        stamp(session, "seed");
        ComplianceStreams.StartStream<TTrace>(EventsFor(session), streamId,
            new object[] { new CommitTraceOpened("York"), new CommitTraceScanned("Selby") });
        await SaveChangesAsync(session);

        return streamId;
    }

    /// <summary>
    /// The property under test: what the call returned is what the stored events fold to, and what
    /// <c>FetchLatest</c> answers once the session has committed (Marten's and Polecat's <c>shouldMatchTheCommit</c>).
    /// </summary>
    private async Task shouldMatchTheCommitAsync<TTrace>(TTrace? returned, object streamId) where TTrace : class
    {
        await using var query = OpenSession();
        var folded = await ComplianceStreams.AggregateStream<TTrace>(EventsFor(query), streamId, Cancellation);
        var latest = await ComplianceStreams.FetchLatest<TTrace>(EventsFor(query), streamId, Cancellation);

        returned.ShouldNotBeNull();
        folded.ShouldNotBeNull();
        returned.ShouldBe(folded);
        latest.ShouldBe(folded);
    }

    private Task forEachIdentity(Func<Task> guid, Func<Task> @string)
        => Identity == StreamIdentity.AsString ? @string() : guid();

    /// <summary>
    /// The aggregate the call returns is the aggregate the commit writes, for each way a session gets events pending
    /// with a known version. On the inline leaf the stored snapshot is that aggregate too, and a started stream
    /// numbers from one.
    /// </summary>
    [Theory]
    [InlineData(CommitPendingShape.FetchForWriting)]
    [InlineData(CommitPendingShape.StartStream)]
    [InlineData(CommitPendingShape.AppendWithExpectedVersion)]
    public Task project_latest_for_commit_returns_the_aggregate_the_commit_writes(CommitPendingShape shape)
        => forEachIdentity(() => returnsTheAggregateTheCommitWrites<ComplianceCommitTrace>(shape),
            () => returnsTheAggregateTheCommitWrites<StringComplianceCommitTrace>(shape));

    private async Task returnsTheAggregateTheCommitWrites<TTrace>(CommitPendingShape shape)
        where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();

        var streamId = shape == CommitPendingShape.StartStream
            ? ComplianceStreams.NewKey(Identity, "trace")
            : await aCommittedTraceAsync<TTrace>();

        TTrace? returned;
        await using (var session = OpenSession())
        {
            stamp(session, "call");
            var events = EventsFor(session);

            switch (shape)
            {
                case CommitPendingShape.FetchForWriting:
                    var stream = await ComplianceStreams.FetchForWriting<TTrace>(events, streamId, Cancellation);
                    stream.AppendOne(new CommitTraceScanned("Leeds"));
                    break;
                case CommitPendingShape.StartStream:
                    ComplianceStreams.StartStream<TTrace>(events, streamId,
                        new object[] { new CommitTraceOpened("York"), new CommitTraceScanned("Leeds") });
                    break;
                default:
                    ComplianceStreams.Append(events, streamId, 3, new CommitTraceScanned("Leeds"));
                    break;
            }

            returned = await projectLatestForCommitAsync<TTrace>(session, streamId);

            await theClockMovesOn();
            await SaveChangesAsync(session);
        }

        returned.ShouldNotBeNull();
        var expectedVersion = shape == CommitPendingShape.StartStream ? 2 : 3;
        returned.LastVersion.ShouldBe(expectedVersion);
        returned.Scans.ShouldEndWith($"Leeds@{expectedVersion};");
        returned.LastCorrelationId.ShouldBe("correlation-call");
        returned.LastUserName.ShouldBe("user-call");
        returned.LastTimestamp.ShouldNotBe(default);

        await shouldMatchTheCommitAsync(returned, streamId);

        await using var query = OpenSession();
        (await fetchStreamAsync(EventsFor(query), streamId)).Select(x => x.Version).ToArray()
            .ShouldBe(Enumerable.Range(1, expectedVersion).Select(x => (long)x).ToArray());

        if (Lifecycle == ProjectionLifecycle.Inline)
        {
            (await LoadDocumentAsync<TTrace>(query, streamId)).ShouldBe(returned);
        }
    }

    /// <summary>
    /// The commit keeps the version, event id, timestamp and session metadata the call assigned, though the clock and
    /// the session's metadata moved on before it ran.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_keeps_the_values_the_call_assigned()
        => forEachIdentity(keepsTheValuesTheCallAssigned<ComplianceCommitTrace>,
            keepsTheValuesTheCallAssigned<StringComplianceCommitTrace>);

    private async Task keepsTheValuesTheCallAssigned<TTrace>() where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        TTrace? returned;
        await using (var session = OpenSession())
        {
            stamp(session, "call");
            var stream = await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new CommitTraceScanned("Leeds"));

            returned = await projectLatestForCommitAsync<TTrace>(session, streamId);

            // Everything the commit would assign is different by the time it runs
            await theClockMovesOn();
            stamp(session, "commit");
            await SaveChangesAsync(session);
        }

        returned.ShouldNotBeNull();
        returned.LastVersion.ShouldBe(3);
        returned.LastCorrelationId.ShouldBe("correlation-call");
        returned.LastUserName.ShouldBe("user-call");

        await using var query = OpenSession();
        var stored = (await fetchStreamAsync(EventsFor(query), streamId)).Last();
        stored.Version.ShouldBe(3);
        stored.Id.ShouldBe(returned.LastEventId);
        stored.Timestamp.ShouldBe(returned.LastTimestamp);
        stored.CorrelationId.ShouldBe("correlation-call");
        stored.UserName.ShouldBe("user-call");

        await shouldMatchTheCommitAsync(returned, streamId);
    }

    /// <summary>Session metadata not set when the call ran is filled in by the commit, as without the call.</summary>
    [Fact]
    public Task project_latest_for_commit_leaves_session_metadata_unset_at_the_call_to_the_commit()
        => forEachIdentity(sessionMetadataUnsetAtTheCallIsFilledAtCommit<ComplianceCommitTrace>,
            sessionMetadataUnsetAtTheCallIsFilledAtCommit<StringComplianceCommitTrace>);

    private async Task sessionMetadataUnsetAtTheCallIsFilledAtCommit<TTrace>()
        where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        TTrace? returned;
        await using (var session = OpenSession())
        {
            // Explicitly unset, so an ambient activity cannot seed them
            SetCorrelationId(session, null);
            SetUserName(session, null);

            var stream = await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new CommitTraceScanned("Leeds"));

            returned = await projectLatestForCommitAsync<TTrace>(session, streamId);

            stamp(session, "commit");
            await SaveChangesAsync(session);
        }

        returned.ShouldNotBeNull();
        returned.LastCorrelationId.ShouldBeNull();
        returned.LastUserName.ShouldBeNull();

        await using var query = OpenSession();
        var stored = (await fetchStreamAsync(EventsFor(query), streamId)).Last();
        stored.CorrelationId.ShouldBe("correlation-commit");
        stored.UserName.ShouldBe("user-commit");

        // Everything else is what the call returned
        var folded = await ComplianceStreams.AggregateStream<TTrace>(EventsFor(query), streamId, Cancellation);
        folded.ShouldNotBeNull();
        folded.Scans.ShouldBe(returned.Scans);
        folded.LastVersion.ShouldBe(returned.LastVersion);
        folded.LastEventId.ShouldBe(returned.LastEventId);
        folded.LastTimestamp.ShouldBe(returned.LastTimestamp);
    }

    /// <summary>
    /// Calling again with nothing new answers the same; calling again after another append covers the new event, and
    /// the event the first call stamped keeps what it was given.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_called_again_after_another_append_covers_the_new_event()
        => forEachIdentity(callingAgainCoversTheNewEvent<ComplianceCommitTrace>,
            callingAgainCoversTheNewEvent<StringComplianceCommitTrace>);

    private async Task callingAgainCoversTheNewEvent<TTrace>() where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        TTrace? first;
        TTrace? third;
        await using (var session = OpenSession())
        {
            stamp(session, "call");
            var stream = await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new CommitTraceScanned("Leeds"));

            first = await projectLatestForCommitAsync<TTrace>(session, streamId);
            await theClockMovesOn();
            var second = await projectLatestForCommitAsync<TTrace>(session, streamId);
            first.ShouldNotBeNull();
            second.ShouldBe(first);

            stream.AppendOne(new CommitTraceScanned("Hull"));
            await theClockMovesOn();
            third = await projectLatestForCommitAsync<TTrace>(session, streamId);

            await theClockMovesOn();
            await SaveChangesAsync(session);
        }

        third.ShouldNotBeNull();
        third.LastVersion.ShouldBe(4);
        third.Scans.ShouldBe(first.Scans + "Hull@4;");

        await shouldMatchTheCommitAsync(third, streamId);

        await using var query = OpenSession();
        var events = await fetchStreamAsync(EventsFor(query), streamId);
        events[2].Timestamp.ShouldBe(first.LastTimestamp);
        events[2].Id.ShouldBe(first.LastEventId);
    }

    /// <summary>
    /// With no pending events, or a stream fetched for writing with nothing appended, it answers what
    /// <c>FetchLatest</c> and <c>ProjectLatest</c> answer.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_without_pending_events_is_fetch_latest()
        => forEachIdentity(withoutPendingEventsItIsFetchLatest<ComplianceCommitTrace>,
            withoutPendingEventsItIsFetchLatest<StringComplianceCommitTrace>);

    private async Task withoutPendingEventsItIsFetchLatest<TTrace>() where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        TTrace? nothingPending;
        TTrace? projected;
        TTrace? nothingAppended;
        await using (var session = OpenSession())
        {
            nothingPending = await projectLatestForCommitAsync<TTrace>(session, streamId);
            projected = await ComplianceStreams.ProjectLatest<TTrace>(EventsFor(session), streamId, Cancellation);

            await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            nothingAppended = await projectLatestForCommitAsync<TTrace>(session, streamId);

            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var latest = await ComplianceStreams.FetchLatest<TTrace>(EventsFor(query), streamId, Cancellation);
        latest.ShouldNotBeNull();
        nothingPending.ShouldBe(latest);
        projected.ShouldBe(latest);
        nothingAppended.ShouldBe(latest);

        var state = await ComplianceStreams.FetchStreamState(EventsFor(query), streamId, Cancellation);
        state.ShouldNotBeNull().Version.ShouldBe(2);
    }

    /// <summary>
    /// An append with no expected version leaves the stream's version unknown until the commit, so the call is
    /// refused (naming <c>FetchForWriting()</c> as the way out) and the pending events are left untouched for the
    /// commit to stamp as it always does.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_refuses_a_stream_whose_version_is_not_known()
        => forEachIdentity(refusesAStreamWhoseVersionIsNotKnown<ComplianceCommitTrace>,
            refusesAStreamWhoseVersionIsNotKnown<StringComplianceCommitTrace>);

    private async Task refusesAStreamWhoseVersionIsNotKnown<TTrace>() where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        await using (var session = OpenSession())
        {
            stamp(session, "call");
            var action = ComplianceStreams.Append(EventsFor(session), streamId, new CommitTraceScanned("Leeds"));

            var refusal = await Should.ThrowAsync<InvalidOperationException>(
                () => projectLatestForCommitAsync<TTrace>(session, streamId));
            refusal.Message.ShouldContain("FetchForWriting()");

            var pending = action.Events.Single();
            pending.Version.ShouldBe(0);
            pending.Timestamp.ShouldBe(default);
            pending.UserName.ShouldBeNull();
            pending.CorrelationId.ShouldBeNull();

            // So the commit assigns everything itself, as it would have without the call
            stamp(session, "commit");
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        var stored = (await fetchStreamAsync(EventsFor(query), streamId)).Last();
        stored.Version.ShouldBe(3);
        stored.UserName.ShouldBe("user-commit");
        stored.CorrelationId.ShouldBe("correlation-commit");
    }

    // Another writer commits an event after the call, and the session then appends again with the expected version
    // that accounts for it. Without the pin the commit would go through, writing the call's events one version later
    // than the aggregate it returned says. Polecat's shape; Marten's GuardChange.AppendWithExpectedVersion.
    //
    // The other writer appends with an expected version too (marten#6507). Without one, a store whose append mode
    // numbers events in the database (Marten's Quick modes) hands its inline projection the event at version 0, so the
    // stored snapshot records "Goole@0" while the stream says 3. That is documented store behaviour, not what these facts
    // are about: they are about the pin and the second call.
    private async Task<TOperations> appendAfterAnotherWriterAsync<TTrace>(object streamId, bool callAgain)
        where TTrace : class
    {
        var session = OpenSession();
        ComplianceStreams.Append(EventsFor(session), streamId, 3, new CommitTraceScanned("Leeds"));
        await projectLatestForCommitAsync<TTrace>(session, streamId);

        await using (var other = OpenSession())
        {
            // The stream is at 2, so the other writer's event is 3
            ComplianceStreams.Append(EventsFor(other), streamId, 3, new CommitTraceScanned("Goole"));
            await SaveChangesAsync(other);
        }

        // Expecting the stream at 3 now: 5, less the two events this session has pending
        ComplianceStreams.Append(EventsFor(session), streamId, 5, new CommitTraceScanned("Hull"));

        if (callAgain) await projectLatestForCommitAsync<TTrace>(session, streamId);

        return session;
    }

    /// <summary>
    /// The commit refuses a stream whose expected version changed after the call, before anything is written. The
    /// exception type and its wording are each store's; the fact asserts that it names <c>ProjectLatestForCommit()</c>.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_refuses_a_commit_whose_expected_version_changed_after_the_call()
        => forEachIdentity(refusesACommitWhoseExpectedVersionChanged<ComplianceCommitTrace>,
            refusesACommitWhoseExpectedVersionChanged<StringComplianceCommitTrace>);

    private async Task refusesACommitWhoseExpectedVersionChanged<TTrace>() where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        var session = await appendAfterAnotherWriterAsync<TTrace>(streamId, callAgain: false);
        await using (session)
        {
            Exception? refusal = null;
            try
            {
                await SaveChangesAsync(session);
            }
            catch (Exception e)
            {
                refusal = e;
            }

            refusal.ShouldNotBeNull("The commit went through");
            refusal.ToString().ShouldContain("ProjectLatestForCommit()");
        }

        // Nothing of this session's was written: the two seeded events and the other writer's
        await using var query = OpenSession();
        (await ComplianceStreams.FetchStreamState(EventsFor(query), streamId, Cancellation))
            .ShouldNotBeNull().Version.ShouldBe(3);
    }

    /// <summary>Calling again after the expected version changed lets the commit through, at the new versions.</summary>
    [Fact]
    public Task project_latest_for_commit_called_again_after_the_expected_version_changed_lets_the_commit_through()
        => forEachIdentity(callingAgainAfterTheExpectedVersionChanged<ComplianceCommitTrace>,
            callingAgainAfterTheExpectedVersionChanged<StringComplianceCommitTrace>);

    private async Task callingAgainAfterTheExpectedVersionChanged<TTrace>()
        where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        TTrace? returned;
        var session = await appendAfterAnotherWriterAsync<TTrace>(streamId, callAgain: true);
        await using (session)
        {
            returned = await projectLatestForCommitAsync<TTrace>(session, streamId);
            await theClockMovesOn();
            await SaveChangesAsync(session);
        }

        returned.ShouldNotBeNull();
        returned.LastVersion.ShouldBe(5);
        returned.Scans.ShouldBe("Selby@2;Goole@3;Leeds@4;Hull@5;");

        await shouldMatchTheCommitAsync(returned, streamId);
    }

    /// <summary>
    /// Appending to the stream after the call, without changing its expected version, still commits: the later event
    /// is not covered by the call and is numbered after the ones it is. Marten's
    /// <c>appending_to_the_guarded_stream_after_the_call_still_commits</c> and Fisher's
    /// <c>appending_without_moving_the_expected_version_still_commits</c>, which agree.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_then_appending_without_moving_the_expected_version_still_commits()
        => forEachIdentity(appendingAfterTheCallStillCommits<ComplianceCommitTrace>,
            appendingAfterTheCallStillCommits<StringComplianceCommitTrace>);

    private async Task appendingAfterTheCallStillCommits<TTrace>() where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        TTrace? returned;
        await using (var session = OpenSession())
        {
            var stream = await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new CommitTraceScanned("Leeds"));

            returned = await projectLatestForCommitAsync<TTrace>(session, streamId);

            stream.AppendOne(new CommitTraceScanned("Hull"));
            await SaveChangesAsync(session);
        }

        returned.ShouldNotBeNull();
        returned.Scans.ShouldBe("Selby@2;Leeds@3;");

        await using var query = OpenSession();
        var stored = await ComplianceStreams.AggregateStream<TTrace>(EventsFor(query), streamId, Cancellation);
        stored.ShouldNotBeNull();
        stored.Scans.ShouldBe("Selby@2;Leeds@3;Hull@4;");
        stored.LastVersion.ShouldBe(4);
    }

    /// <summary>
    /// Ejecting the pending changes forgets the call: after another writer moves the stream, a fresh
    /// <c>FetchForWriting</c> in the same session commits at the new version, and the ejected event is never written.
    /// Marten's shape, which is the one that would catch a pin left behind; Polecat's and Fisher's re-append at the
    /// same expected version and could not.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_is_forgotten_when_the_pending_changes_are_ejected()
        => forEachIdentity(ejectingForgetsTheCall<ComplianceCommitTrace>,
            ejectingForgetsTheCall<StringComplianceCommitTrace>);

    private async Task ejectingForgetsTheCall<TTrace>() where TTrace : class, IComplianceCommitTrace
    {
        skipUnlessProjectLatestForCommit();
        var streamId = await aCommittedTraceAsync<TTrace>();

        await using (var session = OpenSession())
        {
            var stream = await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new CommitTraceScanned("Dropped"));
            await projectLatestForCommitAsync<TTrace>(session, streamId);

            theFixture.EjectAllPendingChanges(session);

            await using (var other = OpenSession())
            {
                ComplianceStreams.Append(EventsFor(other), streamId, new CommitTraceScanned("Goole"));
                await SaveChangesAsync(other);
            }

            stream = await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new CommitTraceScanned("Hull"));
            await SaveChangesAsync(session);
        }

        await using var query = OpenSession();
        (await ComplianceStreams.FetchStreamState(EventsFor(query), streamId, Cancellation))
            .ShouldNotBeNull().Version.ShouldBe(4);
        (await ComplianceStreams.AggregateStream<TTrace>(EventsFor(query), streamId, Cancellation))
            .ShouldNotBeNull().Scans.ShouldBe("Selby@2;Goole@3;Hull@4;");
    }
}

// jasperfx#1524: the one ProjectLatestForCommit fact only an async aggregate has
public abstract partial class AsyncFetchLatestComplianceBase<TFixture, TOperations, TQuerySession, TTab>
{
    /// <summary>
    /// The snapshot the daemon later builds from the committed events equals the aggregate the call returned. Marten's
    /// <c>async_snapshot_built_by_the_daemon_equals_the_returned_aggregate</c> and Fisher's
    /// <c>an_async_snapshot_built_by_the_daemon_equals_the_returned_aggregate</c>.
    /// </summary>
    [Fact]
    public Task project_latest_for_commit_equals_the_snapshot_the_daemon_builds()
        => Identity == StreamIdentity.AsString
            ? theSnapshotTheDaemonBuildsEqualsTheReturnedAggregate<StringComplianceCommitTrace>()
            : theSnapshotTheDaemonBuildsEqualsTheReturnedAggregate<ComplianceCommitTrace>();

    private async Task theSnapshotTheDaemonBuildsEqualsTheReturnedAggregate<TTrace>()
        where TTrace : class, IComplianceCommitTrace
    {
        SkipUnlessSupported();
        Assert.SkipUnless(theFixture.SupportsProjectLatestForCommit,
            "This event store does not implement ProjectLatestForCommit.");

        var streamId = ComplianceStreams.NewKey(Identity, "trace");
        await using (var seed = OpenSession())
        {
            ComplianceStreams.StartStream<TTrace>(EventsFor(seed), streamId,
                new object[] { new CommitTraceOpened("York"), new CommitTraceScanned("Selby") });
            await SaveChangesAsync(seed);
        }

        TTrace? returned;
        await using (var session = OpenSession())
        {
            SetCorrelationId(session, "correlation-async");
            var stream = await ComplianceStreams.FetchForWriting<TTrace>(EventsFor(session), streamId, Cancellation);
            stream.AppendOne(new CommitTraceScanned("Hub"));

            returned = await theFixture.ProjectLatestForCommitAsync<TTrace>(session, streamId, Cancellation);
            await Task.Delay(50, Cancellation);
            await SaveChangesAsync(session);
        }

        await catchUpAsync();

        returned.ShouldNotBeNull();
        await using var query = OpenSession();
        (await LoadDocumentAsync<TTrace>(query, streamId)).ShouldBe(returned);
    }
}
