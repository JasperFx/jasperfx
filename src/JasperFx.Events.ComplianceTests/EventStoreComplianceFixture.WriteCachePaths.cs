namespace JasperFx.Events.ComplianceTests;

// jasperfx#1530: which fetch paths a store serves from the aggregate write cache. Kept in their own file so the
// workstreams adding suites in parallel do not edit one member list. No hooks: every path is on the shared contract
// (IEventStoreOperations and IComplianceBatch), so each flag only says whether the store consults the cache there.
public abstract partial class EventStoreComplianceFixture<TOperations, TQuerySession>
{
    /// <summary>
    /// True in a store that caches a Live (never snapshotted) aggregate for writing when its type opts in, as
    /// Marten and Polecat do. Gates the <see cref="JasperFx.Events.Projections.ProjectionLifecycle.Live" /> rows of
    /// the fetch-path facts of <see cref="AggregateWriteCacheCompliance{TFixture,TOperations,TQuerySession}" />, and
    /// with <see cref="ExcludesArchivedEventsFromLiveFetchesForWriting" /> the archived-stream fact, which is Live only
    /// (jasperfx#1530). Default false.
    /// </summary>
    public virtual bool SupportsCachingLiveAggregatesForWriting => false;

    /// <summary>
    /// True in a store whose Live <c>FetchForWriting</c> leaves an archived stream's events out of the fold, so an
    /// archived stream fetched for writing has no aggregate, and a cached entry for it must not be served
    /// (polecat#1035), as in Marten and Polecat. Fisher keeps archived events in that fold, so serving its entry is
    /// the same answer and it leaves this off. Gates <c>an_archived_live_stream_is_not_served_from_the_cache</c>
    /// with <see cref="SupportsCachingLiveAggregatesForWriting" /> (jasperfx#1530). Default false.
    /// </summary>
    public virtual bool ExcludesArchivedEventsFromLiveFetchesForWriting => false;

    /// <summary>
    /// True in a store whose <c>FetchForWriting(id, expectedVersion)</c>, the overload Wolverine's aggregate handler
    /// workflow calls when a command carries a version, takes and writes back the cached aggregate like the plain
    /// fetch (marten#6086, polecat#1073). Gates the <see cref="AggregateWriteCachePath.ExpectedVersion" /> rows
    /// (jasperfx#1530). Default false.
    /// </summary>
    public virtual bool SupportsCachingExpectedVersionFetchesForWriting => false;

    /// <summary>
    /// True in a store whose <c>FetchForExclusiveWriting</c> takes and writes back the cached aggregate. Gates the
    /// <see cref="AggregateWriteCachePath.Exclusive" /> rows (jasperfx#1530). Default false.
    /// </summary>
    public virtual bool SupportsCachingExclusiveFetchesForWriting => false;

    /// <summary>
    /// True in a store whose batched <c>FetchForWriting</c>, <c>FetchForWriting(id, expectedVersion)</c> and
    /// <c>FetchForExclusiveWriting</c> (<see cref="IComplianceBatch" />) take and write back the cached aggregate, as
    /// Marten's do (marten#6086). Also needs <see cref="SupportsBatchedAggregateFetching" />. Gates the three batched
    /// <see cref="AggregateWriteCachePath" /> rows (jasperfx#1530). Default false.
    /// </summary>
    public virtual bool SupportsCachingBatchedFetchesForWriting => false;

    /// <summary>
    /// True in a store whose <c>FetchManyForWriting</c> takes and writes back each stream's cached aggregate. Gates
    /// the <see cref="AggregateWriteCachePath.FetchMany" /> rows and
    /// <c>fetch_many_for_writing_uses_each_streams_own_baseline</c> (jasperfx#1530). Default false.
    /// </summary>
    public virtual bool SupportsCachingFetchManyForWriting => false;

    /// <summary>
    /// True in a store that writes a cache entry only after a commit the fetching session owns
    /// (<see cref="JasperFx.Events.Fetching.AggregateWriteCacheSession" />): a fetch whose session never commits, and
    /// a commit that fails, write nothing to the cache (jasperfx#1050, jasperfx#1530). Default false.
    /// </summary>
    public virtual bool SupportsWriteCacheWriteBackOnCommit => false;

    /// <summary>
    /// True in a store whose fetch can run <see cref="RecordingAggregateWriteCache.BeforeNextTake" />, a commit by
    /// another session from inside the cache's <c>TryTake</c>, without deadlocking: the fetching session holds no
    /// lock and no open transaction there. Gates the facts that a commit between a fetch's two reads is not folded
    /// twice (fisher#486, jasperfx#1530). Default false.
    /// </summary>
    public virtual bool SupportsWriteCacheInterleaving => false;
}
