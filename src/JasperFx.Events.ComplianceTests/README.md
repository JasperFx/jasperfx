# JasperFx.Events.ComplianceTests

Shared behavioral compliance test suites for Critter Stack event stores — the same event sourcing
expectations asserted against [Marten](https://martendb.io) (PostgreSQL), Polecat (SQL Server), and
any future store built on `JasperFx.Events`.

This package ships **C# source, not a compiled assembly**. That is forced, not a preference:
`JasperFx.Events.SourceGenerator` emits aggregate dispatchers per consuming assembly and binds each
product's own session type, so the shared aggregates have to be compiled inside each consumer.
Compiling in the consumer also sidesteps package-version skew and `LangVersion`/`ImplicitUsings`
differences between the repos.

## Using it

Reference the package from a test project that already has xunit v3 and Shouldly, then supply three
things.

**1. Six global aliases naming your store's own types.** The shared suites declare aggregates and
projections at file scope, so they cannot reach the `<TOperations, TQuerySession>` pair the suite
classes are generic over. The source generator resolves these by type name, so aliases are enough:

```csharp
global using ComplianceQuerySession = Marten.IQuerySession;
global using ComplianceOperations = Marten.IDocumentOperations;
global using ComplianceEventProjection = Marten.Events.Projections.EventProjection;
global using ComplianceStringPartyProjectionBase =
    Marten.Events.Aggregation.SingleStreamProjection<
        JasperFx.Events.ComplianceTests.StringQuestParty, string>;
global using ComplianceMultiStreamProjectionBase =
    Marten.Events.Projections.MultiStreamProjection<
        JasperFx.Events.ComplianceTests.ComplianceDepartment, string>;
global using ComplianceWatchtowerProjectionBase =
    Marten.Events.Aggregation.SingleStreamProjection<
        JasperFx.Events.ComplianceTests.ComplianceWatchtower, System.Guid>;
```

`ComplianceQuerySession` binds the `EvolveAsync(IEvent, …)` convention on the self-aggregating
fixtures; the next two bind the EventProjection suites to your product's own projection base and
writable session. The last three are *closed* generics, because the single stream and multi stream
projection bases are generic over both the document and its identity — they bind the string-identity,
multi-stream and side-effect suites' custom projections to your product's
`SingleStreamProjection<TDoc, TId>` and `MultiStreamProjection<TDoc, TId>`.

**2. A concrete fixture** closing `EventStoreComplianceFixture<TOperations, TQuerySession>` over your
store's session pair. Everything portable in the suites runs through the shared JasperFx surfaces
(`IEventStoreOperations`, `IEventRegistry`, `IProjectionDaemon`); the fixture only has to supply what
no shared interface declares — store construction from a `ComplianceStoreConfig`, session
acquisition, `SaveChangesAsync`, document load-back, batched DCB queries, and teardown.

**3. Three partial classes**, for the suites whose shared type cannot be reached by an alias.

`FlatTableProjectionCompliance` is the first: every product's flat-table projection base takes
constructor arguments describing where the table lives, and those signatures genuinely differ, so no
single `base(...)` call satisfies all of them. Declaring the primary key column is per-product for
the same reason — that API hangs off each dialect's own `Table` type. The library owns the table
name, the projection name and every event mapping; a consumer supplies the rest:

```csharp
namespace JasperFx.Events.ComplianceTests;

public partial class ComplianceFlatTableProjection : FlatTableProjection
{
    public ComplianceFlatTableProjection() : base(TableName, SchemaNameSource.DocumentSchema)
    {
        Table.AddColumn<Guid>("id").AsPrimaryKey();   // your dialect's column API
        ConfigureMappings();                          // everything portable
    }
}
```

If your base takes a literal schema name rather than resolving the store's, pass
`ComplianceFlatTableProjection.SchemaName` — the suite configures its store with the same constant,
and the two have to agree or the projection writes into a table the suite is not reading.

`SubscriptionCompliance` is the second, for a subtler reason. Both products declare `ISubscription`
with an *identical* member — `Task<IChangeListener> ProcessEventsAsync(EventRange,
ISubscriptionController, IDocumentOperations, CancellationToken)` — but `IChangeListener` is a
per-product type, so the signature cannot be written once. The library owns the recording, the
waiting and the subscription name; a consumer supplies only the interface implementation:

```csharp
namespace JasperFx.Events.ComplianceTests;

public partial class ComplianceSubscription : ISubscription   // your product's ISubscription
{
    public Task<IChangeListener> ProcessEventsAsync(EventRange page, ISubscriptionController controller,
        IDocumentOperations operations, CancellationToken cancellationToken)
    {
        Record(page.Events);

        // The two guarantees SubscriptionCompliance pins beyond delivery: writes through the
        // supplied session, and the listener the store is supposed to call after the commit.
        foreach (var note in NotesFor(page)) operations.Store(note);

        return Task.FromResult<IChangeListener>(new Listener(this));
    }

    private sealed class Listener(ComplianceSubscription subscription) : IChangeListener
    {
        public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
            => subscription.RecordCommitAsync();

        public Task BeforeCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
            => Task.CompletedTask;
    }
}
```

Your registrar's `Subscribe` should pin the name to `ComplianceSubscription.SubscriptionName`;
progression is keyed on it and the products disagree on what an unnamed subscription defaults to.
It should also replay `subscription.IncludedEventTypes` onto whatever its own registration carries
filters on — every product wraps a bare `ISubscription` in its own `SubscriptionBase`, and it is the
wrapper the daemon reads filters from, so a list declared on the shared object reaches nothing on its
own. That one is gated (`SupportsSubscriptionEventFilters`, default false); the store-side note and
the listener are **not**, because a store that hands out a session it never commits, or drops the
listener it was handed, passes every delivery fact in the suite.

`RecordingMessageOutbox` — with its companion `RecordingMessageBatch` — is the third, and it is the
same shape as the second one more time. Every product declares its own `IMessageOutbox` and
`IMessageBatch`, and here even the *members* differ: Marten's `IMessageBatch : IMessageSink,
IChangeListener` takes `(IDocumentSession, IChangeSet, CancellationToken)` on both commit hooks,
while Polecat's and Fisher's take a bare `CancellationToken`. The library owns the recording, the
ordering, the commit probe and the shared `IMessageSink` half; a consumer supplies four one-line
members. Only `ProjectionSideEffectCompliance` needs these, so a store that has no message outbox
simply leaves `SupportsMessageOutbox` false and never writes them.

The library half also implements the shared `JasperFx.Events.Documents.IMessageOutbox` and
`IMessageBatch` (jasperfx#1045), explicitly so that it cannot collide with the members below. A store
whose options are typed to the shared interfaces deletes these two partials and writes nothing.

```csharp
namespace JasperFx.Events.ComplianceTests;

public partial class RecordingMessageOutbox : IMessageOutbox   // your product's IMessageOutbox
{
    public ValueTask<IMessageBatch> CreateBatch(DocumentSessionBase session) => new(NewBatch());
}

public partial class RecordingMessageBatch : IMessageBatch     // your product's IMessageBatch
{
    public Task BeforeCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        => RecordBeforeCommitAsync();

    public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
        => RecordAfterCommitAsync();
}
```

`BackfillCompliance` (jasperfx#1222) adds one partial method. Each store declares a projection
backfill with its own syntax, so a store with backfills implements `declareBackfill()` on the shared
`ComplianceBackfillProjection`, adding each `BackfillLineAdded.Amount` to
`ComplianceWatchtower.LineTotal`. The in-memory store's version:

```csharp
namespace JasperFx.Events.ComplianceTests;

public partial class ComplianceBackfillProjection
{
    partial void declareBackfill()
        => Backfill(BackfillName).On<BackfillLineAdded>((doc, e) => doc.LineTotal += e.Amount);
}
```

That store's fixture also sets `EventRegistry.HasJobHost` from `ComplianceStoreConfig.HasJobHost`,
and its registrar forwards `AddRewriteTransform` to the store's `EventRegistry` for
`EventRewriteCompliance` (jasperfx#1215).

Then enroll each suite with an empty subclass:

```csharp
public class dcb_tag_query_and_consistency_compliance
    : DcbTagQueryAndConsistencyCompliance<MyComplianceFixture, IDocumentOperations, IQuerySession>;
```

### Opt-in capability suites

Several suites cover capabilities that are opt-in rather than part of the baseline event contract,
and their seam members on `IComplianceStoreRegistrar` carry throwing defaults: a store that has not
implemented the capability does not enroll, never reaches the member, and keeps compiling.

`AggregateWriteCacheCompliance` (jasperfx#674) is the oldest of them. `IAggregateWriteCache` is a
*baseline-only* cache — the stream version and every event after the cached version are still read on
every fetch — so the suite's job is to prove that turning it on is unobservable except in latency,
including when the cached baseline is wrong. Note the shape of the load-bearing assertion: every
correctness fact about caching is vacuously true of a store that ignored the opt-in entirely, so the
suite supplies its own `RecordingAggregateWriteCache` and asserts a nonzero hit count. Same reasoning
as the gzipped serializer in `BinaryEventSerializationCompliance`.

#### The write cache on every fetch path (jasperfx#1530)

A second file of the same suite, `AggregateWriteCacheCompliance.FetchPaths.cs`, carries the facts Marten's and Polecat's
`caching_aggregates_on_every_fetch_for_writing_path` and `caching_live_aggregates_for_writing`, Marten's
`caching_async_aggregates_for_writing` and `aggregate_write_cache_session`, and Fisher's `aggregate_write_cache` and
`aggregate_write_cache_interleaving` hold between them. Nothing new is enrolled. The facts run over three tallies,
`WriteCacheInlineTally`, `WriteCacheAsyncTally` and `WriteCacheLiveTally` (one per lifecycle, all enrolled in the
cache), added to the suite's standard configuration; the live one is registered as a live aggregation where
`SupportsLiveAggregationRegistration` is true, which is why the suite now picks between two configuration delegates.
A fact poisons an entry (a `Ticks` of 100 or more, which nothing folded from the stream reaches) to tell a hit from a
refold, through two additions to `RecordingAggregateWriteCache`: `TryPeek` reads an entry's version without counting a
take, and `BeforeNextTake` runs a commit once, inside the next `TryTake`.

| Fact | Rows | Gated by |
|---|---|---|
| `each_hop_of_a_chain_starts_from_the_hop_before` | lifecycle x `AggregateWriteCachePath` | the path's flag; Live rows by `SupportsCachingLiveAggregatesForWriting` |
| `a_cache_hit_is_folded_onto_the_cached_aggregate` | lifecycle x path | the same |
| `a_cache_ahead_of_the_stream_is_not_used` | lifecycle x path | the same |
| `a_stale_entry_still_yields_the_correct_aggregate` | lifecycle x path | the same |
| `the_expected_version_is_checked_against_the_stream_not_the_cache` | lifecycle x the two expected-version paths | the same |
| `an_archived_live_stream_is_not_served_from_the_cache` | every path, Live only | the same, and `ExcludesArchivedEventsFromLiveFetchesForWriting` |
| `a_tombstoned_stream_is_not_served_from_the_cache` | lifecycle x plain, batched, fetch-many | the same, and `SupportsTombstoneStream` |
| `fetch_many_for_writing_uses_each_streams_own_baseline` | lifecycle | `SupportsCachingFetchManyForWriting` |
| `cached_aggregates_do_not_cross_tenants` | lifecycle, plain fetch, its own conjoined store | `SupportsConjoinedEventTenancy` |
| `a_fetch_that_never_commits_writes_nothing_to_the_cache`, `a_failed_commit_writes_nothing_back` | lifecycle | `SupportsWriteCacheWriteBackOnCommit` |
| `a_commit_between_the_reads_is_not_folded_twice` | lifecycle x cold or warm cache | `SupportsWriteCacheInterleaving` |

`AggregateWriteCachePath` is `Plain` (`FetchForWriting(id)`, ungated: the path the rest of the suite already pins),
`ExpectedVersion`, `Exclusive`, `Batched`, `BatchedWithExpectedVersion`, `BatchedExclusive` and `FetchMany`. The new
flags, all on the fixture in `EventStoreComplianceFixture.WriteCachePaths.cs` and all default **false**. None has a
hook: every path is already on `IEventStoreOperations` or `IComplianceBatch`, so a flag only says that the store
consults the cache there.

| Flag | Turns on |
|---|---|
| `SupportsCachingLiveAggregatesForWriting` | the Live rows |
| `ExcludesArchivedEventsFromLiveFetchesForWriting` | with the Live flag, the archived-stream fact. On where a Live fetch leaves an archived stream's events out (Marten, Polecat); Fisher keeps them, so serving its entry gives the same answer and it leaves this off |
| `SupportsCachingExpectedVersionFetchesForWriting` | `ExpectedVersion` rows |
| `SupportsCachingExclusiveFetchesForWriting` | `Exclusive` rows |
| `SupportsCachingBatchedFetchesForWriting` | the three batched rows; also needs `SupportsBatchedAggregateFetching` |
| `SupportsCachingFetchManyForWriting` | `FetchMany` rows and the fetch-many baseline fact |
| `SupportsWriteCacheWriteBackOnCommit` | the two facts that nothing is written without a commit the session owns |
| `SupportsWriteCacheInterleaving` | the commit-between-the-reads facts. Only for a store whose fetching session holds no lock and no open transaction when it calls `TryTake`, since the hook commits from another session there and waits for it |

What the facts leave out on purpose, because the stores differ and none is wrong: the version an entry is labelled
with (Marten labels an Inline entry with the committed version, Polecat and Fisher with the version fetched), how many
events a hit replays (a metric each store measures its own way, so the chain asserts the hit count and the state of
every hop instead), whether an archived stream's events are in a Live fold (Fisher keeps them), and Marten's up-front
stream lock under `FetchManyForWriting`. Folding the session's own events onto the instance the cache will get back is
`reading_back_after_an_append_does_not_double_count_the_next_fetch_for_writing`; enrolling the suite under
`UseIdentityMapForAggregatesAxis` runs it with the identity map for aggregates on, which is the shape of Marten's and
Polecat's `folding_this_sessions_own_events*` tests. JasperFx/marten#6467 is still open and has no fact.

Two facts in the suite's first file pin what an Inline commit leaves in the cache (3.43.2, marten#6515), ungated, over
`CachedLedger`, which gains `ShouldDelete(CachedLedgerClosed)`; `CachedLedgerAudited` has no `Apply` anywhere and is
registered with `AddEventType`. `an_append_the_inline_projection_ignores_keeps_the_cached_aggregate`: a commit whose
events the inline projection stores nothing for keeps the entry, so the next fetch is a hit with the same state.
Marten dropped it, because its write-back followed only what the projection stored, which cost an event-sourced
Wolverine actor its place in memory (wolverine#7072). `an_inline_projection_that_deletes_the_aggregate_is_not_served_from_the_cache`
is the other half: a store that kept the fetched instance whenever the projection stored nothing, deletes included,
would hand back an aggregate the database no longer has. The entry's version label is left out here too.

**The async fetch races stay with Marten and Polecat.** Their `async_fetch_edge_cases`,
`async_fetch_reads_in_a_safe_order` and `async_fetch_under_concurrent_writes` make the daemon write, advance or delete a
snapshot, or an append commit, between an Async fetch's snapshot read and its events read. A shared
"run this between the fetch's reads" hook cannot express how either store gets there. Marten sends both reads in one
batched round trip, so its `PauseTheFirstRead` session logger holds the first *statement* on an advisory lock while the
change commits, and relies on PostgreSQL's per-statement snapshot to make the change invisible to that read and visible
to the next. Polecat sends the reads separately and runs the change from its session's `BeforeExecuteAsync` test seam,
selected by SQL text. A hook taking a callback fits Polecat and not Marten, and one that held a statement would be
Marten's logger behind an interface. Fisher folds the stream in one read and has no such race. The cache's own
version of the race, a commit between the version read and the fold, is shared as
`a_commit_between_the_reads_is_not_folded_twice`, because it needs no hook: `BeforeNextTake` runs where the store takes
the cache.

The in-memory reference store has no aggregate write cache and does not enroll the suite, so these facts have only
compiled here. `InMemoryEventStoreTests/recording_aggregate_write_cache_tests.cs` covers `TryPeek` and `BeforeNextTake`.

`SingleTagProjectionCompliance` (jasperfx#1420) is opt-in through
`IComplianceStoreRegistrar.AddSingleTagProjection<TDoc, TTag, TId>(lifecycle)`. Each store's
`SingleTagProjection` derives from its own `MultiStreamProjection<TDoc, TId>`, so the suite cannot name it, and
registering it bare (the documents fold themselves) spares consumers another global alias. Implement it as
`Projections.Add(new SingleTagProjection<TDoc, TTag, TId>(), lifecycle)`, where `TId` is either the tag itself or the
value it wraps. `DcbStreamIdentityTagCompliance` (jasperfx#1419) needs no seam: `ComplianceStoreConfig.RegisterStreamIdentityTagType`
calls `AsStreamIdentity()` on what `RegisterTagType` returns, so a store on the shared `EventBoundary<T>` flips
`SupportsStreamIdentityTags` and is done.

Two later gates on `SingleTagProjectionCompliance` (jasperfx#1527), both default **false**:

- `SupportsSingleTagProjectionsInComposites` runs the composite facts: an `[AggregateByTag]` document, a single-tag
  projection, and the two together as members of one composite. The single-tag member needs one more composite
  builder member, `IComplianceCompositeBuilder.AddSingleTagProjection<TDoc, TTag, TId>(stageNumber)`, which carries a
  throwing default; implement it as `_composite.Add(new SingleTagProjection<TDoc, TTag, TId>(), stageNumber)`. These facts
  catch a composite that never reads the stored tags back for its tag-grouped members, which builds nothing for them.
- `SupportsSingleTagRebuildOfAsyncProjections` runs `RebuildSingleTagAsync` over an `Async` single-tag projection: with
  the daemon stopped it folds only up to the shard's committed position, so the daemon applies a later event once; with
  the shard running in this process it goes through that daemon. The facts call the fixture's
  `AgeStoppedShardsAsync(token)` after stopping the daemon. It does nothing by default; a store that counts a shard as
  live for a while after its last progression write (Polecat) ages its progression rows there.

A store with `SupportsIdentityLessTagDocuments` **off** now also has a fact that its store build refuses an
identity-less `[AggregateByTag]` document with a message naming the missing identity member.

`CompositeProjectionCompliance` (jasperfx#725) is opt-in through
`IComplianceStoreRegistrar.AddCompositeProjection`. It needs a seam because a composite cannot be
constructed by a suite at all: every product subclasses the shared
`CompositeProjection<TOperations,TQuerySession>` and keeps the constructor internal, since it needs the
store's options, so a composite only comes into being through that product's own
`Projections.CompositeProjectionFor(name, configure)` — whose `configure` parameter is typed to the
product's own subclass. The implementation is a forward plus a small adapter, because the *calls* are
identical across the products even where the types are not; all three expose
`Snapshot<T>(int stageNumber)` on their composite, and `IComplianceCompositeBuilder` declares its own
void-returning member only because Marten's returns a mapping expression while Polecat's and Fisher's
return void:

```csharp
public void AddCompositeProjection(string name, Action<IComplianceCompositeBuilder> configure)
    => _options.Projections.CompositeProjectionFor(name, c => configure(new Builder(c)));
```

Its load-bearing fact is the rebuild one, and the members are additive for that reason: a store that
replayed the stream over surviving rows instead of tearing the member down reads back exactly doubled,
which a last-write-wins aggregate would hide. Two of the three products already carry a *local* test
named for that class of bug — `Bug_439_composite_member_teardown` and `composite_member_teardown` —
which is what marks the behaviour as shared rather than product-owned.

The builder has one optional second member, `Add(ProjectionBase projection, int stageNumber)`
(jasperfx#917), for a fact that needs a custom projection in a stage rather than a snapshot — today
`StreamArchivingCompliance.creating_and_deleting_within_one_async_batch_hands_no_deletion_downstream`,
whose stage 2 records the synthetic `ProjectionDeleted<TDoc,TId>` events stage 1 hands downstream. It
carries a throwing default, and that fact is gated on `SupportsAddingProjectionsToComposites`
(default **false**). Implementing it is one cast and one forward — all three products expose
`Add(projection, stageNumber)` on their composite — then flip the gate:

```csharp
public void Add(ProjectionBase projection, int stageNumber)
    => _composite.Add((IProjectionSource<IDocumentOperations, IQuerySession>)projection, stageNumber);
```

`DcbHasTagLinqCompliance` (jasperfx#755) is opt-in through fixture seam members rather than the
registrar. It pins the `IEvent.HasTag<TTag>(value)` LINQ marker — a DCB tag predicate composing with
ordinary event predicates in one `Where()` over the raw-event query — which no shared surface can
reach twice over: `QueryAllRawEvents()` is deliberately off `IQueryEventStore`, and both products'
LINQ parsers recognize `HasTag` by the method's *declaring type*, so an expression written in shared
source would carry the wrong `MethodInfo` and never be recognized. Two seam members with throwing
defaults close the gap — `HasTagFilter<TTag>` builds the store's own marker predicate (one line:
`e => e.HasTag(value)`), and `QueryRawEventsAsync` executes exactly one predicate through one
`Where()` — gated on `SupportsHasTagLinqPredicates` (default **false** — implement the pair, flip
the flag). The suite ANDs predicates into a single tree itself, so the parser meets `HasTag` as an
`AndAlso` operand rather than a lone filter. This stays on the DCB-tag side of the general-LINQ
exclusion below: the suite pins tag predicate semantics (tag matching, AND composition, tenant
scoping, unregistered-tag throw), never a provider operator set. Marten's hstore-mode fact stayed
behind as one engine's storage layout.

`AggregateToManyCompliance` and `AggregateToLinqOperatorCompliance` (jasperfx#754) are opt-in
through fixture seam members rather than the registrar: the `AggregateToAsync` /
`AggregateToManyAsync` operators ride on each product's raw-event LINQ query
(`QueryAllRawEvents()`), which is deliberately not part of the shared `IQueryEventStore` contract,
so `AggregateEventsToAsync` / `AggregateEventsToManyAsync` carry throwing defaults and the suites
gate on `SupportsAggregateToLinqOperators` (default **false** — implement the pair, flip the flag).
The seam is one optional predicate over the shared `IEvent` applied in a single `Where()`, then the
product's own terminator — deliberately no ordering or paging, for the same reason `QueryTableAsync`
is predicate-free: this must not grow into pinning a query provider's operator set. Enrolling also
takes two more closed-generic aliases beside `ComplianceMultiStreamProjectionBase`
(`ComplianceBalanceProjectionBase`, `ComplianceMemberLoyaltyProjectionBase` — see
`Local/ComplianceAggregateToManyPlaceholders.cs` for the exact spelling), because the many-suite's
whole point is that the operator drives the *registered projection* — identity routing, a
session-reading custom grouper, `ShouldDelete` — rather than reimplementing the fold inline, and its
projections are registered `Async` with the daemon never started so every asserted aggregate can
only have come from the live fold.

`UpcastingCompliance` (jasperfx#752) is opt-in twice over, because it is the first suite written
*ahead of* any store implementing the behavior. The seam member —
`IComplianceStoreRegistrar.Upcast(UpcastTransformation)` — carries the usual throwing default, and
the suite is additionally gated on `SupportsUpcasting`, the one capability flag that defaults to
**false**: an enrolled store skips every fact (including configuration, so the throwing default is
never reached) until it routes its read paths through the shared
`JasperFx.Events.Upcasting.UpcastingRegistry` and implements `IUpcastPayload` over its own reader
and serializer, then flips the gate and works the facts to green — the same
declare-the-surface-then-implement ordering as `SupportsFlatTableProjections`. Most facts write
rows through a "legacy" store configuration that has never heard of the upcasts, then read them
back through the migrated configuration, because that is what a real schema migration looks like;
the one single-store fact pins the marten#4680 authority rule — a typed append of the *old* CLR
type, whose stored dotnet-type hint would otherwise swap the mapping back, must still read through
the upcaster.

`NaturalKeyCompliance` (jasperfx#764) is opt-in through `SupportsNaturalKeys` (default **false**), and
is the one opt-in suite that adds **no seam member at all** — worth stating, because the natural key
cluster looks like it should need one. It does not: the `[NaturalKey]` / `[NaturalKeySource]`
attributes and `NaturalKeyDefinition` already live in `JasperFx.Events.Aggregation`, discovery
already runs inside the shared `JasperFxAggregationProjectionBase` every product's aggregation
projection derives from, and the fetch triple (`FetchForWriting<T,TId>`,
`FetchForExclusiveWriting<T,TId>`, `FetchLatest<T,TId>`) is already on `IEventStoreOperations`.
Registration is the existing `Snapshot<T>(lifecycle)` — what all three products spell, whether the
user writes Marten's `Snapshot<T>(Inline)` or Polecat's `Add<SingleStreamProjection<T,TId>>(Inline)`
— plus `RegisterValueType<T>()` for the wrapper. Only the storage half varies, and that is behavior,
so one gate carries it.

Its load-bearing facts are the rebuild pair (marten#4788 / marten#4966 / polecat#259): the lookup is
maintained by the inline append path, which drives off newly-appended stream actions, so a daemon
rebuild replayed events without ever repopulating the table and every natural key fetch missed
afterwards. Those facts register the snapshot **Async** rather than Inline, and that is the whole
trick — under an async registration the inline path never runs, so a lookup row can only have come
from the daemon. The obvious alternative (append inline, rebuild, fetch) passes vacuously on any
store whose rebuild leaves the table untouched, the same failure mode `AggregateWriteCacheCompliance`
counts cache hits to avoid. The products' own versions delete the table with raw SQL and count rows;
the table name is per-product, so the async registration buys the same guarantee portably.

**Uniqueness of a key across streams was the one open product question, and it is settled**
(jasperfx#764): a natural key already mapped to a live stream is *refused* to a second claimant.
Fisher refused; Polecat's `MERGE` repointed the key at the newcomer, which leaves the original stream
in place but unreachable by the identifier it was created with, and reports nothing. Refusing is the
contract, `a_second_stream_cannot_claim_a_live_natural_key` pins it, and Polecat carries the
behavioral change (polecat#549). The exception is the shared
`JasperFx.Events.DuplicateNaturalKeyException`, lifted from Fisher's copy alongside the jasperfx#751
exception types with its message adopted verbatim.

That fact asserts two things, and **the second is the one that does the work**: the throw, *and* that
the original stream's mapping still resolves afterwards. An implementation could throw and still have
written the row — repoint, then fail the transaction, or write the mapping through a path the failure
does not roll back — so asserting only the exception would pass on a repointing store. The mapping is
read back by stream id rather than by nullness, for the same reason.

The cluster still contains more genuine disagreement than its matching test names suggest, and two
things stayed behind. The **miss on `FetchForWriting`** is three products and two contracts — Marten
returns a null aggregate at version 0, Polecat throws `InvalidOperationException`, Fisher throws
`UnknownNaturalKeyException` — so every "does not resolve" assertion in the suite is written against
`FetchLatest`, the one miss Marten and Polecat spell identically. **Rollback of the key row** is real
and shared but needs a poisoned unit of work, which no shared surface can produce on demand.

The **"live lifecycle" pair** (jasperfx#1562) shares a name across Marten and Polecat but not a
precondition — Marten registers `LiveStreamAggregation<T>()`, Polecat's same-named tests register
`Inline` with a comment saying the inline registration is what creates the lookup at all. So Marten's
pair, `live_fetch_for_writing_by_natural_key` and `live_fetch_latest_by_natural_key`, runs against a store
that registers the aggregate with `LiveAggregation<T>()` alone, behind its own flag,
`SupportsLiveNaturalKeys` (default false, and only read when `SupportsNaturalKeys` is true). The append,
exclusive, primitive-key and string-identity facts also assert the write handle's `CurrentVersion`, as
Marten's `fetching_by_natural_key` does, and the append fact fetches for writing again after the commit and
expects version 4.

One thing consumers should expect: the source generator emits an assembly-level
`NaturalKeyAggregateAttribute` for every type carrying a `[NaturalKey]` property, so a store may
auto-register these aggregates and their lookup infrastructure at startup merely because the suite
was compiled in — including `ComplianceNaturalKeyOrderByKey`, a string-identity aggregate, into
Guid-identity stores. Unlike the DCB suite's `CourseLoad`, which is discovered lazily and can sit
unregistered, this is eager. Watch for it at store construction rather than assuming the gate
defends against it.

`ProjectionSideEffectCompliance` (jasperfx#763) covers `RaiseSideEffects`, which is genuinely shared
— declared on `JasperFxAggregationProjectionBase`, drained by the shared single- and multi-stream
bases into `IProjectionBatch.PublishMessageAsync` and `EventSlice.BuildOperations` — while the half
underneath it is not. Building the append operations and handing out a message batch is each store's
own, and that half has shipped **stubbed empty** twice (fisher#61, polecat#420), dropping every
raised event with no error and no log. A projection whose side effects go nowhere passes every other
suite here, which is the whole argument for this one.

Its cost is the highest of any suite in the library, and each piece is forced. One more closed
generic alias beside `ComplianceStringPartyProjectionBase` (`ComplianceWatchtowerProjectionBase` —
see `Local/ComplianceSideEffectProjectionPlaceholder.cs` for the exact spelling), because the
suite's projection has to *override* `RaiseSideEffects` and so must derive from the product's own
`SingleStreamProjection<TDoc, TId>`. And **two more per-consumer partials**,
`RecordingMessageOutbox` and `RecordingMessageBatch`, for the same reason as `ComplianceSubscription`:
each product's `IMessageOutbox` and `IMessageBatch` have members that differ — Marten
declares `IMessageBatch : IMessageSink, IChangeListener`, so its hooks take
`(IDocumentSession, IChangeSet, CancellationToken)`, while Polecat's and Fisher's take a bare
`CancellationToken`. The library owns the recording, the ordering and the probe; a consumer writes
four one-line members. The `IMessageSink` half — `PublishAsync<T>(T, string)` — is shared and stays
in the library.

The load-bearing shape is the same as `AggregateWriteCacheCompliance`'s: the suite supplies the
outbox so it can assert a **nonzero publish count**. "The document came out right" and "nothing
threw" are both vacuously true of a store that discarded the side effects, and the rebuild fact is
where that matters most — "no messages were published during the rebuild" is trivially satisfied by
a store that published none at all, so the pre-rebuild count is required to be positive first.
Likewise the suppression fact asserts on the *stream*, not the aggregate: a rebuild that re-raised
would append the audit event again on every rebuild, and the projected document is idempotent under
that and looks identical either way.

Two seams, both gated, both default false. `SupportsMessageOutbox` gates the outbox facts, and it is
a gate rather than a plain non-enrollment because installing the outbox drives store *construction*
through `IComplianceStoreRegistrar.UseMessageOutbox` — so the suite keeps the outbox out of its
standard configuration and reconfigures only after the gate passes, and the raised-event facts run
either way. `SupportsCommitVisibilityProbe` gates the single fact that proves the commit *boundary*
rather than the hook order, because that fact deliberately reads a row an open transaction is
writing: a snapshot reader answers, a lock-based one blocks, and a probe that blocks until the
commit deadlocks against the hook holding the commit open. Hook order alone does not prove the
boundary — the two would fire in that order even if both ran before the commit.

### Version-checked deletes and expected-version assertions (jasperfx#1503)

`DeleteExpectedVersion` / `DeleteExpectedRevision` (marten#6285) and `AssertExpectedVersion` /
`AssertExpectedRevision` (marten#6379) are on each store's own session interface, not the shared document contract,
so their facts sit behind two fixture flags, both default **false**, and seven hooks with throwing defaults
(`DocumentStorageComplianceFixture.VersionChecks.cs`):

| Flag | Hooks | Who has it |
| --- | --- | --- |
| `SupportsVersionCheckedDeletes` | `DeleteExpectedVersion<T>(session, object id, Guid)`, `DeleteEntityExpectedVersion<T>(session, T, Guid)`, `DeleteExpectedRevision<T>(session, object id, long)`, `DeleteEntityExpectedRevision<T>(session, T, long)` | Marten, Polecat, Fisher |
| `SupportsExpectedVersionAssertions` | `AssertExpectedVersion<T>(session, object id, Guid)`, `AssertEntityExpectedVersion<T>(session, T, Guid)`, `AssertExpectedRevision<T>(session, object id, long)` | Marten, Polecat |

Each hook is one line: cast `session` to your own document operations interface (not your session class: the
tenancy facts pass the scope `ForTenant` returned) and forward to the `object` id overload or the entity overload.
The refusal of a type that does not carry the version is part of the contract, so let your own
`InvalidOperationException` through.

```csharp
public override bool SupportsVersionCheckedDeletes => true;

public override void DeleteExpectedVersion<T>(IDocumentWriteOperations session, object id, Guid version)
    => ((IDocumentOperations)session).DeleteExpectedVersion<T>(id, version);
```

The Guid facts are on `GuidOptimisticConcurrencyCompliance` and the revision facts on `NumericRevisionCompliance`, so
an existing enrollment gains them and no new suite needs enrolling. Together they pin the contract Jeremy set on
2026-12-22: the write happens only at the expected version, otherwise the whole unit of work fails with
`ConcurrencyException` and rolls back; a missing or already-deleted row is a concurrency failure; a revision matches
on equality only (neither 0 nor a later revision deletes a row at 1); a soft delete marks the row deleted without
changing its version, and only matches a row that is not deleted yet; the check reads only the session's tenant on a
conjoined table, through `ForTenant` where `SupportsTenantScopedWrites` is on; an assertion writes nothing; and a
version-checked delete or an assertion shares one save with a revisioned write. Facts that need soft deletes, conjoined
tenancy or Guid concurrency beside revisions also check those existing flags. The suites declare three more document
types for this (`ComplianceArchivedShipment`, `ComplianceTenantShipment`, `ComplianceArchivedLedgerEntry`), so a store
creating schema per suite gets those tables.

The same rule holds for events. A stale expected version on `FetchForWriting` is asserted as the shared
`ConcurrencyException`, of which `EventStreamUnexpectedMaxEventIdException` is a subtype, so a store passes whichever it
throws. jasperfx#1556 brought `StrongTypedIdentityCompliance.fetch_for_writing_by_the_strong_typed_id_itself_and_an_expected_version`
into line: it expected the derived type, which Marten does not throw there.

What stays in each store: the overloads by identity type (`string`, `int`, `long`, strong-typed ids), which the hooks
erase; the "new interface members have default bodies" facts; pending-changes and identity-map facts; session options
such as Marten's disabled concurrency checks; and SQL-shape facts (Polecat's full-text trigger).

## Capability gates

Where a store genuinely cannot support a behavior, override the `virtual bool Supports...` flags on
the fixture; the affected tests skip rather than fail. Gates are meant to be temporary and tracked —
a suite failing on your store is usually a product bug, not a test to soften.

## Variable exception types

A handful of facts assert that an operation *fails a particular way*. Where the failure category is
shared across every store but the exception type is not, the suite names a
`ComplianceExceptionKind` and the fixture resolves it:

```csharp
await ShouldFailWithAsync(ComplianceExceptionKind.ExistingStreamIdCollision,
    () => SaveChangesAsync(session));
```

`EventStoreComplianceFixture.ExceptionTypeFor(kind)` is **virtual, not abstract**, and defaults to
the matching exception lifted into `JasperFx.Events` (`UnknownEventTypeException`,
`NonExistentStreamException`, `ExistingStreamIdCollisionException`,
`EventDeserializationFailureException`, `StreamLockedException`,
`DefaultTenantUsageDisabledException`). A store that adopted those — Polecat and Fisher subclass
them — overrides nothing.

The seam exists because a store may legitimately own its exception hierarchy. Marten is the standing
example: its `all_exceptions_should_derive_from_MartenException` convention test requires every
Marten exception to derive from `MartenException`, and C# single inheritance forbids deriving from
both that base and the lifted type. So Marten keeps its own six in `Marten.Exceptions` and nominates
them from `MartenComplianceFixture`. That is a store design decision, not a compliance gap.

Two things this does **not** mean:

* It is not a weakening. An exception of the nominated type is still required — "something threw"
  does not pass, and neither does the wrong type.
* It does not extend to categories that are genuinely shared already. `JasperFx.ConcurrencyException`
  and `EventStreamUnexpectedMaxEventIdException` live in JasperFx, every store throws them directly,
  and `AlwaysEnforceConsistencyCompliance`, `FetchForWritingCompliance`,
  `AggregateWriteCacheCompliance` and `StringStreamIdentityCompliance` keep asserting those types
  outright. Do not route them through this seam.

Resist "tidying" a `ComplianceExceptionKind` assertion back to a hard type. Doing so quietly
re-imposes a shared hierarchy on a store that has declined it, and the failure lands on the store
rather than here.

## Local dev loop

Both current consumers accept a `ComplianceSourceDir` property that swaps the published suites for a
working copy, so a new wave can be validated against a real store before the JasperFx release:

```bash
dotnet test src/EventSourcingTests/EventSourcingTests.csproj -f net10.0 \
    -p:ComplianceSourceDir=/path/to/jasperfx/src/JasperFx.Events.ComplianceTests
```

## What is in scope

The library asserts behavior that every `JasperFx.Events` store owes its users, reached through the
shared interfaces (`IEventStoreOperations`, `IQueryEventStore`, `IEventRegistry`, `IEventStore`,
`IProjectionDaemon`). Covered today:

| Area | Suite |
|---|---|
| Self-aggregating `EvolveAsync` conventions | `SelfAggregatingEvolveCompliance` |
| Vector and hybrid search, and their filters | `DocumentSearchCompliance` |
| DCB tag queries and consistency, and where a violated boundary moved (`DcbConcurrencyException.ConflictingSequence` / `ConflictingTags` / `ConflictingEventType`, jasperfx#1316, gated by `SupportsDcbConflictDetails`) | `DcbTagQueryAndConsistencyCompliance` |
| The DCB append condition: precise conflicts, event-type conditions, no deadlocks under racing saves | `DcbAppendConditionCompliance` |
| `AssignTagWhere` | `AssignTagWhereCompliance` |
| DCB `HasTag` predicates in event LINQ queries | `DcbHasTagLinqCompliance` |
| Async daemon smoke + rebuild, and the shard heartbeat following `DaemonSettings.ShardHeartbeatInterval` (jasperfx#1478) | `AsyncDaemonCompliance` |
| Aggregate type auto-discovery | `AutoDiscoveredAggregateCompliance` |
| `EventProjection` registration and enrichment | `EventProjectionRegistrationCompliance`, `EventProjectionEnrichmentCompliance` |
| Rebuild concurrency cap resolution | `RebuildConcurrencyCapCompliance` |
| Session correlation / causation from `Activity` | `ActivityCorrelationCompliance` |
| String stream identity, single stream projections | `StringIdentitySingleStreamCompliance` |
| Write handles and stream concurrency | `FetchForWritingCompliance` |
| The failure categories by kind: non-existent stream, unknown event type, unreadable event, locked stream (jasperfx#1469) | `EventFailureCategoryCompliance` |
| The second-level `FetchForWriting` snapshot cache | `AggregateWriteCacheCompliance` |
| Stream reads, time travel, stream state | `StreamReadCompliance` |
| The `IEvent` envelope contract | `EventMetadataCompliance` |
| Live aggregation, including last-known | `LiveAggregationCompliance` |
| `FetchLatest` / `ProjectLatest` across lifecycles | `FetchLatestCompliance` |
| Archiving a stream and its consequences | `StreamArchivingCompliance` |
| Hard-deleting a stream with `TombstoneStream` (opt-in, `SupportsTombstoneStream`) | `StreamTombstoningCompliance` |
| A tombstoned stream's natural key can be claimed again, plain and conjoined (`SupportsNaturalKeys` + `SupportsTombstoneStream`) | `NaturalKeyCompliance` |
| Two tenants starting one stream id in a single save get two streams (opt-in, `SupportsSessionTenantSwitching`, `ForTenant` seam) | `ConjoinedEventTenancyCompliance` |
| An in-flight append below committed events is not stepped over by the daemon (opt-in, `SupportsHoldingAnAppendOpen`, `HoldAppendOpenAsync` seam) | `AsyncDaemonCompliance` |
| The event store explorer surface | `EventStoreExplorerCompliance` |
| Projection step-through over real rows (opt-in, for a store that has adopted `ProjectionStepThrough`) | `ProjectionStepThroughCompliance` |
| Flat-table event projections | `FlatTableProjectionCompliance` |
| String stream identity, read and write surface | `StringStreamIdentityCompliance` |
| Multi-stream projection grouping and fan-out | `MultiStreamProjectionCompliance` |
| Snapshot lifecycle equivalence (Inline / Async / Live) | `SnapshotLifecycleCompliance` |
| Strong-typed identifiers on aggregates | `StrongTypedIdentityCompliance` |
| Stream compacting into a `Compacted<T>` snapshot; refused while an async projection or subscription has not processed the events, except the compacted aggregate's own projection (jasperfx#1528, gated by `SupportsCompactionGuardForAsyncShards`) | `StreamCompactingCompliance` |
| Batch data masking of stored events | `EventDataMaskingCompliance` |
| Projection rebuild and catch-up semantics | `RebuildAndCatchUpCompliance` |
| The projection error path and dead letters | `DeadLetterCompliance` |
| The persisted projection start floor on `IEventDatabase` (jasperfx#809) | `ProjectionFloorCompliance` |
| The age of the oldest unprocessed event, `FetchFirstEventTimestampsAfterAsync` on `IEventDatabase` (jasperfx#1150) | `PendingEventAgeCompliance` |
| The projection-lag health check behind each store's `Add*AsyncDaemonHealthCheck`, the shared `ProjectionLagHealthCheck` (jasperfx#1359): unhealthy at `MaxEventLag` naming only the lagging shard, `MaxSameLagTime` timed from the first probe that saw the lag, one tracker per registration, gated by `SupportsProjectionLagHealthCheck` and fed by the fixture's `ProjectionLagHealthCheckRegistration`; and its two siblings (jasperfx#1532), the shared `ParkedIdentityHealthCheck` (gated by `SupportsParkedIdentityHealthCheck`) and `HighWaterMarkHealthCheck` (gated by `SupportsHighWaterMarkHealthCheck`), see [below](#the-parked-identities-and-high-water-health-checks-jasperfx1532) | `ProjectionLagHealthCheckCompliance` |
| The number of events in each sequence range, `CountEventsInRangesAsync` on `IEventDatabase` (jasperfx#1312): pending work and events processed counted in events, not sequence distance, gated by `SupportsEventRangeCounts` | `EventRangeCountCompliance` |
| One tag type's values, paged by value with their event counts and sequence span, `FetchTagValuesAsync` on `IEventDatabase` (jasperfx#1317): keyset paging, archived events never counted, tenant-scoped, gated by `SupportsTagValueListing` | `TagValueListingCompliance` |
| Events read back with every DCB tag they carry, `EventQuery.IncludeTags` and the `includeTags` overload of `QueryByTagsAsync` (jasperfx#1318): `Tags` is an empty list for an untagged event, never null, gated by `SupportsReadingEventTags` | `EventTagReadCompliance` |
| The aggregate types a store knows (`IEventStore.RegisteredAggregateTypes`) and its streams counted by aggregate type (`IEventDatabase.FetchAggregateStreamStatsAsync`, jasperfx#1282), gated by `SupportsAggregateStreamStats` | `AggregateStreamStatsCompliance` |
| Rebuilding one identity of a single-stream projection inside its running shard (jasperfx#1201), gated by `SupportsIdentityRebuild` | `IdentityRebuildCompliance` |
| Rebuilding a projection one identity at a time (jasperfx#1321): the stored plan and queue, newest identity first, the ceiling stored once, an interrupted rebuild resumed, started over or abandoned, its shard refusing to start meanwhile, failing identities parked, several projections over one stream, one plan per tenant under conjoined tenancy and a plan per tenant shard under partitioning, the page guards (a replaced plan, a finished ticket, another tenant's ticket), the queue cursor, no queue rows left after an abandon, string-keyed streams, gated by `SupportsRebuildByIdentity`, with the `CountRebuildQueueRowsAsync` data seam | `RebuildByIdentityCompliance` |
| Rebuilding a projection one identity at a time where an identity is a DCB tag value, `IdentityFromTag<TTag>()` (jasperfx#1570): the values queued newest first from the events that carry them, an event with several values, several tag types, one value in two tenants, resume, parking and the source by itself, gated by `SupportsRebuildByIdentityFromTags`. It needs `SupportsRebuildByIdentity` and no seam of its own; the plan, queue and page rules stay in `RebuildByIdentityCompliance` | `RebuildByIdentityFromTagCompliance` |
| Rebuilding a projection one identity at a time from its slice index, `UseSliceIndex(SliceIndexRetention.Full)` (jasperfx#1571), and what makes it go by sequence instead, gated by `SupportsRebuildByIdentityFromSliceIndex` | `RebuildByIdentityFromSliceIndexCompliance` |
| A new version of a projection takes the slice index of the version before it along (jasperfx#1571): its first rebuild goes by identity with the rows the old version recorded, an event without rows is grouped once, every tenant's rows, the rows of one event copied together and never beyond the ceiling, a repeated copy, and nothing copied under another grouping mark or from a version without an index, gated by `SupportsCarryingOverSliceIndexes`. A new version is a second store configuration over the same schema, so configuring one must not remove the index of a version it doesn't know | `SliceIndexCarryOverCompliance` |
| A slice index for each member of a composite (jasperfx#1571): written in the composite's batch, rewound, pruned and rebuilt with it, gated by `SupportsSliceIndexOnCompositeMembers` | `CompositeSliceIndexCompliance` |
| Rebuilding a composite by identity, one stage after the other (jasperfx#1573): the same documents as a running composite, resume, abandon, declarations that are missing or wrong, gated by `SupportsRebuildByIdentityOfComposites` | `CompositeRebuildByIdentityCompliance` |
| Rebuilding one document of a composite's member while the composite runs, with the documents of later stages made from it (jasperfx#1573), gated by `SupportsIdentityRebuildInComposites` | `CompositeIdentityRebuildCompliance` |
| One projection as several shards, each with a range of the streams (`AsyncOptions.ShardCount`, marten#6005): the shard names, every event applied by exactly one shard with 2, 4 and 16 of them over Guid and string streams, side effects once, progress for every shard, a paused shard that holds up no other, rebuilds, the start refused beside the progress of another shard count and cleared by a rebuild, parking and per-identity rebuilds in the shard that has the stream, gated by `SupportsShardCount`. It needs no seam of its own | `ShardCountCompliance` |
| Building a projection's tables a second time beside the live ones and switching to them (jasperfx#1572): every event applied once with its side effects once, before, during and after the switch and on the way back, for one shard, several shards, several tenants and a composite, a node that stops while the copy is built, no copy rows in the progress, an abandoned copy and dropped old tables that leave nothing behind, a switch refused while events are parked and at other positions than expected, and the record changed only from its own revision, gated by `SupportsProjectionSwitchovers`. The fixture turns the feature on when `ComplianceStoreConfig.ProjectionSwitchovers` is set | `ProjectionSwitchoverCompliance` |
| The storage under it (jasperfx#1572), without a daemon: the record with everything in it and changed only from its own revision, also by many at once, reports with the database's time, the copy's documents and progress apart from the live ones, a switch there and back at the same position, refused at any other with nothing changed, done once by several nodes, the comparison of document ids, and removal that can be repeated, gated by `SupportsProjectionSwitchovers` | `ProjectionCopyStorageCompliance` |
| Rebuilding one stream's single-stream projection document from a `Type` or a projection name, `IEventStore.RebuildSingleStreamAsync` (jasperfx#1322): inline and daemon-less async projections rebuilt here, an async shard this process runs rebuilt through the daemon, refusals for unknown types, multi-stream projections and wrong identity types, gated by `SupportsSingleStreamRebuild` | `SingleStreamRebuildCompliance` |
| Stream-identity DCB tags, `RegisterTagType<TTag>().AsStreamIdentity()` (jasperfx#1419): a boundary appends to the stream the tag value keys (Guid, or string on a string-identity store), a single-stream snapshot over it sees every event, several values refused unless one is primary, a stream-identity tag routes before a `ForAggregate` one and an undeclared tag routes as before, the DCB check guards the decision and a `FetchForWriting` holder's version check still fires, a string one on a Guid store refused at startup; gated by `SupportsStreamIdentityTags` | `DcbStreamIdentityTagCompliance` |
| Single-tag projections (jasperfx#1420): the store's `SingleTagProjection` keyed by the tag and by the value it wraps (registered through `IComplianceStoreRegistrar.AddSingleTagProjection`), `[AggregateByTag]` documents with and without an identity member through `Snapshot<T>()`, and `IEventStore.RebuildSingleTagAsync`; gated by `SupportsSingleTagProjections`, the identity-less facts by `SupportsIdentityLessTagDocuments` and the rebuild facts by `SupportsSingleTagRebuild`; jasperfx#1527 added composite members (`SupportsSingleTagProjectionsInComposites`) and rebuilds of an async projection (`SupportsSingleTagRebuildOfAsyncProjections`) | `SingleTagProjectionCompliance` |
| Conjoined (per-tenant) event tenancy | `ConjoinedEventTenancyCompliance` |
| The cross-stream event query (`QueryEventsAsync`) | `EventQueryCompliance` |
| The stream-state queryable (`QueryStreamStates`) | `StreamStateQueryCompliance` |
| The event-body queryable (`QueryEventData<T>`) | `EventDataQueryCompliance` |
| Subscriptions — delivery, rewind, filters, session writes, the change listener | `SubscriptionCompliance` |
| Composite projections — staging and member teardown | `CompositeProjectionCompliance` |
| `AggregateToAsync` over an event query | `AggregateToLinqOperatorCompliance` |
| `AggregateToManyAsync` through a registered projection | `AggregateToManyCompliance` |
| Event upcasting — old stored schemas read as the current types | `UpcastingCompliance` |
| Projection `RaiseSideEffects` — raised events and published messages | `ProjectionSideEffectCompliance` |
| A reachable `IProjectionCoordinator` over the documented registration, stopped twice and raced through overlapping stops and pauses (jasperfx#1482); with the host's options (jasperfx#1493), a mode that hosts nothing, a second `HotCold` node taking over, the daemon registered twice, an ancillary store's coordinator running its own projections, and a paused shard restarted by the coordinator, each behind its own flag | `ProjectionCoordinatorCompliance` |
| Extended progression tracking (jasperfx#1470): telemetry written in batches onto existing rows only, the running node from the daemon's tracker, a failure before the first commit recorded at the start position and cleared by that commit, a failed rebuild-mode run resumed from its committed progress; gated by `SupportsExtendedProgression`, with `CommitProjectionProgressAsync` the store's own progression write. jasperfx#1493 added the failure's lifecycle read back through `AllProjectionProgress` (whole, cleared by a start, kept by any other state), the parked-count round trip (with `SupportsParkedIdentities`), and the from-present subscription that fails before its first commit (with `SupportsSubscriptionStartFromPresent`) | `ExtendedProgressionCompliance` |
| Previewing and advancing the high water mark (`IEventStore.PreviewHighWaterAdvanceAsync` / `AdvanceHighWaterMarkToLatestAsync`, jasperfx#1031) over one store-global mark; gated by `SupportsHighWaterAdvance`, with the `DeleteStreamEventRowsAsync` and `WriteHighWaterMarkAsync` data seams | `HighWaterAdvanceCompliance` |
| Read-your-writes (marten#6004): `LastAppendedPosition` and `IEventStore.WaitForProjectionsAsync` reached, timed out, paused and rebuilding; gated by `SupportsReadYourWrites` | `ReadYourWritesCompliance` |
| A projection batch that fails transiently is built again through the store's daemon batch pipeline under every error policy, and pauses the shard as transient only once that pipeline gives up (jasperfx#1256, jasperfx#1482); gated by `SupportsTransientBatchRetry`, with `CreateTransientBatchBuildException` and `DaemonBatchRetryAttempts`. jasperfx#1493 added a permanent native database error from projection code, which pauses the shard as the event's apply failure, built once and never dead-lettered under `Pause` or `Skip`; gated by `SupportsPermanentDatabaseErrors`, with `CreatePermanentDatabaseException` | `TransientBatchBuildCompliance` |
| The daemon over a database per tenant (jasperfx#1482): each tenant's daemon projects into and records progress in its own database only, and a daemon with no tenant is refused when the default tenant is disabled; runs where `SupportsMultipleDatabases` | `MultiDatabaseDaemonCompliance` |
| The `Pause` and `Skip` error policies seen through the daemon (jasperfx#1482): an apply error and an unreadable event pause the shard naming the event and its category, and a skipped unreadable event is dead-lettered while the shard carries on | `DaemonErrorHandlingCompliance` |
| Natural keys — reaching a stream by its business identifier, and its uniqueness across streams | `NaturalKeyCompliance` |
| `AlwaysEnforceConsistency` — a version check with no events appended | `AlwaysEnforceConsistencyCompliance` |
| The stream-fetch query plans, standalone and batched | `StreamQueryPlanCompliance` |
| The `ProjectionScenario` test harness | `ProjectionScenarioCompliance` |

### Pinning a shared *harness* (jasperfx#769)

`ProjectionScenarioCompliance` is the odd one out, and worth reading before adding anything like it.
Everything else here pins shared *behaviour* implemented separately by each store.
`ProjectionScenario<TOperations, TQuerySession>` is shared *code* — it lives in
`JasperFx.Events/TestSupport`, and every product subclasses it over a five-member seam
(`DeleteExistingDataAsync`, `HasAnyAsyncProjections`, `BuildDaemonAsync`, `OpenSession`,
`LoadDocumentAsync`). One copy of the sequencing logic exists, so the failures worth catching are the
ones a store introduces *underneath* it: a store can subclass the harness perfectly, wire one of
those five wrongly, and leave every other suite in this library green. Every fact in the suite is
aimed at one of the five, and asserts observable store state rather than the harness's own
bookkeeping.

That is also why the fixture has two seam members rather than one.
`RunProjectionScenarioAsync` must **forward** to the store's own documented entry point — Marten's
and Polecat's `Advanced.EventProjectionScenario`, Fisher's `EventProjectionScenarioAsync` — never
re-implement it. All three spell that entry point as three lines (construct, configure,
`ExecuteAsync`), and a fixture that inlined those three lines would pass the whole suite while the
store's advertised entry point was missing or pointed at a different store. `CreateProjectionScenario`
exists only for the facts the run entry point structurally cannot reach: a scenario's steps are
consumed by its first run, so `a_scenario_cannot_be_executed_twice` needs a handle the entry point
constructs and throws away.

Two things it deliberately does not cover. The composite-projection form of the clean-slate fact
(marten#5169 — the wipe list came from `StorageTypes` rather than `PublishedTypes()`, so a composite
read side wiped nothing and every scenario after the first ran against the previous one's documents
while its events were gone) would force every store enrolling this suite to support composites, which
are opt-in through an unrelated seam; the portable half of that fact is asserted and the rest stays
with the product. Multi-tenanted scenarios are out for the same shape of reason: pairing this gate
with the conjoined-tenancy one would make the most valuable facts skip on a store that has one but
not the other.

### Tenancy past the read path (jasperfx#898)

`ConjoinedEventTenancyCompliance` began as twelve facts about reads — what a tenant can see and what
it must not — which is the half that is easy to think of. Five more were added because the shared
stream id, this suite's sharpest trick, had never been pointed at anything but a read.

**No fact anywhere in the library registered a projection and then wrote the same stream id in two
tenants**, so a store that projected into a single-tenanted document table — one row keyed on the
stream id alone — passed everything. What that store really does is let the second tenant's
projection *overwrite* the first tenant's snapshot: no error on append, no error on read, and both
tenants afterwards reading a document describing the other one's stream.
`inline_and_async_snapshots_of_a_shared_stream_id_stay_isolated_per_tenant` is the fact for it, and
it covers both lifecycles because they fail independently — the inline write happens inside a session
that already knows its tenant, while the async write happens on a daemon shard where the tenant has
to be read off the event, carried through slicing and applied to the document write. A store can have
the first and not the second, and the second is what a deployment relies on. The suite's standard
configuration now registers both snapshots, so every other fact in it exercises the inline path too.

`async_rebuild_across_many_tenants_produces_one_document_per_tenant_stream` is the daemon statement of
the same rule, and it is a separate fact because a rebuild is not the append path replayed: it tears
the read side down and repopulates it out of the transaction that wrote the events, so the tenant has
to be reconstructed per event, and the teardown carries its own hazard — a wipe scoped to the
projection but not to the tenant deletes every tenant's rows on the first shard to run. Two hundred
tenants share one stream id, which is what makes the count an assertion: a correct store ends with two
hundred documents carrying that id, a store keying on the id alone ends with one, whatever the tenant
count. The number is large on purpose — two tenants fit inside a single daemon batch, where a grouping
bug has nowhere to show itself — and every tenant is read back rather than a sample, because losing
*some* tenants to a batch boundary is the interesting failure and sampling is how it gets missed.

The archiving pair covers an intersection neither suite owned: `StreamArchivingCompliance` has no
tenant facts and this one had no archiving fact. Archiving is a bulk update over a stream's rows plus
a flag, which is exactly the shape whose `WHERE` clause loses its tenant scope — and the only tenant
who notices is the one who did not ask. The assertions reach past the flag to the events and to
**appendability**, because a store that flipped the flag everywhere and left the rows alone passes the
first two. The second arm runs the same claim under **string** stream identity, on its own store and
schema: every fact here was Guid-only before, and `(tenant_id, key)` is a different composite key from
`(tenant_id, id)` on every store.

`with_the_default_tenant_disabled_every_read_route_is_reachable_through_a_tenant_scope` is the first
and only assertion of `ComplianceExceptionKind.DefaultTenantUsageDisabled`, which had been declared
and never used — and declaring a failure category nothing asserts is how a store ends up throwing
something else, or nothing. **The reachability half is what matters, not the refusal.** A store can
refuse the default tenant loudly and correctly and still be broken, if a surface has no tenant-scoped
opener at all; that is jasperfx#885 exactly, where `IReadOnlyEventStore` was unreachable on a tenanted
store because the only thing producing one took no tenant and the refusal landed at open time, before
any scope could be applied. So the fact walks the routes first — a tenant session, the tenant-scoped
reader, `EventQuery.TenantId`, `QueryStreamStates(tenantId)` — and asserts the refusal last, so a
store that fails it has already proved the surface works. Gated on `SupportsDisablingDefaultTenant`
(default false), and the gate short-circuits configuration: the fact builds its own store, and on a
store that ignores `ComplianceStoreConfig.DisableDefaultTenantUsage` every assertion in it is vacuous.

`projection_side_effect_messages_carry_the_event_tenant` closes the last one.
`ProjectionSideEffectCompliance` publishes only under the default tenant, so the tenant argument on
`IMessageSink.PublishAsync<T>(T, string)` was never asserted — and the shared `RecordingMessageOutbox`
received it and threw it away, which is a fair picture of how easily it is lost. It is not cosmetic: a
published side effect is the one thing a projection emits that leaves the store's transactional
boundary, so the tenant on it decides which database the downstream handler writes to. A message
published under the wrong tenant, or under the default one, is delivered, handled and persisted
somewhere else, and nothing inside the event store reports a problem. Two tenants each mann a
watchtower and each message must carry its own id, because a store stamping every message with one
hard-coded tenant passes a single-tenant assertion. Gated on `SupportsMessageOutbox`, and behind its
own configuration delegate for the reason that suite gives — installing the outbox drives store
*construction* through a registrar member with a throwing default.

### The empty unit of work (jasperfx#762)

`AlwaysEnforceConsistencyCompliance` is a separate suite rather than more facts on
`FetchForWritingCompliance`, and the reason generalises. Every concurrency assertion in that suite
appends an event first, and appending is what makes the ordinary version check fire — so a store
that ignored `IEventStream<T>.AlwaysEnforceConsistency` completely passes all of it. The flag exists
for the case that suite structurally cannot reach: a decider that reads a stream, decides to emit
nothing, and still needs to know its read was not stale. A behaviour whose whole point is what
happens when *nothing* happens needs its own suite, because the natural setup for every neighbouring
fact destroys it.

`StreamQueryPlanCompliance` is opt-in through `SupportsStreamQueryPlans`, defaulting false, for a
shared-type reason: each store declares its own `IQueryPlan<T>` / `IBatchQueryPlan<T>` and its own
`QueryByPlan` route, so the plan types cannot be shared, only the results. Note the query plan suite's
`batched` axis: a plan implements two interfaces with two separate implementations — standalone it
owns the whole command, batched it contributes a fragment to someone else's — so every fact runs
twice, and the version cap, the one parameter that has to survive into the batched fragment's own
SQL, is where the two paths are most likely to drift.

`StreamTombstoningCompliance` is opt-in through `SupportsTombstoneStream` for the declare-then-implement
reason rather than a shared-type one: `TombstoneStream` *is* on `IEventStoreOperations` (jasperfx#1014),
but as a default member that throws, so a store that has not implemented the hard delete stays
source-compatible and skips the suite until it has.

The unarchive facts on `StreamArchivingCompliance` are gated on `SupportsUnarchiveStream` for the same
declare-then-implement reason. `UnArchiveStream(Guid)` / `UnArchiveStream(string)` used to be Polecat's
and Fisher's own, so the suite reached them through a fixture hook,
`EventStoreComplianceFixture.UnArchiveStream(session, streamIdentity)`. They are now on
`IEventStoreOperations` (JasperFx/marten#5476) — the members `ArchivedStreamException`'s message tells a
caller to use — as default members that throw `NotSupportedException`, because a new abstract member on
a shipped interface fails to load in every store compiled against the previous JasperFx (jasperfx#933).
The facts call them through `EventsFor(session)` like every other operation. The fixture hook is
`[Obsolete]` and no longer called: a store deletes its override, implements the two members on its
session's event operations, and flips `SupportsUnarchiveStream`. The facts pin that once the unarchive
is saved the stream is appendable again — plainly, at an expected version, and through
`FetchForWriting` — that its state, its events (stream read, raw event query) and its live aggregate
all come back at the version it had, that unarchiving a stream that is not archived or does not exist is
a no-op that creates nothing, that a re-opened stream can be archived again, and that only the stream
named is re-opened: not its neighbours, not a string-keyed sibling, and under conjoined tenancy not the
same id in another tenant. A store with more than one append path runs the suite again over an append-mode
axis fixture (see "Fixture axes" below). Unarchive and append in the *same* save is deliberately not pinned:
a store that checks for an archived stream before it writes the batch refuses that append.

### The DCB append condition, raced (marten#5887)

`DcbAppendConditionCompliance` is a separate suite from `DcbTagQueryAndConsistencyCompliance` for
the same reason `AlwaysEnforceConsistencyCompliance` is: the older suite proves a conflict is
*detected*, and every fact in it is satisfied by a store that reports too many. This one proves the
check is *precise*. A save fails if, and only if, an event its query matches was appended after the
read. Matching means the tag value, plus the event type where the condition names types. Every other
save commits.

marten#5887 is why the suite exists. It found two bugs in one store, and the existing suite passed
both. Marten's check bumped the version of every tag it read, so two boundaries reading one tag always
conflicted, even when neither appended anything the other read. And the check's row locks and the
producer bumps' row locks were taken in two separately sorted passes, so two decisions that each read
the tag the other appended under deadlocked on every race. Most facts here are lifted from Marten's
regression tests for that issue. The rest adapt published DCB implementations' suites: Happenstance,
AxonFramework's `StorageEngineTestSuite`, wwwision/dcb-eventstore and the dcb.events examples. Each
fact names its source.

**The deadlock was invisible, and that is the trap to avoid in any racing fact.** The store's default
write retry treated the deadlock as transient and committed the victim about a second later. Every
test stayed green, and the only trace was 132 deadlocks in the Postgres log. So the suite sets
`ComplianceStoreConfig.DisableWriteRetries`, and **a fixture must honour it**: Marten's
`ConfigureWritePolly(_ => { })`, Polecat's and Fisher's `ConfigurePolly(_ => { })`. Ignoring it
fails nothing. It makes the deadlock facts pass on a store that deadlocks. The racing facts also
collect every racer's exception and accept nothing but a `DcbConcurrencyException`. A fact that only
counted commits would read a deadlock victim as an ordinary loser.

**Conditions that name event types are honoured, ungated.** The DCB specification defines the append
condition by what the query matches, so `AndEventsOfType` narrows the conflict as well as the read.
A store whose check looks only at tag values is conservative rather than unsafe. It never misses a
conflict, it reports false ones. It still fails `an_event_of_a_type_the_condition_does_not_name_does_not_conflict`
and its siblings, because those false conflicts are exactly what #5887's reporter hit in production:
reminders on a loan failing every return decision. Marten 9.x checks tag values by default
(`DcbConflictScope.TagValue`), but it consumes JasperFx 2.x and never sees this suite. From 10.0
Marten's default is `TagValueAndEventType`. A store that still offers the tag-value check as a setting runs the
suite again over the `DcbConflictScopeAxis` (see "The TagValue conflict scope" below), where those facts skip and
their conservative counterparts run.

The in-flight fact (`an_event_in_flight_below_what_the_decision_read_still_conflicts`) reuses the
`HoldAppendOpenAsync` seam from `AsyncDaemonCompliance`, handing it an `IEvent` that already carries
its tags. It is gated on `SupportsHoldingAnAppendOpen`. A store that serializes its writers cannot
have an append in flight, so for Fisher the skip is the true answer. The fact also has to allow for
reads that take shared locks. Under SQL Server's default READ COMMITTED, Polecat's tag read *waits*
for the held append to commit and then sees it, so the hazard never arises. The first draft asserted
that the read saw only the committed event, and it hung the test against its own hold. The fact now
runs the read concurrently, releases the hold, and asserts what every store owes: the decision never
commits having missed the in-flight event. Either its read saw it, or its save fails.

Left with the products, because they are storage rather than behaviour:

* the version rows a check does or does not move;
* alternative tag storage layouts themselves, such as Marten's HStore mode. The *behaviour* under each layout is
  shared: the DCB suites run again over a tag-storage axis fixture (see "Fixture axes" below);
* any setting a store offers for rolling a cluster onto type-scoped checks, such as Marten's
  `TagValueRecordingEventTypes` step and the conflict it misses when the step is skipped.

### Identity-less boundary aggregates (jasperfx#718)

`DcbTagQueryAndConsistencyCompliance` carries one aggregate — `CourseLoad` — with no `Id` and no
`[AggregateIdentity]`, marked `[BoundaryAggregate]`. It is there because every other DCB aggregate in
the suite happens to have an identity, so a store could require one for a *boundary* aggregate and
still pass the whole suite. Both SQL stores did: Fisher threw from its own identity resolution
(fisher#135), Polecat from `DocumentMapping`'s constructor (polecat#521), despite the marker being
the documented cross-stack answer.

Its two facts fold **with matching events present**, and that is load-bearing rather than incidental.
`FetchForWritingByTags` only resolves the aggregator when the query finds events, so a boundary over
an empty result — the ordinary "this must not exist yet" assertion — succeeds on a store that cannot
fold the type at all.

The type is declared in the shared source rather than as a per-consumer partial, which works because
the package ships as source: the attribute lands on the aggregate in the consumer's own compilation,
which is both the compilation the generator emits `[GeneratedEvolver]` into and the assembly the
runtime scans as `typeof(TDoc).Assembly`. It is deliberately never registered — no snapshot, no live
aggregation — since a DCB aggregate is discovered lazily on first use, and registering it eagerly
would move the failure to store construction, where it would take every other fact in the suite down
with it.

### A reachable `IProjectionCoordinator` (jasperfx#732)

`ProjectionCoordinatorCompliance` is the one suite that builds a real application host, because what
it pins cannot be observed any other way: every other daemon suite drives a daemon the fixture
constructed by hand, which says nothing about whether the store's *documented DI registration*
produces a coordinator application code can reach. Fisher shipped exactly that gap (fisher#138) —
`AddAsyncDaemon` registered only an `IHostedService` over an internal class implementing nothing
else, so `GetRequiredService<IProjectionCoordinator>()` threw and the
`GetServices<IHostedService>().OfType<IProjectionCoordinator>()` fallback found nothing — and passed
all 37 suites the whole time. Third instance of the jasperfx#700 / jasperfx#718 pattern, which is
why it is a suite rather than a third fix.

The seam is one fixture member plus the small `IComplianceCoordinatorHost<TOperations>` wrapper:
build and **start** a host that registers the store the documented way — the product's `AddXxx(...)`
plus its documented async daemon registration — replaying the suite's `ComplianceStoreConfig` onto
the hosted store, over the same database as the fixture's own store. `Services` and `OpenSession()`
reach the hosted store; `DisposeAsync` stops the host.

The member carries a throwing default so a consumer keeps compiling across the bump, but there is
deliberately **no `Supports` flag and no skip** for the core facts: a store that enrolls the suite
without implementing the seam fails every fact rather than skipping, because a skippable
registration check recreates the silent gap the suite exists to close. Two of the facts carry the
weight. The same-instance fact is a correctness matter, not tidiness — two registrations of one
coordinator are two daemons over one database, which for a single-writer store is two writers
contending for one lock. And the pause/resume fact is the one that would have caught fisher#138's
real bug: its `StartAsync` only started daemons for databases not already running, so a naive
`ResumeAsync` restarted nothing — the suite's first append-and-wait round before the pause proves
the daemon was genuinely running, so a post-resume timeout indicts resume rather than startup.

The one gated fact is the ancillary store's marker-typed `IProjectionCoordinator<T>`, behind
`SupportsAncillaryCoordinators` (default false), because not every store has ancillary registration
at all. A store that flips it also implements `AncillaryCoordinatorFrom` — a fixture member because
ancillary marker types cannot be shared: every product constrains them to its own store interface,
so only the fixture can name one. The default host registers only the primary store, and that is
load-bearing: the hosted-service walk asserts **exactly one** coordinator, so the ancillary store
only joins the host the ancillary fact asks for (`includeAncillaryStore: true`).

#### The host's options (jasperfx#1493)

`StartCoordinatorHostAsync(ComplianceStoreConfig, ComplianceCoordinatorHostOptions)` is the second
form of the seam. Its default hands the original shape (Solo, registered once, the ancillary store
when asked) to the two-argument form, so a store that implements only that one keeps every fact it
had and throws for anything else. A store that overrides the options form can route the
two-argument form through it, as Marten does. Each option is set only by facts gated on its own
flag, every one defaulting to false:

| Option | Flag | Facts |
|---|---|---|
| `Mode = Disabled` or `ExternallyManaged` | `SupportsCoordinatorHostDaemonModes` | the mode registers no coordinator, and nothing on the host projects |
| `Mode = HotCold` (with `FastCoordinatorLoop`) | `SupportsHotColdCoordinatorHosts` | a second node runs nothing until the first stops, then takes the shard over |
| `RegisterDaemonTwice` | `SupportsRepeatedDaemonRegistration` | the host has the same hosted services as one registered once, and one coordinator per store |
| `IncludeAncillaryStore` plus `IComplianceCoordinatorHost.OpenAncillarySession()` | `SupportsAncillaryCoordinatorSessions` | the ancillary coordinator runs the ancillary store's projections, and writes nothing into the primary store |
| `FastCoordinatorLoop` plus `IComplianceCoordinatorHost.EventStore` | `SupportsCoordinatorPausedShardRestart` | a shard paused on an apply error is restarted by the coordinator once the cause has gone |
| `LoggerProvider` plus `IComplianceCoordinatorHost.EventStore` (also needs `SupportsParkedIdentities`; the second fact also needs `SupportsCoordinatorHostDaemonModes`) | `SupportsCoordinatorHostLogging` | the hosted daemon logs a parked identity through the host's logging, and so does a daemon built with `IEventStore.BuildProjectionDaemonAsync(DatabaseId)` on an `ExternallyManaged` host, the way Wolverine builds one, along with the `ParkedLimitReachedException` that pauses its shard past the cap |

`FastCoordinatorLoop` asks the fixture to apply `ComplianceDaemonTimings.ApplyCoordinatorTimings`
(a 100 ms leadership poll, a 250 ms health check, a 100 ms agent pause) on top of the usual timings.
It is off for every other fact, because a fast restart changes what a fact that watches a paused
shard sees. With `SupportsAncillaryCoordinatorSessions`, the fixture replays the suite's
configuration onto the ancillary store too.

`LoggerProvider` is a `ComplianceLogCapture`, a thread-safe `ILoggerProvider` that keeps every entry.
The fixture adds it to the host's logging the way an application adds its own provider
(`builder.ConfigureLogging(x => x.AddProvider(options.LoggerProvider))`) and leaves the host's other
providers and filters alone. The facts read only the lines JasperFx's shared daemon code writes: the
warning for each parked identity, which carries `ParkedIdentityText.Format(id)` and the apply failure,
and the `ParkedLimitReachedException`. Each store's own lines, categories and levels are not read.

### Subscriptions beyond delivery (jasperfx#768)

`SubscriptionCompliance` started as six facts about delivery — the right events, in sequence order,
from every stream, once each — which is the easy half. What a subscription is *for* went unpinned,
and two of the gaps were the kind that pass in silence.

**Writes through the supplied session are committed with the batch.** The session is handed over
precisely so a subscription's writes land in the batch's transaction alongside the progression row;
that is what makes them exactly-once against the store's own database and what makes a subscription
a peer of a projection rather than a webhook. A store that hands out a session it never commits
satisfies all six delivery facts. **And the change listener returned by `ProcessEventsAsync` is
called, after the commit.** A store that drops the return value passes all six as well. Neither is
gated, for the reason `ProjectionCoordinatorCompliance` gives: a skippable check recreates the
silence the fact exists to break. Both cost a consumer two lines in its `ComplianceSubscription`
partial, shown above.

The listener fact carries a probe rather than just a counter, because "it ran" and "it ran after the
commit" are different claims and only the second is the contract — a listener called from inside the
batch delegate fires again on every retry of a transaction that had already committed, which is the
bug Fisher's local copy of this test records. The probe reads over a separate session and is safe,
unlike the outbox's before-commit probe in `ProjectionSideEffectCompliance`, because the batch's
transaction is already closed by the time it runs. It also does not wait on non-stale data and then
assert: the progression row is written inside the batch's transaction, so non-stale is true strictly
*before* a post-commit listener runs, and waiting on it is a race that fails perhaps one full-suite
run in several. The listener is its own signal.

**A timeout inside the subscription pauses the shard (jasperfx#1549).** `HttpClient` reports its own
timeout as a `TaskCanceledException`, and the shared execution used to discard every
`OperationCanceledException` as if the daemon had stopped the shard. The page was dropped, the shard
stayed "running", and the next page failed the position check (marten#6056).
`a_timeout_inside_the_subscription_pauses_the_shard_as_a_transient_failure` fails a page through
`ComplianceSubscription.FailsWith` and expects a paused shard whose `ShardFailure` is transient and not
`ProgressionOutOfOrder`. It is not gated. The fix is in the shared `SubscriptionExecutionBase`, so the
fact fails only for a store whose own subscription runner catches the exception or wraps it into
something that no longer reads as transient. On a tenant-partitioned store the shard runs once per
tenant (`ComplianceSubscription:All:<tenant>`), so the fact waits through `ComplianceShardNames.RunsAs`,
which matches the registered shard or any tenant's partition of it (jasperfx#1553). A fact of your own
that waits on a registered shard can use the same helper.

Rewind is pinned in both forms — from scratch, and to a sequence floor — and the second is also how
the suite reaches a **start position floor** at all. A configuration-time floor
(`SubscribeFromSequence(n)` and its siblings) cannot be asserted portably: the floor is a literal in
a static configuration delegate while the sequences under test are assigned at run time, so a suite
could only guess a constant and would end up asserting either "everything arrived" or nothing.
`RewindSubscriptionAsync` takes the same floor, is on the shared `IProjectionDaemon`, and lets the
floor be chosen *after* the events exist — which is what turns the exclusion into a claim.

Only the event-type filter fact is gated (`SupportsSubscriptionEventFilters`, default false), and
for a reason worth stating so it does not read as timidity: the allow list has to survive a hop no
shared code can make. Every product wraps a bare `ISubscription` in its own `SubscriptionBase`, the
daemon reads filters from the *wrapper*, and Marten's `SubscriptionWrapper` copies none across — so
a registrar has to replay `ComplianceSubscription.IncludedEventTypes` onto its own registration
call, and until it does, the filter reaches nothing and the fact would fail for a wiring reason
rather than a behavioral one.

### The document contract (jasperfx#647)

A second, independent family covers the small *document* slice that `JasperFx.Events` now abstracts
alongside the event store — `JasperFx.Events.Documents`:

| Area | Suite |
|---|---|
| Session opening and the transaction boundary | `DocumentSessionCompliance` |
| `Store` and `LoadAsync` — `Guid`, `string` and strong-typed identities | `DocumentLoadAndStoreCompliance` |
| `Delete`, its identity overloads, and `DeleteWhere` | `DocumentDeleteCompliance` |
| Soft deletes — exclusion, the four operators, undelete, hard delete, refusal on a hard-deleting type | `SoftDeleteCompliance` |
| `ITracked` stamping, the created / last-modified timestamps and the filters on them, metadata mapped onto members, session headers | `DocumentMetadataCompliance` |
| `Query<T>()`, its minimum translatable operator set, and the async terminators | `DocumentQueryCompliance` |
| LINQ that Marten, Polecat and Fisher kept in step by hand (jasperfx#1473): where-clause operators, strings, dates, ordering and paging, projections, `Distinct`/`SelectMany`, aggregates and single-value terminators, child collections, `GroupBy` and joins. See "The shared LINQ suites" below | `LinqWhereCompliance`, `LinqStringCompliance`, `LinqDateCompliance`, `LinqOrderingAndPagingCompliance`, `LinqSelectCompliance`, `LinqAggregateCompliance`, `LinqChildCollectionCompliance`, `LinqGroupByCompliance`, `LinqJoinCompliance` |
| The route from a session to its event store | `DocumentSessionEventsCompliance` |
| The stream actions a session has queued but not committed | `PendingStreamActionsCompliance` |
| Post-commit session listeners and the change set they receive | `DocumentCommitListenerCompliance` |
| What an explicit numeric revision means on the update path | `NumericRevisionCompliance` |
| Conjoined (per-tenant) document tenancy | `DocumentConjoinedTenancyCompliance` |
| `IDocumentStoreDiagnostics` and its write-side sibling — the console surface | `DocumentStoreDiagnosticsCompliance` |
| Per-index scans, writes and size over the statistics window, `IDocumentStoreDiagnostics.DescribeIndexUsageAsync` (jasperfx#1319), gated by `SupportsDocumentIndexUsage` | `DocumentIndexUsageCompliance` |

Enrollment is deliberately much cheaper than the event side. `DocumentStorageComplianceFixture` has
**three** abstract members — build a store, hand back an `IDocumentSessionFactory`, wipe the data —
and is **not generic** over the store's session pair, because everything the document suites do runs
through the shared contracts. That asymmetry is the result being demonstrated, not an inconsistency:
if a document suite ever needs a fixture member that reaches past the interfaces, the contract has a
hole and the contract is what should change.

```csharp
public class my_document_fixture : DocumentStorageComplianceFixture
{
    protected override Task BuildStoreAsync(DocumentComplianceConfig config) { /* ... */ }
    public override IDocumentSessionFactory Sessions => _store;
    public override Task CleanDocumentDataAsync() { /* ... */ }
}

public class document_query_compliance : DocumentQueryCompliance<my_document_fixture>;
```

`DocumentSessionEventsCompliance` and `PendingStreamActionsCompliance` are opt-in: alone among the
document suites they need the store to be an *event* store as well, so a document-only implementer
simply does not enroll them. Both members they cover —
`IDocumentReadOperations.Events` / `IDocumentSessionOperations.Events` (jasperfx#669) and
`IDocumentSessionOperations.PendingStreams` (jasperfx#673) — ship with throwing defaults, and both
are reachable by a near-miss that the compiler does not catch: C# interface implementation is not
return-type covariant, so a session already declaring a member of the same name with the product's
own type binds to the default instead of implementing the contract. Only a test calling through a
contract-typed session notices.

`DocumentStoreDiagnosticsCompliance` (jasperfx#870) holds `IDocumentStoreDiagnostics` and
`IDocumentStoreDiagnosticsWriter` — the by-type-name, raw-JSON surface a monitoring console browses and
edits through — to the semantics #870 defined after finding the three stores disagreeing: soft-deleted
rows excluded unless asked for, results filtered to the requested type in a hierarchy, no tenant meaning
the default tenant (never "all tenants", never a tenant named `""`), text ids converted to the stored
identity type, metadata on every row, a `Subject` equal to the store's `IDocumentStoreUsageSource`, and a
stale expected version refused with the current document. Setup writes through the session contract and
assertions read through the diagnostics one, because what is under test is whether a console sees what
the application wrote.

It needs a new seam, and that is not a hole in the session contract: the diagnostics surface is a
separate contract with nothing on `Sessions` to reach it through. Override `DocumentDiagnostics` (and
`DocumentDiagnosticsWriter` for the write facts) and flip `SupportsDocumentDiagnostics` /
`SupportsDocumentDiagnosticWrites`. Replay the two new config members —
`config.SoftDeletedDocuments` (`Schema.For<T>().SoftDeleted()`) and `config.SubClasses`
(`Schema.For<TRoot>().AddSubClass<TSub>()`) — and flip `SupportsSoftDeletedDocuments` /
`SupportsDocumentHierarchies`. The tenancy facts reuse `SupportsConjoinedDocuments`.

`SupportsDocumentDiagnosticCriteria` is a fork rather than a skip. Left `false`, the suite asserts that a
`Where` or `OrderBy` is **refused** with `DocumentCriteriaNotSupportedException` — silently returning the
unfiltered page is the one wrong answer. Flip it once the store applies Dynamic LINQ criteria
(jasperfx#869) and the filtering facts run instead.

`SupportsDocumentDiagnosticAllTenants` (jasperfx#928) forks the same way. `DocumentQueryOptions.AllTenants`
is the explicit "every tenant" read, since a blank tenant means the default tenant. Left `false` on a store
with `SupportsConjoinedDocuments`, the suite asserts an all-tenants read is **refused** with
`DocumentCriteriaNotSupportedException` (`Criterion == "AllTenants"`) rather than narrowed to the default
tenant. Flip it once the store reads every tenant; the facts then pin one row per tenant for a shared id,
each with its `TenantId`, and paging that never repeats a row across tenants. Combining `AllTenants` with
a named `TenantId` throws `ArgumentException` whatever the flag says: call
`DocumentQueryOptions.AssertValidTenantScope()` before reading.

Two JasperFx 2.95 gates, both plain skips because the members they cover are new.
`RefusesUncapturedMetadataFilters` (jasperfx#1077) asserts that a `CorrelationId`, `CausationId` or
`LastModifiedBy` filter on a type that does not capture that column is refused with
`DocumentCriteriaNotSupportedException` naming it; call `DocumentQueryOptions.AssertMetadataFiltersAreCaptured`
with the queried type's own flags. `SupportsDocumentQueryExplain` (jasperfx#1078) runs the
`ExplainDocumentQueryAsync` facts: a plan for the page query, nothing written, `null` for an unknown type,
the query's own refusals, and any row count the plan reports matching the real one.

`SupportsDocumentIndexUsage` (jasperfx#1319) runs `DocumentIndexUsageCompliance` over
`DescribeIndexUsageAsync`. A store enrolling replays `DocumentComplianceConfig.Indexes` (`AddIndex<T>(member,
isUnique)`) as plain computed indexes on its own mapping, because the suite has to find a declared index in the
report: the primary key once and flagged unique, a declared index and a declared unique one, every index named
once and ordered by name, `null` for an unknown type, a sub-class reporting its root's table, and every number
either `null` or plausible. It pins the report's shape and never a count, because usage counters are the
engine's and some engines update them asynchronously.

`SupportsAllTenantStreamStates` (jasperfx#1079), on the event fixture, runs the
`QueryStreamStatesForAllTenants` facts in `ConjoinedEventTenancyCompliance`: one row per tenant for a shared
stream id, `StreamState.TenantId` populated and translatable, and the same read on a store whose default
tenant is disabled (with `SupportsDisablingDefaultTenant`).

`DocumentCommitListenerCompliance` (jasperfx#679) is opt-in for a different reason: it needs only
documents, so any store implementing the document contract can enroll, but it needs `BuildStoreAsync`
to replay `config.CommitListeners` onto the store's own listener collection — `StoreOptions.Listeners`
on all three products. That member exists because registration happens when the store is *built*,
before any session exists, so a suite working only through the sessions the fixture hands out could
not register a listener at all.

It is also the suite whose failure mode nothing else can reach. Neither `IDocumentCommitListener` nor
`IDocumentChangeSet` ships a default implementation, so unlike the two members above, a store that
declares them wrongly gets a compile error rather than a silent bind to a throwing default. What no
compiler sees is the *wiring*: a store that declares both interfaces perfectly and never invokes the
listener builds clean and passes every other suite here. Deleting the listener loop from this repo's
own in-memory reference store fails 8 of the suite's 10 facts; the 2 that still pass are the two that
assert the listener does **not** fire.

Two behaviors it deliberately does not assert, because the products disagree and the contract permits
both: an **empty unit of work** (Fisher short-circuits and raises nothing; Marten matches but never
stated it) and a session **enlisted in a caller's ambient transaction** (Fisher does not fire, since
the enclosing transaction rather than `SaveChangesAsync` is what makes the data durable; Marten fires
unconditionally). The second is unreachable from a suite in any case — enlistment is spelled on each
product's own `SessionOptions`, which `IDocumentSessionFactory` does not expose — so it belongs in
each store's own tests.

`NumericRevisionCompliance` (jasperfx#785 §4.2) is opt-in through `SupportsNumericRevisions` (default
**false**), and it is the one document suite that exists to record a *ruling* rather than to discover
a shared behavior. The three stores did not agree. Marten and Fisher hold that an explicit revision
must be **strictly greater** than the stored one — Marten's guard is
`(? = 0 or {table}.{version} < ?)` with the assignment `CASE WHEN ? = 0 THEN {version} + 1 ELSE ? END`,
and Fisher's `NumericRevision` is the same pair, with a comment saying it follows Marten on purpose.
Polecat made the doc-carried revision an **equality** expectation instead
(`AND (? = 0 OR t.version = ?)`, assigning `ELSE ? + 1`), also on purpose, also documented locally,
neither store's comment referencing the other's. Matching test names over opposite contracts, which
is the failure mode this whole library exists to catch.

**The maintainer ruled for strictly-greater**, so this suite pins it and Polecat changes
(polecat#559). Nine facts: revision `0` is the auto sentinel and always wins, whatever is stored; a
new document lands at `1`; an explicit revision greater than the stored one is accepted and lands at
*exactly* that value; an explicit revision **equal** to the stored one is refused, as is one below
it; and an explicit revision may **jump non-contiguously** (3 → 10). That last one is the capability
an equality rule cannot express, and it is much of why the ruling went this way — it is what lets a
caller adopt a revision decided somewhere else rather than one the store is counting.

The **insert path follows the same rule**, ruled separately once the update path settled: a brand-new
document carrying an explicit revision lands at exactly that revision rather than at 1. Marten's
insert value is `CASE WHEN ? = 0 THEN 1 ELSE ? END` and Fisher's is the same; Polecat hard-codes `1`
and discards the caller's revision, which is now part of polecat#559 rather than an open question.
Two facts cover it, and the second is the one that matters: a store ignoring revisions entirely still
serializes `Version` as an ordinary property and hands the same value back on load, so reading the
revision off a loaded document passes vacuously. Following the insert with an auto store — which must
land at 8, not 2 — is what has teeth.

Two neighbouring insert cases are deliberately **unpinned**. An explicit revision of `0` on a new
document means auto and lands at 1, but that is already the `a_new_document_lands_at_revision_one`
fact and is not restated. A **negative** revision is left alone because it is undefined rather than
divergent: no store range-checks one, none tests it, Marten and Fisher would store it verbatim and
then refuse every later write below it, and Polecat's hard-coded `1` would swallow it. Three
accidents, not two contracts and a bug — the question there is which behavior to *choose*, and it
should be ruled before it is pinned.

The observable consequence is worth stating plainly because it is a sharp edge: loading a document at
revision 5 and storing it back still carrying 5 is a `ConcurrencyException`, not a read-modify-write.
Callers spell it `doc.Version + 1`. Refusal is asserted as the shared `JasperFx.ConcurrencyException`
rather than any store's own type, since that base is what a store-agnostic consumer catches.

No seam members, and none were needed: `Store` passes the document's own `IRevisioned.Version` as the
expected revision, so setting `Version` before storing names the revision. `Store(doc, revision)`,
`UpdateRevision` and `TryUpdateRevision` stay product API and off the contract. `SupportsNumericRevisions`
is `virtual`, not `abstract` — the fixture's three abstract members are still three.

### Conjoined document tenancy (jasperfx#898)

`DocumentConjoinedTenancyCompliance` is the document mirror of `ConjoinedEventTenancyCompliance`, and
until jasperfx#898 it did not exist: the event side had twelve tenancy facts enrolled by all three
stores while `DocumentComplianceConfig`, `DocumentStorageComplianceFixture` and every
`Document*Compliance` suite had **no tenancy seam at all**. `DocumentSearchCompliance` cites fisher#285
— a store ignoring conjoined tenancy in its search path — as a reason to exist, and then configures no
tenancy. That is the shape of the gap.

Two things carry the weight, both borrowed from the event suite because they are what separates an
isolation assertion from a vacuous one. **Every fact checks both directions**, because a store that
leaks still answers correctly for the tenant that owns the data. And **every fact reuses one document
id across two tenants**, because under conjoined tenancy a document's identity is (tenant, id) and a
store keying on id alone does not fail loudly — it folds the two writes into one row, so the second
silently overwrites the first and both tenants then read the same document. Distinct ids per tenant,
which is what every tenanted fact in this library used before, passes cleanly on exactly that store.

It cost one contract change, and the contract was the right place rather than the fixture.
`IDocumentSessionFactory` deliberately had no tenant-scoped opener — its own remarks said overloads
"can be added additively later" — and a suite cannot reach one any other way, so
`LightweightSession(string tenantId)` and `QuerySession(string tenantId)` were added with throwing
defaults. That follows this fixture's standing rule: a document suite needing to reach past the
interfaces means the **contract** has the hole.

⚠️ **The one thing that will bite an implementer.** C# interface implementation is not return-type
covariant, so a store implementing `IDocumentSessionFactory<TOperations, TQuerySession>` has to write
the explicit non-generic forwarder as well:

```csharp
IDocumentSessionOperations IDocumentSessionFactory.LightweightSession(string tenantId)
    => LightweightSession(tenantId);
```

Without it the product-typed member satisfies the generic interface, the contract member stays bound
to the throwing default, and the suites fail on a store whose tenancy is entirely correct. Same
near-miss as `IDocumentReadOperations.Events` and `IDocumentSessionOperations.PendingStreams`;
`DocumentSessionFactoryDefaultsTests` pins the shape so it is a documented fact rather than a
surprise.

Beyond the overloads a fixture replays `DocumentComplianceConfig.ConjoinedDocuments` — a per-type
list, because that is what all three stores spell (`Schema.For<T>().MultiTenanted()`) and because the
suite needs to hold conjoined and single-tenanted documents in one store. Dropping the replay does
**not** make the suite skip; gate it with `SupportsConjoinedDocuments` instead, and note that the
failure mode of dropping it is worse than usual — the isolation facts fail rather than pass, since a
single-tenanted store folds both tenants into one row.

The two escape facts — `AnyTenant` and `TenantIsOneOf` — are separately gated on
`SupportsCrossTenantQueries` and need a pair of fixture seam members, because the spelling differs in
*kind* and not merely in name: Marten writes an element predicate inside the `Where`
(`Query<T>().Where(x => x.AnyTenant())`, recognized from the method's declaring type), Polecat and
Fisher write an operator on the queryable. Neither form survives being written in shared source, the
same reasoning as `HasTagFilter`. The two are asserted in one fact and in that order on purpose: a
store whose escape is really "drop the tenant filter" satisfies the `AnyTenant` half perfectly and
then hands `TenantIsOneOf` every tenant's rows as well, so the narrow case only has teeth measured
against the wide one in the same arrangement.

The three tenant-scope facts (jasperfx#1202) are gated on `SupportsTenantScopedWrites`. They write to a
second tenant through `IDocumentWriteOperations.ForTenant` and commit with the session that opened the
scope. All three stores have a `ForTenant` already; flip the flag once their sessions forward the
contract member to it with an explicit implementation, because the return types differ.

**Reads through a tenant view (jasperfx#1502).** Six more facts cover what one session shows through its
`ForTenant()` views before it commits. They are lifted from Marten's `Bug_4801_identity_map_cross_tenant_load` and
`Bug_4956_for_tenant_conjoined_isolation`, which stayed local while no shared fact read through a scope. No contract
member was added: `IDocumentWriteOperations` derives from `IDocumentReadOperations`, so the scope `ForTenant` returns
already has `LoadAsync` and `Query`, and each store's own `ITenantOperations` already implements them. The new flag is
`SupportsTenantScopedReads` (default **false**), and it needs `SupportsTenantScopedWrites` too. The identity-map facts
reuse `SupportsIdentityMapSessions` and `IdentitySession()` from jasperfx#1522 rather than adding a second hook.

| Fact | Gate | Marten test it replaces |
|---|---|---|
| `reads_through_a_tenant_scope_answer_that_tenants_documents` | `SupportsTenantScopedReads` | `load_across_tenants_via_for_tenant_dirty_tracking`, `load_across_tenants_via_for_tenant_identity_only` |
| `version_tracking_is_per_tenant_across_the_views_of_one_session` | `SupportsTenantScopedReads` and `SupportsOptimisticConcurrency` | `optimistic_concurrency_version_tracking_is_tenant_scoped` |
| `each_tenant_view_keeps_its_own_identity_map` | `SupportsTenantScopedReads` and `SupportsIdentityMapSessions` | `store_across_tenants_does_not_overwrite_other_tenant_cache`, `delete_via_for_tenant_ejects_only_that_tenants_cache` |
| `storing_a_different_instance_through_a_tenant_view_leaves_other_views_alone` | `SupportsTenantScopedReads` and `SupportsIdentityMapSessions` | `store_across_tenants_does_not_overwrite_other_tenant_cache` (the second-instance half) |
| `a_pending_write_is_visible_only_through_its_own_tenant_view` | `SupportsTenantScopedReads` and `SupportsIdentityMapSessions` | `base_session_cannot_see_other_tenants_pending_conjoined_write`, `same_tenant_view_sees_its_own_pending_conjoined_write` |
| `a_tenant_view_of_the_sessions_own_tenant_shares_its_identity_map` | `SupportsTenantScopedReads` and `SupportsIdentityMapSessions` | `for_tenant_matching_the_sessions_own_tenant_shares_the_identity_map`, `for_tenant_matching_base_tenant_shares_pending_writes_both_directions` |

`IdentitySession()` opens a session for the default tenant, so the last fact names
`StorageConstants.DefaultTenantId` as the view's tenant and persists its document there. The in-memory reference
store runs the first two facts; it has no identity map, so the other four skip there.

`each_tenant_view_keeps_its_own_identity_map` writes through the instance each view handed back. Storing a
*different* instance under an id a map already holds is refused by Marten, Polecat and Fisher on purpose
(weasel#740: "Store the instance the session handed you, or call Eject"), so that case is its own fact,
`storing_a_different_instance_through_a_tenant_view_leaves_other_views_alone`, where an `InvalidOperationException`
is an accepted outcome. Either way the other view keeps its own instance, and a store that takes the replacement
must replace only the view's own.

**A new instance through a view that has never seen the id (jasperfx#1562).**
`storing_a_new_instance_through_a_tenant_view_leaves_another_views_cached_copy_alone` is #4801's own shape, from
Marten's `Bug_4801_identity_map_cross_tenant_load.store_across_tenants_does_not_overwrite_other_tenant_cache`: A's view
loads the id, B's view stores a new instance under it, and A's view still hands back its own. Every store accepts that
`Store`, because B's map does not hold the id. Gated like the identity-map facts above; its dirty-tracked row also
needs `SupportsDirtyTrackedSessions`, since Marten's copy ran on a `DirtyTrackedSession`.

**List-partitioned conjoined documents (jasperfx#1562).** The axis `ListPartitionedConjoinedDocumentsAxis`, with the
capability `SupportsListPartitionedConjoinedDocuments` (both default **false**), runs the suite over conjoined tables
list-partitioned by tenant id. Under it `DocumentComplianceConfig.ListPartitionConjoinedDocuments` is true and
`ListPartitionTenants` names the tenants with a partition of their own (the suite declares `acme` and `globex`); every
other tenant, the default tenant included, lands in the store's default partition. The store replays both onto each
conjoined type (Marten: `MultiTenantedWithPartitioning(x => x.ByList().AddPartition(...))`), and the axis builds in a
schema suffixed `_listpart`. Subclass the fixture, turn the axis on, and enroll `DocumentConjoinedTenancyCompliance`
over the subclass. `writes_through_several_tenant_scopes_of_one_session_land_in_each_tenant`, Marten's partitioned
`write_to_tenant`, runs in both enrolments: a default-tenant session writes through three tenant scopes, two
partitioned and one not, and each tenant counts its own.

`GuidOptimisticConcurrencyCompliance` carries a **second route to the same guard**, added by
polecat#720: a document whose version member is named by the store's own metadata mapping
(`Schema.For<T>().Metadata(m => m.Version.MapTo(x => x.Etag))`) rather than by `IVersioned`. It is
opt-in through `SupportsMappedConcurrencyMember` (default **false**) and declared through
`config.MapVersionTo<T>(memberName)` — a member *name* rather than an expression, because each store
spells the mapping with its own expression type.

This is the decision `DocumentComplianceConfig.NumericRevisionTypes`' remarks left open. Those
recorded that jasperfx#819 §2 could not become a suite because the declared route "has no document
member… what a suite would additionally need is a way to say which member is the revision, which is a
decision rather than an omission." This is that seam.

**Why it earns five more facts rather than a note.** This one field has now been found broken four
times independently — fisher#245, marten#5372, polecat#592, polecat#720 — and *two of those came
after* a shared suite existed for the marker-interface half. The marker route and the mapped route
are separate code paths in every store that offers both, so a store can be perfectly green on the
five original facts with the mapped route wired to nothing. That is exactly what polecat#720 was, and
what marten#5384 (superseding marten#5372) is. Hence a separate gate: folding it into
`SupportsOptimisticConcurrency` would let the whole mapped route ride in on the marker's green.

The reference store implements it, so the facts run here rather than skipping everywhere — the
jasperfx#903 lesson applied in advance rather than after the fact.

⚠️ **The Guid concurrency fact is a cautionary tale worth reading before writing a tenanted
variant of any other suite's fact** (jasperfx#903). As shipped in 2.75.0 it asserted a refusal no
correct store could produce: it advanced tenant A's row by storing a loaded instance, then re-stored
**that same instance** and expected a `ConcurrencyException`. But a committed `Store` writes the
landed version back onto the instance — mandated by
`GuidOptimisticConcurrencyCompliance.a_successful_write_moves_the_instances_own_version_on`, which
exists so a long-lived instance stays usable — so the re-store guards on the *current* version and is
admitted. The only way to pass was to stop writing the version back, which fails the suite this fact
is a tenanted special case of. **Two facts in two suites, contradicting each other, and no store able
to be green on both.** "Stale" has to mean a *separately loaded* instance, which is what it now uses.

The reason it reached three stores is the part worth generalising: the fact **skipped** in this
repository, because the reference store left `SupportsOptimisticConcurrency` false. A fact that skips
everywhere it could run is a fact nobody has checked. The reference store now implements the Guid
guard and enrolls `GuidOptimisticConcurrencyCompliance` alongside the tenancy suite — and it had to,
because a contradiction *between* two suites is only visible to something enrolled in both.

**Four things jasperfx#898 proposed and this suite deliberately does not cover**: bulk-insert
duplicate handling, patching, soft deletes, and a delete-all-tenant-data administration call. All
four were surfaces jasperfx#647 declined to abstract, and **a tenant axis is not a reason to reopen
them**: they come in under the duplication rule below, as the stores' duplicated tests, and not as
tenant facts in this suite. The same line holds inside the query
fact: its operators are `DocumentQueryCompliance`'s closed minimum translatable set plus the async
terminators, not the wider set (`GroupBy`, `Sum`, `LoadMany`, compiled queries) the issue named.
Pinning tenant scoping over an operator is also pinning the operator.

`BuildStoreAsync` must honor `config.ValueTypes` as well as `config.DocumentTypes` — every store
spells that `options.RegisterValueType(type)`. It is what lets `DocumentLoadAndStoreCompliance` hold
the `LoadAsync<T>(object)` overload (jasperfx#665) to a definition; a fixture that ignores it fails
the strong-typed identity tests rather than skipping them.

The same goes for `config.StreamIdentity`, which is nullable — leave the store on its own default
when it is null, and set it when it is not. Only the event-capable document suites populate it, and
they do so because they append by stream *key*. This is the one knob whose absence was a suite bug
rather than a fixture's (jasperfx#672): `DocumentSessionEventsCompliance` needed string stream
identity and had no way to say so, so three of its five facts failed on every store defaulting to
Guid, with an error naming stream identity but nothing about the suite's requirement. A precondition
a config cannot carry is a precondition each fixture has to guess.

That overload also shows what these suites are *for*. It ships with a default implementation, so a
store takes the JasperFx bump without a compile break — the default forwards a boxed `Guid` or
`string` and throws on anything else. Nothing in the compiler then tells the store it has only half
the member. `DocumentLoadAndStoreCompliance` does: a store that inherits the default fails the
strong-typed facts. Where the contract's defaults deliberately stop breaking builds, the suite is
what is left holding stores to the behavior.

These suites are the one part of the library that is executed inside this repo as well as by its
consumers: `EventStoreTests` enrolls an in-memory reference implementation, so the shared definition
is known to be satisfiable before three products are held to it. That reference implementation is a
test double, not a product — it exists to keep the suite honest.

Note that a consumer whose test project carries a global `using Marten;` (or the Polecat equivalent)
will hit an ambiguity between that product's async LINQ terminators and
`JasperFx.Events.Documents.DocumentQueryableExtensions`, which share names and receiver types.
Scoping or removing the global using for the compliance compile resolves it.

### Appends, stream identity, type mapping, conventions and validation (jasperfx#1472)

Six suites from the Marten test inventory (marten#6366, workstream 3d). Each fact names the Marten test it was ported
from.

- `EventAppendCompliance`: what `StartStream`, `AppendOptimistic` and `AppendExclusive` refuse (an existing stream, no
  events, a missing string-keyed stream, a lost optimistic race) and several streams in one unit of work. It is the first
  suite to assert `ComplianceExceptionKind.ExistingStreamIdCollision`. The Guid-keyed missing-stream pair is in
  `EventFailureCategoryCompliance` (jasperfx#1469). No new seam. Its two `a_refused_append_at_an_expected_version_*`
  facts pin that an `Append(stream, expectedVersion, events)` refused for a version below the event count leaves nothing
  in the session to save (jasperfx#1519). On .NET 11 it also holds the union event facts, behind `SupportsUnionTypes`
  (jasperfx#1529; see "C# union types" below).
- `StreamIdentityGuardCompliance`: `Guid.Empty`, `""` and `null` name no stream, so a read, a live fold, `FetchLatest`
  or `CompactStreamAsync` never treats them as a wildcard (marten#6283). No new seam.
- `EventTypeMappingCompliance`: the event type name, not the CLR type, is what a store resolves. A "new build" of the
  application is a second configuration over the same schema, as in `UpcastingCompliance`. The alias facts go through
  the new registrar member `MapEventType`, gated on `SupportsEventTypeAliases`. An unknown type and an undeserializable
  payload on read are `EventFailureCategoryCompliance`'s (jasperfx#1469).
- `AggregationConventionCompliance`: `Create` versus `Apply` versus a default constructor, an event constructor beside
  `ShouldDelete`, `Apply` on a base type or interface, the stamped `Version` member and unhandled events, each a theory
  over Live, Inline and Async. CLR-shape-only cases stay with the products.
- `ProjectionValidationCompliance`: registrations refused when the store is built (two projections with one name, a
  version-bumped aggregate projection started from the prior version's mark) and the neighbours that are accepted.
  `NaturalKeyRegistrationCompliance` is the precedent. Since jasperfx#1533 the prior-mark refusal has one
  implementation, `ProjectionGraph.AssertNoPriorVersionMarkOnVersionedAggregates(storeName, backfillIssueUrl,
  compositeMembersKeepTheirOwnVersions)`, which a store calls when it is built.
- `NaturalKeyRegistrationCompliance` also refuses a natural key of the store's own stream identity type, a bare `string`
  key on a string-identity store (`a_natural_key_of_the_stream_identity_type_is_refused`), and accepts the same key on a
  Guid-identity store (`a_bare_string_natural_key_on_a_guid_identity_store_is_accepted`). Both are gated on
  `SupportsNaturalKeys`, like the rest of the suite, and need no new seam: the refusal is
  `ProjectionGraph.AssertNaturalKeysAreNotStreamIdentities(StreamIdentity)` (jasperfx#1533), which each store calls when
  it is built.
- `EventSkippingCompliance`: events marked skipped are left out of the live fold, `FetchLatest` and `FetchForWriting`.
  Declare-then-implement: gated on `SupportsEventSkipping` (default false), with the fixture seam
  `MarkEventsAsSkippedAsync` and `ComplianceStoreConfig.EnableEventSkipping`.

### The DCB tag lifecycle (jasperfx#1472)

`DcbTagLifecycleCompliance` pins what happens to DCB tags when the events carrying them stop being, or start
being, what a boundary reads without anything being appended: `TombstoneStream`, `ArchiveStream` and
`UnArchiveStream`, `AssignTagWhere` and `CompactStreamAsync`. Two rules cover it. A boundary that read events an
operation then took away or added loses its save with a `DcbConcurrencyException`. And a tag value whose last
carrier is tombstoned is gone, from `QueryByTagsAsync`, `EventsExistAsync` and `FetchTagValuesAsync`, because a tag
can be personal data (marten#6035, polecat#890).

The facts come from Marten's `Bug_6035_tombstone_erases_dcb_tag_values` (which says it carries the same facts as
Polecat's `tombstone_tag_erasure_tests`), `Bug_6078_operations_move_dcb_tag_versions`, `deleting_tagged_events` and
`explicit_tag_type_registration`. Those classes assert on the store's version rows; the facts here assert what the
rows exist for, the conflict a later save gets and what a read returns. **Left with the stores:** the version rows
themselves and whether an operation moves or deletes them, the facts that delete those rows to imitate a store older
than the version table, `DcbConflictScope` (Marten's own setting), and the cleaner and tenant-data deletes
(`DeleteSingleEventStreamAsync`, `DeleteAllTenantDataAsync`), which are not on the shared contract.

The facts gate on the operation they use: `SupportsTombstoneStream`, `SupportsStreamArchiving`,
`SupportsUnarchiveStream`, `SupportsTagValueListing`, `SupportsBatchedQueries`. One gate is new,
`SupportsExplicitTagTypeRegistration` (default false), for the one fact that registers its tags through
`IComplianceStoreRegistrar.RegisterTagType<TTag, TInner>(unwrapper, tableSuffix)`, the trim and AOT safe overload.
The registrar member has a throwing default; it is one forward to the store's own
`Events.RegisterTagType<TTag, TInner>`. The registration rules (the first registration wins, a conflicting inner type
and an empty suffix are refused) are `EventRegistry`'s own and JasperFx's `EventRegistryTagTypeTests` pin them, so
Marten's copies of them run the same code twice.

`compacting_a_tagged_stream_leaves_its_survivor_and_its_neighbour_in_the_tag_reads` also pins that the compacted
event keeps the tags of the event it replaced: four tagged events, three on the compacted stream, leave two in a tag
read.

**The rest of the tombstone behaviour (jasperfx#1531).** Four more facts, from the parts of Marten's
`Bug_6035_tombstone_erases_dcb_tag_values` / `Bug_6035_tombstone_erasure_concurrency` and Polecat's
`tombstone_tag_erasure_tests` / `tombstone_tag_erasure_concurrency_tests` that a boundary or a read can observe:

- `tombstoning_a_compacted_stream_leaves_nothing_in_the_tag_reads` (gated by `SupportsTombstoneStream` and
  `SupportsStreamCompacting`): a tag only compacted events carried. The tombstone saves, the stream's tags leave the
  reads, and a boundary over the tag starts empty and saves. Whether the store keeps a version entry for that tag
  (Marten and Polecat do, since a tombstone finds tags through events compaction already deleted) stays local.
- Three races, each holding one save at its commit point while a second runs, gated by `SupportsTombstoneStream` and a
  new flag, **`SupportsHoldingASaveAtCommit`** (default false), with the hook
  **`HoldSaveAtCommit(TOperations session, ComplianceCommitHold hold)`** (throwing default). The store's own
  before-commit hook awaits `ComplianceCommitHold.WaitAtCommitAsync(token)`; in Marten and Polecat that is an
  `ITransactionParticipant` added through `ITransactionParticipantRegistrar.AddTransactionParticipant`. Unlike
  `HoldAppendOpenAsync`, which writes one event row, it holds a whole save, so a tombstone can be held. A store that
  serializes its writers (Fisher on SQLite) leaves it off.
  - `a_tombstone_behind_an_append_in_flight_leaves_the_tag_with_the_append`
  - `an_append_behind_a_tombstone_carries_the_tag_again`
  - `a_boundary_behind_a_tombstone_loses`: refused once the tombstone commits. A save that finished while the
    tombstone was still held came first, which is a serial order too, and is accepted.

  The first two check the tag afterwards through the reads and a boundary that must still lose to the next append under
  the tag. None asserts that the second save waits, which is how a locking store gets there, not the rule.

Already covered, so not added again: a boundary that read events then tombstoned (with or without another stream
keeping the tag, and fetched in a batch), and tombstoning a stream the boundary did not read. The stores' versions of
those delete the version rows first to imitate an older store; that part stays local. **Stays local:** which version
row exists, the sequence behind it (`a_value_is_never_given_out_twice`), migration of an upgraded store, archived
partitioning, and the many-writer race (`appends_and_tombstones_racing_over_shared_tags_leave_the_table_right`), which
asserts the table.

**Tag value types (jasperfx#1526).** Five facts pin that a tag type wrapping a value the store can't keep in a tag
table (a `DateTime`) is refused where it is registered: by each `RegisterTagType` overload, leaving nothing
registered; that each supported inner type registers, `DateOnly` included; that a store configured with one never
finishes building; and that tag type discovery passes over a projection identity wrapping one, with a warning that
says why, while keeping one it can store. They replace Marten's `Bug_6331_unsupported_tag_value_types_are_refused_at_registration`,
Polecat's `Bug_1237_...` and Fisher's `unsupported_tag_value_types_are_refused_at_registration`, which carried the
same nine tests. The check itself moved from the three stores' `EventGraph.TagTypes.cs` into `EventRegistry` in the
same release (`CanStoreTagValueType`, `StorableTagValueTypes`, `UnsupportedTagValueTypeMessage`,
`AssertTagTypesAreSupported`, `ProjectionsForTagDiscovery`), so the facts hold any store on JasperFx.Events 3.39 to
it, including one that narrows the set.

All but the build fact run on a new registry of the store's own kind, so the configured store is never changed. That
is the one new seam, `CreateUnconfiguredEventRegistry()` (throwing default; Marten, Polecat and Fisher return
`new StoreOptions().EventGraph`), gated by `SupportsTagValueTypeValidation` (default false). The discovery facts hand
their own logger to `DiscoverTagTypesFrom` and `ProjectionsForTagDiscovery`, so no log capture is needed from the
fixture. Marten's extra copy through `IEventStoreOptions` stays local, since that interface is Marten's own.

`EventStoreComplianceFixture.ConfigureAsync` now forgets the last configuration until the new store is built, so a
configuration a store refuses is followed by a real rebuild rather than by the store it left behind.

### DCB under conjoined tenancy (jasperfx#1472)

`DcbConjoinedTenancyCompliance` scopes every DCB surface to the session's tenant: tag reads, `EventsExistAsync`,
`AggregateByTagsAsync`, the batched tag reads, `FetchForWritingByTags` and its conflict check, `AssignTagWhere`, and
the tombstone and archive conflicts. Two tenants sharing a tag value is the ordinary case, since a tag is usually a
business key, and a conflict check scoped by tag value alone would make one tenant's append a conflict for the
other's decision. Ported from Marten's `conjoined_tenancy_dcb_tag_tests` (Polecat's
`conjoined_tenancy_dcb_and_natural_key_tests` has the same DCB facts), `Bug_6080_assign_tag_where_stays_in_its_tenant`,
and the tenant facts of `Bug_6035` and `Bug_6078`. Every fact skips without `SupportsConjoinedEventTenancy`, and
such a store is never asked to build the suite's store.

jasperfx#1531 adds `a_tag_goes_from_a_tenant_with_its_own_last_carrier_and_stays_in_another_tenant` (also gated by
`SupportsTombstoneStream`), from Polecat's `another_tenants_stream_is_not_a_carrier_and_keeps_its_own_row` and
`a_tag_is_erased_from_one_tenant_and_kept_by_another_and_by_another_stream`: another stream of the same tenant keeps
the tag, another tenant's stream neither keeps it nor loses it, and only the tombstoned tenant's boundary loses.

jasperfx#1562 adds `over_archived_partitioning_assign_tag_where_can_tag_an_archived_event`:
`assign_tag_where_can_tag_an_archived_event` on a store that keeps archived streams in partitions of their own, gated
by `SupportsArchivedStreamPartitioning`. It builds that store itself (`compliance_dcb_conjoined_archpart`), so a
fixture's `TagStorageAxis` still applies on top. A store that enrolls this suite over its HStore fixture, as Marten
does, gets HStore tags over archived partitioning with no fixture of its own for the pair: that is the archived row of
Marten's `Bug_6080_assign_tag_where_stays_in_its_tenant.assign_tag_where_can_tag_an_archived_event`. The axes compose
in general: one fixture subclass can override both `TagStorageAxis` and `ArchivedStreamPartitioningAxis`, and its
schema takes both suffixes.

### Negative numeric tags under another culture (jasperfx#1562)

Two facts in `DcbTagQueryAndConsistencyCompliance`, from Marten's `Bug_6342_tag_values_do_not_change_with_the_culture`:
negative `int`, `long` and `short` tags (`CultureIntTag`, `CultureLongTag`, `CultureShortTag`) appended under a culture
whose minus sign is `~` are found under the invariant culture, and the other way round, by `QueryByTagsAsync` and
`EventsExistAsync`. The culture is a clone of the invariant culture with its `NegativeSign` changed, so the facts do not
depend on the cultures the machine has, and each fact first checks that `(-42).ToString(culture)` is `~42`. They use a
store of their own (`compliance_dcb_culture`) and no flag. Marten's rows (tag tables with quick appends, HStore with
quick and with rich appends) are the store's axis fixtures enrolling the suite.

### Batched tag reads and several boundaries in one session (jasperfx#1472)

`IComplianceBatch` gains `QueryByTags` and `AggregateByTags<T>`, default members that throw, gated by
`SupportsBatchedTagQueries` (default false). Every store's batch already has both under those names, so an adapter
forwards two calls. The facts are Marten's `dcb_tag_queries_in_a_batch` (Polecat has the same class), in
`DcbTagQueryAndConsistencyCompliance`, and one of them pins that a batched `AggregateByTags` is a read, not a
boundary: it adds no conflict check to the save.

`DcbAppendConditionCompliance` gains the facts for a session that fetches boundaries more than once, over the same
tags or overlapping ones, or saves having appended nothing: Marten's `Bug_5280_repeated_boundary_fetch_tests`
(marten#5280, a session that conflicted with itself), `dcb_repeated_boundary_fetch_edge_cases` and
`dcb_noop_boundary_tag_version_tests`, less the facts that read version rows.

### Fixture axes: append mode, tag storage, tenant partitioning (jasperfx#1467, jasperfx#1468)

About 170 of Marten's tests only re-ran shared facts under another store configuration: 19 under QuickAppend,
about 60 hand-written HStore copies of the DCB suites reusing the suites' own test names, and about 90 under
`UseTenantPartitionedEvents`. An **axis** runs the existing suites under that configuration instead, with no new
facts. A store subclasses its own fixture, overrides one axis member, and enrolls the suites with the subclass as
`TFixture`:

```csharp
public class MartenQuickAppendComplianceFixture : MartenComplianceFixture
{
    public override EventAppendMode? AppendModeAxis => EventAppendMode.Quick;
}

public class quick_append_snapshot_lifecycle_compliance
    : SnapshotLifecycleCompliance<MartenQuickAppendComplianceFixture, IDocumentOperations, IQuerySession>;
```

| Axis member | Sets on `ComplianceStoreConfig` | The store declares it with |
|---|---|---|
| `AppendModeAxis` | `AppendMode` (`EventAppendMode`) | `SupportsRichAppendMode`, `SupportsQuickAppendMode` |
| `TagStorageAxis` | `TagStorage` (`ComplianceTagStorage.TagTables` / `HStore`) | `SupportsHStoreTagStorage` |
| `TenantPartitionedAxis` | `TenantPartitionedEvents`, plus `ConjoinedEventTenancy` | `SupportsTenantPartitionedEvents` |
| `UseIdentityMapForAggregatesAxis` (jasperfx#1525) | `UseIdentityMapForAggregates` | `SupportsIdentityMapForAggregates` |
| `DcbConflictScopeAxis` (marten#6412) | `DcbConflictScope` (`ComplianceDcbConflictScope.TagValue` / `TagValueAndEventType`) | `SupportsTagValueConflictScope` (only `TagValue` needs it) |
| `ArchivedStreamPartitioningAxis` (marten#6412) | `UseArchivedStreamPartitioning` | `SupportsArchivedStreamPartitioning` |
| `MasterTableTenancyAxis` (jasperfx#1562) | `TenantDatabasesThroughAMasterTable`, only when the suite assigned tenants to databases | `SupportsMasterTableTenancy` |

`ConfigureAsync` applies the axis after the suite's own configuration, and only where the suite left the setting
alone. It moves the store into a schema of its own (the suite's schema plus `_quick`, `_hstore`, `_part` and so on),
so two cells never migrate each other's tables. An axis asked of a fixture that does not declare the mode refuses
to build rather than skip: a fixture that ignored the setting would run one configuration twice and report it as
two. The flags all default to false. Marten declares the first four; the conflict-scope and archived-partitioning flags (JasperFx 3.42) are for Marten and Polecat to turn on. Polecat and Fisher default to quick appends, so
their extra cell, where they have one, is the rich mode.

A fixture replays the three config properties onto its own options, the same way as `StreamIdentity`: Marten's
`Events.AppendMode`, `Events.DcbStorageMode` and `Events.UseTenantPartitionedEvents`. Nothing a fact asserts may
depend on the axis. Where a fact genuinely differs by mode, the fixture says so through a flag, as
`SupportsEventTimestampOverrides` does for quick appends that take their timestamps from the database.

**Tenant partitioning needs tenants registered.** A partitioned store refuses a tenant's first append until the
tenant's partitions exist, so `ConfigureAsync` calls `RegisterTenantsAsync(ComplianceTenants.All)` once a
partitioned store is built. `ComplianceTenants.All` lists every tenant id the suites open a session for, the
default tenant included, which a store maps onto whatever its default partition is called (Marten's reserved
`__default__`). A suite that starts using a new tenant id adds it there. Under the partitioned axis a missing id
fails rather than skips, because a partitioned store refuses it too.

`TenantPartitionedEventsCompliance` (`[RequiresCapability("SupportsTenantPartitionedEvents")]`, so Fisher is
excused) holds what only a partitioned store has, ported from Marten's `TenantPartitionedEventsTests`:

- `DistributesAgentsPerTenant`, against conjoined tenancy alone as the control.
- Each tenant draws its own sequence from 1, and keeps it across saves and streams.
- An append for an unregistered tenant is refused and leaves nothing behind. The failure type stays each store's
  own: Marten raises SQLSTATE `MT002`.
- `FetchHighestEventSequenceNumber(tenantId)` reads the tenant's own head.
- A rebuild for one tenant projects that tenant only, does nothing for a tenant with no events, and records
  progress under the tenant's own shard name at a position in the tenant's own sequence.
- `DeleteProjectionProgressAsync` for one tenant tears down that tenant's documents and progress and leaves the
  other tenant's.
- The running daemon catches every tenant up on its own progress.

Every fact registers fresh tenants, so the sequences start at 1 and no fact sees another fact's progress. Left with
the products: the partition and sequence DDL, high-water internals (deleting a row to make a gap is not portable),
the managed-tenant registry and sharded placement.

### The TagValue conflict scope, archived partitioning, and a document load in a tag-query batch (marten#6412)

Three things Marten kept local tests for, because no shared fixture could reach them. All three are behind flags that
default to **false**, so a store that upgrades without opting in skips every new fact.

**The TagValue conflict scope.** Marten and Polecat can check a DCB boundary by tag value alone
(`DcbConflictScope.TagValue`): conservative, it never misses a conflict, and it reports one the DCB specification
would not, an event of a type the condition does not select. `ComplianceDcbConflictScope` is the store-neutral mirror
of the stores' enum, as `ComplianceTagStorage` mirrors `DcbStorageMode`; it is not lifted into `JasperFx.Events`,
because both stores already declare a public `DcbConflictScope` in a namespace their users import beside it. A store
declares `SupportsTagValueConflictScope`, maps `ComplianceStoreConfig.DcbConflictScope` onto its own setting, and
enrolls `DcbAppendConditionCompliance` and `DcbTagLifecycleCompliance` over a fixture whose `DcbConflictScopeAxis` is
`TagValue`:

```csharp
public class MartenTagValueScopeComplianceFixture : MartenComplianceFixture
{
    public override ComplianceDcbConflictScope? DcbConflictScopeAxis => ComplianceDcbConflictScope.TagValue;
}
```

Over it, the facts that pin type-scoped precision skip (`an_event_of_a_type_the_condition_does_not_name_does_not_conflict`,
`a_condition_naming_several_types_conflicts_with_each_of_them_only`,
`concurrent_decisions_appending_types_the_others_do_not_select_all_commit`), `a_raced_username_is_claimed_exactly_once`
asserts never two claims instead of exactly one, and three facts that skip everywhere else pin the conservative
scope: `under_the_tag_value_scope_an_event_of_a_type_the_condition_does_not_name_still_conflicts`,
`under_the_tag_value_scope_an_unselected_type_with_another_tag_value_does_not_conflict` and
`under_the_tag_value_scope_decisions_appending_types_the_others_do_not_select_elect_one_winner`. Every other fact in
both suites holds under either scope. Facts read the scope through `DcbConflictScopeInEffect`, which is
`TagValueAndEventType` unless the suite or the axis set one. The other DCB suites assume the type-scoped baseline and
are not meant for this fixture. The in-memory reference store runs both suites over it through an internal switch.

**Archived stream partitioning.** Marten's and Polecat's `Events.UseArchivedStreamPartitioning` moves an archived
stream's row, its events and their tags into partitions of their own. That is storage, so nothing a fact asserts may
differ because of it, and every bug the setting has had was a read or a write that forgot one of the partitions. A
store declares `SupportsArchivedStreamPartitioning`, maps `ComplianceStoreConfig.UseArchivedStreamPartitioning`, and
enrolls the suites that archive over a fixture whose `ArchivedStreamPartitioningAxis` is true: `StreamArchivingCompliance`,
`DcbTagLifecycleCompliance`, `DcbConjoinedTenancyCompliance`, `AggregateStreamStatsCompliance`, `EventRangeCountCompliance`,
`PendingEventAgeCompliance`, `TagValueListingCompliance`, `StreamStateQueryCompliance` and `EventDataMaskingCompliance`.
Three facts configure a partitioned store themselves, so they run without the axis, behind the same flag:

- `StreamArchivingCompliance.over_archived_partitioning_an_archived_stream_keeps_its_state_and_comes_back_whole`
- `DcbTagLifecycleCompliance.over_archived_partitioning_tag_reads_leave_out_an_archived_streams_events` (Marten's
  `Bug_5675.tag_queries_exclude_archived_events`, its partitioned rows)
- `DcbTagLifecycleCompliance.over_archived_partitioning_un_archiving_a_tagged_stream_brings_it_back_to_the_tag_reads`

**A document load in a tag-query batch.** `IComplianceBatch.Load<T>(object id)` is a default member that throws, gated
by `SupportsBatchedDocumentLoads`. The adapter forwards to the store's own `batch.Load<T>(id)`. The fact,
`DcbTagQueryAndConsistencyCompliance.a_query_session_batch_loads_a_document_beside_its_tag_reads`, is the whole of
Marten's `dcb_tag_queries_in_a_batch.query_and_aggregate_by_tags_in_a_query_session_batch`: a batch from
`OpenQuerySession()` loads a stored `ComplianceBatchedNote` and an unknown id, and answers `QueryByTags` and
`AggregateByTags<T>` in the same round trip. It also needs `SupportsBatchedTagQueries`.

### Reading again in the session that fetched for writing (jasperfx#1525)

Two groups of near-copies in all three stores, both about one risk: a session that fetches an aggregate for writing,
appends, and reads it again applies an event twice, or stores a snapshot too early. They extend existing suites, so
nothing new is enrolled.

| Facts | Where | Ported from |
|---|---|---|
| `project_latest_applies_the_appended_event_once`, `project_latest_answers_the_same_when_called_twice`, `project_latest_after_fetch_latest_applies_the_appended_event_once`, `committing_after_project_latest_leaves_the_aggregate_counted_once`, `reads_after_the_commit_include_the_committed_event`, `fetch_latest_answers_the_same_twice_when_an_event_replaces_the_aggregate`, `project_latest_applies_an_event_appended_after_the_commit` | `FetchLatestComplianceBase`, so every lifecycle and stream identity cell; each a theory over a mutable and an immutable counter, and a lightweight and an identity session | `reading_after_fetch_for_writing_in_the_same_session` (marten#6104, marten#6106, polecat#1094) |
| `project_latest_in_an_identity_session_folds_onto_the_tracked_document_once` (was `project_latest_in_an_identity_session_does_not_fold_onto_the_tracked_document` until marten#6507) | `FetchLatestComplianceBase`, inline cells only | Polecat's `bug_1135_fetch_plan_folds` |
| `a_pending_store_of_the_inline_document_does_not_survive_project_latest_and_the_commit` (3.43.1) | `FetchLatestComplianceBase`, inline cells only; the identity-session rows need `SupportsIdentitySessions` | marten#6513, from a probe of Marten against PostgreSQL |
| `project_latest_on_an_async_aggregate_leaves_the_snapshot_to_the_daemon` | `AsyncFetchLatestComplianceBase` | `*fetch_plan_folds` (marten#6145) |
| `project_latest_on_an_inline_strong_typed_id_aggregate_stores_the_committed_state`, `fetch_latest_on_an_inline_strong_typed_id_aggregate` | `StrongTypedIdentityCompliance` | `*fetch_plan_folds` (marten#6148) |
| `reading_back_after_an_append_does_not_double_count_the_next_fetch_for_writing` | `AggregateWriteCacheCompliance`, over inline, async and live | `*fetch_plan_folds` (marten#6147) |

The counters are the four `*SessionCounter` types: mutable and immutable, Guid- and string-keyed.

**The facts follow Marten's behaviour** (marten#6507). It is a performance optimization, and every store is expected
to match it:

- *`ProjectLatest` folds onto the instance the session already holds.* That is the write handle's `stream.Aggregate`,
  or on an inline aggregate the document the session tracks, rather than a fresh read. So a mutable aggregate (`void
  Apply`) comes back from the write handle, and from the tracked document, with the pending events applied. An
  immutable one is left as committed. The store then lets go of the instance it folded onto, so a second read and the
  commit start again from what is stored, and the event is applied once. `project_latest_applies_the_appended_event_once`
  and `project_latest_in_an_identity_session_folds_onto_the_tracked_document_once` pin both halves.
- *`FetchLatest` before the commit depends on the lifecycle.* Inline answers the snapshot as loaded. On Live and Async,
  the first `FetchLatest` folds the write handle's pending events onto its aggregate and lets go of it, so it shows them.
  Every read after that answers the committed state. `project_latest_after_fetch_latest_applies_the_appended_event_once`
  pins that call order. The shortcut exists for the read after the commit, which needs no query. No store promises
  that `FetchLatest` shows unsaved events, as the remarks on `fetch_latest_after_fetch_for_writing_and_save_is_not_stale`
  record.
- *A pending `Store()` of the inline document loses to the commit's inline write* (marten#6513). After `Store()`,
  an append and `ProjectLatest`, the commit stores the committed snapshot with the pending event folded once, and
  nothing the `Store()` changed. Marten keeps the `Store()` queued (it ejects the folded instance from its identity map
  only) and the inline write overwrites it. A store that drops the `Store()` ends with the same row. Without
  `ProjectLatest`, the inline projection folds onto the tracked instance and the `Store()`'s change is committed.
  `a_pending_store_of_the_inline_document_does_not_survive_project_latest_and_the_commit` pins the outcome.

**To opt in to the rest**, two seams, both off by default:

- `SupportsIdentitySessions` and `OpenIdentitySession()`: the store's `IdentitySession()`. Turns on the identity
  session rows. Marten, Polecat and Fisher all have one.
- `UseIdentityMapForAggregatesAxis`, with `SupportsIdentityMapForAggregates`: replay
  `ComplianceStoreConfig.UseIdentityMapForAggregates` onto `Events.UseIdentityMapForAggregates` (Marten) or
  `Projections.UseIdentityMapForAggregates` (Polecat), then subclass the fixture and enroll the fetch suites again
  over it, as for any axis. Fisher declares the setting but reads it nowhere, so it leaves the flag off.

The live cell of the write cache fact builds its own store, registering `CachedLiveLedger` as a live aggregation
only where `SupportsLiveAggregationRegistration` is true. Left with the stores: the natural-key `ProjectLatest`
facts (Marten only), Marten's dirty-tracked session rows, Polecat's nullable strong-typed id facts and its string
strong-typed id twin, and the double count of a live aggregate under the write cache when `FetchLatest` follows the
save (JasperFx/marten#6467), which waits for its fix.

### `ProjectLatestForCommit` (jasperfx#1524)

All three stores ship `ProjectLatestForCommit` (marten#6149 / marten#6146, polecat#1145, fisher#685): the aggregate as
`SaveChangesAsync()` will write it, the pending events given at the call the versions, event ids, timestamps and
session metadata the commit then keeps. The facts extend the FetchLatest suites, so nothing new is enrolled, and they
run in every cell: inline, live and async, Guid- and string-keyed. They fold `ComplianceCommitTrace` (or
`StringComplianceCommitTrace`), which copies the envelope of the last event it applied, so "the call returned what the
commit wrote" is one record comparison. The suites now register it beside the tab and turn on
`EnableCorrelationTracking` and `EnableUserNameTracking`.

| Fact | Where | Ported from (M = Marten, P = Polecat, F = Fisher) |
|---|---|---|
| `project_latest_for_commit_returns_the_aggregate_the_commit_writes`, a theory over `FetchForWriting`, `StartStream` and `Append` with an expected version: the returned aggregate equals the fold of the stored events and `FetchLatest` after the commit, the stored versions run from one, and on the inline cells the stored snapshot equals it too | `FetchLatestComplianceBase` | `returns_the_aggregate_the_commit_writes` (MPF), F's `a_started_stream_numbers_from_one` |
| `project_latest_for_commit_keeps_the_values_the_call_assigned`: version, event id, timestamp, correlation id and user name, though the clock and the session's metadata moved on before the commit | `FetchLatestComplianceBase` | `the_commit_keeps_the_values_the_call_assigned` (MPF), P's `the_commit_keeps_the_timestamp_even_when_the_clock_moved_on` |
| `project_latest_for_commit_leaves_session_metadata_unset_at_the_call_to_the_commit` | `FetchLatestComplianceBase` | `session_metadata_unset_at_the_call_is_filled_at_commit` (MPF) |
| `project_latest_for_commit_called_again_after_another_append_covers_the_new_event`: a second call with nothing new answers the same, a third after another append covers it, and the first call's event keeps its timestamp and id | `FetchLatestComplianceBase` | `calling_again_after_another_append_covers_the_new_event` (MP) |
| `project_latest_for_commit_without_pending_events_is_fetch_latest`, also after a `FetchForWriting` that appended nothing | `FetchLatestComplianceBase` | `without_pending_events_it_is_fetch_latest` (MP), F's `without_pending_events_it_is_project_latest` |
| `project_latest_for_commit_refuses_a_stream_whose_version_is_not_known`: an `Append` with no expected version is refused with an `InvalidOperationException` naming `FetchForWriting()`, its pending event is left unstamped, and the commit then stamps it as ever | `FetchLatestComplianceBase` | P's `refuses_a_stream_whose_version_is_not_known_without_touching_the_pending_events`, F's `refuses_a_stream_with_no_expected_version_and_leaves_its_events_alone`, M's `refuses_without_touching_the_pending_events` (its `FetchForWriting()` row) |
| `project_latest_for_commit_refuses_a_commit_whose_expected_version_changed_after_the_call`: another writer commits (with an expected version, since marten#6507), the session appends again at the expected version that accounts for it, and the commit is refused before anything is written | `FetchLatestComplianceBase` | `the_commit_refuses_a_stream_whose_expected_version_changed_after_the_call` (PF), M's `commit_refuses_a_stream_whose_expected_version_changed_after_the_call` (its `AppendWithExpectedVersion` row) |
| `project_latest_for_commit_called_again_after_the_expected_version_changed_lets_the_commit_through`: the same writer in between, then a second call at the new versions | `FetchLatestComplianceBase` | `calling_again_after_the_expected_version_changed_lets_the_commit_through` (MP) |
| `project_latest_for_commit_then_appending_without_moving_the_expected_version_still_commits` | `FetchLatestComplianceBase` | M's `appending_to_the_guarded_stream_after_the_call_still_commits`, F's `appending_without_moving_the_expected_version_still_commits` |
| `project_latest_for_commit_is_forgotten_when_the_pending_changes_are_ejected`: after another writer moves the stream, a fresh `FetchForWriting` in the same session commits | `FetchLatestComplianceBase` | `ejecting_the_pending_changes_forgets_the_call` (MPF), in Marten's shape |
| `project_latest_for_commit_equals_the_snapshot_the_daemon_builds` | `AsyncFetchLatestComplianceBase` | M's `async_snapshot_built_by_the_daemon_equals_the_returned_aggregate`, F's `an_async_snapshot_built_by_the_daemon_equals_the_returned_aggregate` |

**Where the copies differ, and what the facts do about it.**

- *Appending after the call.* Marten's `appending_to_the_guarded_stream_after_the_call_still_commits` and Fisher's
  `appending_without_moving_the_expected_version_still_commits` are the same rule: an event appended through the same
  write handle after the call is not covered by it, does not change the expected version, and is numbered after the
  covered ones at commit. One fact.
- *An append with no expected version.* Polecat says the version "is not known", Fisher says "no expected version",
  Marten's message reads like Polecat's. All three refuse with an `InvalidOperationException` that names
  `FetchForWriting()` and leave the pending event alone, so the fact asserts that and no more of the wording.
- *The commit refusal.* Marten throws its own `InvalidStreamOperationException` ("... `ProjectLatestForCommit()`
  again"), Polecat and Fisher an `InvalidOperationException` ("... after `ProjectLatestForCommit()`"). The fact accepts
  any exception that names `ProjectLatestForCommit()`. Fisher's copy changes the expected version without another
  writer, which the commit would refuse anyway; the fact uses Polecat's shape, with a writer in between, where only the
  pin stops the commit.
- *The writer in between appends with an expected version* (marten#6507). Without one, Marten's Quick append modes
  hand its inline projection the event at version 0, which is documented Marten behaviour. The stored snapshot would
  then disagree with the stream about that writer's event, and the second-call fact would fail for a reason it is not
  about.
- *Ejecting.* Polecat's and Fisher's copies append again at the same expected version, which would pass with the pin
  left behind; the fact uses Marten's, which moves the stream first.
- *Without pending events.* Fisher compares with `ProjectLatest`, Marten and Polecat with `FetchLatest`; the fact
  checks both.
- *Clocks.* Marten drives a `FakeTimeProvider`, Fisher a manual clock, Polecat waits. No shared seam sets the store's
  clock, so the facts wait 50 ms where a store that stamped again would show a different timestamp.

**Left with the stores**, because only one or two have them or they read the store's own storage: Marten's append mode
rows (Quick refused, `QuickWithServerTimestamps`), `metadata_set_on_a_pending_event_is_kept` (Npgsql's timestamp
rounding), `starting_a_stream_whose_id_already_exists`, `global_aggregate_through_a_for_tenant_session`,
`strong_typed_id_aggregate`, `a_session_that_never_called_is_free_to_fetch_for_writing_again`,
`a_refused_commit_sends_nothing_to_the_database`, `retrying_on_the_same_session_after_a_failed_commit` and the other
`GuardChange` rows (`FetchForWriting` again, `AppendOptimistic`, `AppendExclusive`); Marten's and Polecat's
`refuses_a_natural_key_without_touching_the_pending_events` (Fisher has no such test, and a natural-key overload is not
on every store); Marten's and Polecat's `for_tenant_session_on_a_conjoined_store` (the FetchLatest cells are not
conjoined; candidates for `ConjoinedEventTenancyCompliance` later); Polecat's identity-map rows of the agreement theory
(they could follow on the identity-map axis).

**To opt in**, `SupportsProjectLatestForCommit` (default false) and two hooks, both throwing by default:

- `ProjectLatestForCommitAsync<T>(session, streamId, token)`: the store's
  `session.Events.ProjectLatestForCommit<T>(id, token)`, the `Guid` overload on a Guid-keyed store and the `string`
  one on a string-keyed store.
- `EjectAllPendingChanges(session)`: the session's `EjectAllPendingChanges()`.

The reference store implements both (`InMemoryEventOperations.ProjectLatestForCommit`, numbering ahead with the shared
`ClientSideAppendPlanner`, and `InMemoryDocumentSession.EjectAllPendingChanges`), so every fact runs there.

### Patching, identities and hierarchies (jasperfx#1474, jasperfx#1471)

Under the rule that a test duplicated across Marten, Polecat and Fisher belongs here, four document suites came in
from the stores' own test projects. Each fact names the store test it was ported from.

| Suite | Gate | What a fixture supplies |
|---|---|---|
| `PatchingCompliance` | `SupportsPatching`; the element-predicate overloads also need `SupportsPatchingByElementPredicate`; the remove-from-an-absent-member facts also need `PatchRemoveLeavesAnAbsentMemberAbsent` (jasperfx#1498); the remove-by-predicate `RemoveFirst` fact also needs `PatchRemoveByPredicateHonoursRemoveAction` (marten#6406); the two union facts (.NET 11 only) also need `SupportsUnionTypes` (jasperfx#1529) | `Patch<T>(session, id)` and `PatchWhere<T>(session, filter)`, the store's own `session.Patch<T>(...)`; `StoredMemberName` when the store's JSON is not cased as the C# member |
| `StrongTypedDocumentIdCompliance` | `SupportsStrongTypedNumericAndStringIds` | replay `ValueTypes`; `DocumentIdTypeMismatchExceptionType` for the refusal facts |
| `DocumentIdentityAssignmentCompliance` | none for `Guid`; `SupportsNumericIdentityAssignment` for `int` / `long` | nothing |
| `DocumentHierarchyCompliance` | `SupportsDocumentHierarchies` | replay `SubClasses` |

Patching is pinned through the shared `IPatchExpression<T>`, which all three stores already return. The patching
suite is a .NET-syntax suite in the way a LINQ one would be: a port on another platform reads it as the behavioural
reference for its own patch API, not as something it runs. `DocumentIdTypeMismatchExceptionType` follows
`ComplianceExceptionKind`'s reasoning: a store names the type it throws, and a store that names none skips the facts
asserting it rather than passing them loosely. Insert and update semantics are `DocumentWriteContractCompliance`'s
(jasperfx#1469).
`SoftDeleteCompliance`, `DocumentConjoinedTenancyCompliance` and `DocumentHierarchyCompliance` also gained facts for
an implicit filter wrapping an OR predicate (Marten's `Bug_854` and `Bug_997`).

`DocumentHierarchyCompliance.an_identity_session_forgets_a_deleted_root_type_document`, a theory over deleting by
document and by id (jasperfx#1562), ports Marten's `persist_and_delete_top` and `persist_and_delete_top_2`: a root-type
document deleted in an identity session is gone from that session's own map. It needs `SupportsIdentityMapSessions`
as well as `SupportsDocumentHierarchies`, like the sub-class twin `an_identity_session_forgets_a_deleted_subclass`.

### C# union types (jasperfx#1529)

A C# union is stored as its bare active case, as System.Text.Json writes it, in documents and in the event stream. All
three stores support unions in documents, LINQ, patching and events; these facts replace their local copies. They are
facts in existing suites, not a suite of their own, so `ComplianceSuiteInventory` does not ask for a new enrolment.

**Target frameworks.** C# unions exist only on .NET 11. Every file holding a union type or a union fact
(`ComplianceUnions.cs`, `EventAppendCompliance.Unions.cs`, `LinqWhereCompliance.Unions.cs`,
`PatchingCompliance.Unions.cs`) is wrapped in `#if NET11_0_OR_GREATER`, so a consumer's net9.0 or net10.0 build compiles
none of it and runs none of it. The flags and the hook are declared on every target, so a fixture sets them from one
source file. The unions are hand-written (`[Union]` structs implementing `IUnion`, one constructor per case) rather than
declared with the C# 15 `union` keyword, because these sources compile at the package's C# 13 floor, where the keyword
does not parse. JasperFx, the aggregate source generator, System.Text.Json and the stores' LINQ treat the two the same.
Every query and every fold reaches the case through the union's `Value`: C# refuses a union pattern in an expression
tree, and C# 13 has no union patterns.

| Flag (default) | Fixture | Hook |
|---|---|---|
| `SupportsUnionTypes` (false) | `EventStoreComplianceFixture` | none |
| `SupportsUnionTypes` (false) | `DocumentStorageComplianceFixture` | none |
| `SupportsOverwritingStoredJson` (false) | `DocumentStorageComplianceFixture` | `OverwriteStoredJsonAsync<T>(id, json)`: replace a stored document's JSON body, as an earlier version of the application wrote it (an `UPDATE` of the data column); member names already follow `StoredMemberName` |

Facts, each naming its sources:

- `EventAppendCompliance` (`SupportsUnionTypes`): `an_appended_union_is_stored_as_its_active_case`,
  `appending_a_union_to_an_existing_stream_unwraps_it_too`, `an_apply_over_the_union_folds_live_and_inline` (live and
  an inline snapshot), `registering_a_union_registers_its_cases` (a store configured with only the union reads every case
  back under the case's name; the stores' own copies read their list of known event types, which is not on a shared
  contract) and `a_default_union_is_refused_on_append` (`InvalidOperationException`, at the append or at the commit;
  nothing is written).
- `LinqWhereCompliance` (`SupportsUnionTypes`): `a_document_with_a_union_member_round_trips` (an object case, two
  primitive cases, the default union and a nullable union), `a_type_test_finds_the_documents_holding_that_case`,
  `the_default_union_is_a_null_test`, `a_case_member_is_compared_and_matches_only_while_the_union_holds_that_case`,
  `a_case_member_is_ordered_and_selected`, `a_primitive_case_is_compared_through_its_cast`,
  `a_nullable_union_member_is_tested_through_its_value`, `one_case_whose_shape_contains_the_other_is_told_apart_by_what_it_lacks`
  and `rows_stored_before_a_case_gained_a_property_are_still_that_case` (also `SupportsOverwritingStoredJson`;
  marten#6329, polecat#1235). Four refusals, also behind `RefusesUntranslatableLinqExpressions`, assert only that the
  query is refused with `BadLinqExpressionException`, never a store's wording:
  `a_type_test_for_a_type_that_is_not_a_case_is_refused`, `a_type_test_between_two_primitive_cases_of_one_json_kind_is_refused`,
  `the_union_compared_to_a_value_is_refused` and `ordering_by_the_whole_union_is_refused`.
- `PatchingCompliance` (`SupportsPatching` and `SupportsUnionTypes`): `patching_through_the_value_of_a_union_is_refused_and_nothing_is_written`
  (polecat#1234) and `patching_the_whole_union_member_writes_the_new_case`.

The union facts run on a configuration of their own (`compliance_linq_unions`, `compliance_patching_unions`,
`compliance_event_append_unions`), so a store that leaves the flag off never maps a union member. A guarded expression
(`x.Tender.Value is Card && ((Card)x.Tender.Value).Last4 == "1234"`) answers the same in SQL and in LINQ to Objects, so
every store runs it. The unguarded cast the stores' own tests pin, `((Card)x.Tender.Value).Last4 == "1234"`, reads the
member only while the union holds that case in SQL and would throw in C#, so those halves, and the nullable-union fact,
run only on a store that claims `RefusesUntranslatableLinqExpressions`. So does the fact over two object cases whose
shapes overlap: System.Text.Json writes that union and cannot read it back (its structural classifier refuses a case
another case shadows), so the fact only selects names, and a store that copies documents through JSON cannot hold one.
The case-evolution fact's union has two distinguishable cases and carries the structural classifier, so it loads.

**Left with the stores:** SQL text (Fisher's `the_sql_carries_the_json_type_test`, the `ToSql` halves of the
case-evolution tests), serializer configuration (Marten's Newtonsoft refusal and round trips, casing theories, the case
shapes taken from the serializer options and Polecat's `nativeJson` variants), concurrency (Marten's `Bug_6292`), and the
refusals only one store makes or words differently (a union inside a child collection predicate, a nested union case, a
member read off `Value` with no cast, an object case compared whole, object cases differing only by an omittable
property). The in-memory reference store runs every union fact but the refusals, the unguarded casts, the overlapping
cases and patching.

### Masking archived events (jasperfx#1534)

`EventDataMaskingCompliance` gained the rest of Marten's and Polecat's `masking_archived_events`, behind the existing
`SupportsMaskingArchivedEvents`: the stream overloads with a filter and by string key reach an archived stream;
`IsArchived` in an `IncludeEvents` filter can select the archived events alone, one subject's archived events, or rule
them out; a live stream is still masked; the mask survives `UnArchiveStream` (also gated by `SupportsUnarchiveStream`);
and `ForTenant` limits the pass to that tenant's archived stream (also gated by `SupportsConjoinedEventTenancy`). The
stores' copies read the stored row back with SQL; here the rule records what it was handed, as the two earlier archived
facts do, because a plain read is what cannot see an archived event. Masking under archive partitioning, skipped
events and Marten's refusal of a stream named with the wrong identity type stay with the stores. Fisher's masking runs
on the shared `EventDataMaskingBase` with its own archived reads and already sets the flag, so it runs these facts on
its next package update.

### The parked-identities and high-water health checks (jasperfx#1532)

`ProjectionLagHealthCheck` moved here with jasperfx#1359; its two siblings, which each store still kept its own copy of,
followed with jasperfx#1532. Their facts are in `ProjectionLagHealthCheckCompliance` rather than in suites of their own,
so a store taking the package finds no new suite to enroll, and each half has its own flag and fixture hook:

| Flag (default **false**) | Hook | What the facts pin |
| --- | --- | --- |
| `SupportsParkedIdentityHealthCheck` (also needs `SupportsParkedIdentities`) | `ParkedIdentityHealthCheckRegistration()` | Healthy with nothing parked (`ParkedIdentityHealthCheck.NothingParked`); Degraded while an identity is parked, the description naming the projection, the tenant count and the identity, and `Data[projection]` the listed identities; Healthy again once it is discarded; at most ten identities listed per projection, "and 2 more" for the rest; Unhealthy, "Paused at the parking cap: {shard}.", once a shard pauses at `MaxParkedIdentitiesPerShard` |
| `SupportsHighWaterMarkHealthCheck` | `HighWaterMarkHealthCheckRegistration(HighWaterMarkHealthSettings)` | Healthy before the daemon has written a mark, and while the mark keeps up; with the mark frozen (the daemon stopped after it caught up) and events appended past it: the first probe only starts the clock, Unhealthy once it has sat still for `StaleThreshold`, never within `MinimumGap`, a mark that moved starts the clock again, and each registration keeps its own `HighWaterMarkTracker` |

The hooks build the registration the way the store's own `Add*ParkedIdentitiesHealthCheck` / `Add*HighWaterHealthCheck`
does, normally by calling `ParkedIdentityHealthCheck.CreateRegistration<TStore>` and
`HighWaterMarkHealthCheck.CreateRegistration<TStore>`, and the registration's name starts with the shared default name
(`ParkedIdentitiesHealthCheck`, `HighWaterHealthCheck`). The suite runs the factory over a service provider that
answers `TimeProvider` with the suite's clock, any type the store implements with the store, and `IProjectionDaemon`
with the daemon the fact started. The last is for a store whose progression does not carry a shard's failure, as the
in-memory store's does not, so its check reads the running agents to see a shard paused at the cap; a store that
persists the failure columns ignores it.

The parking-cap fact waits until the cap is recorded where the store's check reads it, not just for the shard's
`Paused` status (jasperfx#1564). With `IEventStore.ExtendedProgressionEnabled` that is the progression row, which the
`ExtendedProgressionWriter` writes in the background after the agent pauses. Without it, it is the running agent's
`Failure`, which the agent sets before its status. Waiting on the status alone raced in Marten's CI: the probe read
Degraded before the row carried `ParkedLimitReached`.

The high-water facts judge the store-global mark by the sequence gap, the one signal every store has. A store that
judges by a poll time its agent re-stamps every cycle (Fisher's `HighWaterLivenessInterval`, Marten's per-tenant rows)
runs them with that signal off. Left with each store: how it reads its own high-water rows, Marten's database filters
and `ExternallyManaged` opt-in (both feed the shared check as its `databases` and `scope` inputs), the registration API
itself (names, tags, overloads), and natural keys in the parked listing, which JasperFx's unit tests of
`ParkedIdentityHealthCheck` cover. The auto-restart through the coordinator (`HighWaterMarkTracker.TryRestartAsync`,
once per window, concurrent probes restart once) is covered by JasperFx's unit tests, since the facts' daemon is not a
coordinator's. The in-memory store runs every fact.

### Document foreign keys and database-per-tenant tenancy (jasperfx#1488)

| Suite | Gate | What a fixture supplies |
|---|---|---|
| `DocumentForeignKeyCompliance` | `SupportsDocumentForeignKeys`; `SupportsForeignKeyOnIdentity` for the key on a document's own id; `SupportsDocumentHierarchies` for the hierarchy fact; `SupportsExternalTableForeignKeys` for the external-table facts | replay `ForeignKeys` (with the cascade flag) and `ExternalForeignKeys` (create each external table, one integer key column, before the store builds its own); `ForeignKeyViolationExceptionType`; `InsertExternalRowsAsync` |
| `MultiDatabaseTenancyCompliance` | `SupportsMultipleDatabases`; `SupportsQueryAcrossAllDatabases` for the query-across facts; `SupportsReadYourWrites` (and `SupportsAsyncDaemon`) for the position facts | replay `TenantDatabases` and `DatabaseForTenantAsync`, as for the explorer arms; `QueryAcrossAllDatabasesAsync`, forwarding to the store's `Advanced.QueryAcrossAllDatabasesAsync`; for the conjoined facts (`SupportsQueryAcrossConjoinedTenants`), honour `AllDocumentsConjoined` and implement `QueryAllTenantsAcrossDatabasesAsync` and `QueryTenantsAcrossDatabasesAsync` |

The foreign key suite pins three things: a write that would break a key is refused at `SaveChangesAsync`, the store
orders one unit of work's inserts and deletes so a valid change set never trips a key whatever order the session got
them in, and deleting a referenced document is refused by default and cascades when the key says so. The DDL (names,
the index on the column, re-applying), cycle detection and keys on a custom identity member stay with the stores.

The tenancy suite asks for five databases of its own (`MultiDatabaseTenancyCompliance.DatabaseNames`), so it never
shares one with the explorer arms; a consumer that wants them dropped after a run reads the names from there. Which
database a tenant resolves to, that a tenant's documents and events land only there, that a session naming no tenant
is refused, read-your-writes positions per database, and one query run across every database are in. Master-table
tenancy is the `MasterTableTenancyAxis` (jasperfx#1562): a fixture that declares `SupportsMasterTableTenancy` replays
`ComplianceStoreConfig.TenantDatabasesThroughAMasterTable` by registering each database in the store's master table
(Marten's `MultiTenantedDatabasesWithMasterDatabaseTable`), and enrolls `MultiDatabaseTenancyCompliance` again over a
fixture subclass with the axis on. That replaces Marten's `read_your_writes_per_database`, which ran the three
read-your-writes facts under a master table. How else a store provisions a tenant's database (single-server tenancy,
a custom tenancy) is configuration the store-neutral config cannot describe, and stays out. So does `hilo_set_floor_never_steps_back`, which all three stores
keep under that name: it holds a store's own hilo sequence subclass between reserving a block and installing it, and
the shared half of it already lives in `Weasel.Core.Tests` against `HiloSequenceBase`, which this package cannot
reference.

**One query over every tenant (jasperfx#1534).** The query-across facts above put one tenant in each database, so
they cannot tell "reads the database" from "reads every tenant in it". The conjoined facts reconfigure with two
tenants sharing one database and a third alone in another, every document (`ComplianceStoreConfig.AllDocumentsConjoined`,
the stores' `Policies.AllDocumentsAreMultiTenanted()`) and event conjoined, and pin what Marten, Polecat and Fisher each
kept in `query_across_all_databases`: a plain query reads every tenant once per database; named tenants are read
alone even when they share a database with others, through LINQ, `LoadAsync`, `LoadManyAsync` and `FetchStreamAsync`;
`AnyTenant` and `TenantIsOneOf` still apply inside the query; load by id, `CheckExistsAsync`, `FetchStreamAsync` and
`AggregateStreamAsync` read every tenant and keep each event's own tenant; and a session opened for one tenant
afterwards still reads only that tenant. They are gated by `SupportsQueryAcrossConjoinedTenants` (default **false**).
The two escapes are seams, `QueryAllTenantsAcrossDatabasesAsync` and `QueryTenantsAcrossDatabasesAsync`, for the reason
the document suite's `QueryAllTenantsAsync` is one: Marten writes `Where(x => x.AnyTenant())`, Polecat and Fisher
`Query<T>().AnyTenant()`. The raw-event LINQ reads the stores' copies also make (`QueryAllRawEvents`,
`QueryRawEventDataOnly`), compiled queries and Fisher's `ForTenant` scope stay with the stores: none is on a shared
contract.

### Compaction and async shards that are behind (jasperfx#1528)

Compacting deletes the events below the `Compacted<T>`, so an async multi-stream projection, another aggregate's
projection of the stream or a subscription that had not reached them would never see them (marten#6050). Five facts in
`StreamCompactingCompliance`, lifted from the near copies in all three stores, pin the guard: refused while an async
projection and a subscription are behind (the message names both shards and says "Nothing was compacted", and nothing
is), refused while only a subscription is behind, allowed once every shard has caught up (the shards then go on without
counting anything twice), not blocked by the compacted aggregate's own async projection, which fast-forwards over the
snapshot, and still blocked by another aggregate's.

They are gated by `SupportsCompactionGuardForAsyncShards` (default **false**) and `SupportsStreamCompacting`, and need
the registrar's `Subscribe` and a daemon the fixture can start, because each fact catches the shards up between the
appends and the compaction. The multi-stream projection is `ComplianceShardTallyProjection`, on the
`ComplianceMultiStreamProjectionBase` alias every consumer already declares, so no new alias or partial is needed. The
open high water skip half (`stream_compacting_and_open_high_water_skips`) stays with Marten and Polecat: it depends on
their skipped-range ledger, and Fisher has no equivalent.

### A string-keyed stream that folds to nothing (jasperfx#1562)

`StreamCompactingCompliance.a_string_keyed_stream_folding_to_nothing_keeps_every_event` is the string-keyed half of
`a_stream_folding_to_nothing_keeps_every_event`, ported from Marten's
`stream_compacting_safety.a_string_stream_folding_to_null_keeps_every_event`. A string-keyed stream whose aggregate
(`ComplianceStringClosableMeter`) deletes itself is compacted, and every event stays, with no compacted version. It
builds its own store (`compliance_compacting_closable_string`), because stream identity is a store setting. No new flag:
it runs wherever the suite does.

### Binary documents, extended (jasperfx#1522)

`BinaryDocumentCompliance` gained the binary-document tests all three stores carried as near copies. Every fact
observes the payload through the document, never through a column, so each store keeps its storage tests (the
column's name and type, adding it by migration, the mapping's column list, the serializers' JSON, a metadata
projection's SQL, compiled queries).

| Fact | Gate | What a fixture supplies |
|---|---|---|
| `insert_update_and_store_all_write_the_payload`, `a_paged_query_carries_the_payload`, `linq_can_filter_on_whether_there_is_a_payload`, `works_with_a_string_identity` | `SupportsBinaryDocuments` only | nothing |
| `linq_refuses_to_compare_the_payload_to_anything_but_null` | `RefusesBinaryPayloadComparisons` | nothing. Polecat and Fisher flip it; Marten translates the comparison against its search-only `bytea` field, so it leaves it off |
| `batched_queries_carry_the_payload` | `SupportsBatchedDocumentQueries` | `CreateDocumentBatch(session)`, an `IComplianceDocumentBatch` forwarding to the store's own `session.CreateBatchQuery()` |
| `bulk_insert_writes_the_payload` (and the third-tenant half of the conjoined fact) | `SupportsBulkInsert` | `BulkInsertAsync(documents, overwriteExisting, tenantId, token)`, forwarding to the store's own bulk insert, `BulkInsertMode.OverwriteExisting` when asked |
| `patching_leaves_the_payload_alone` | `SupportsPatching` | `Patch<T>(session, id)`, as for `PatchingCompliance` |
| `identity_map_returns_the_same_instance_with_the_payload` | `SupportsIdentityMapSessions` | `IdentitySession()`, the store's own |
| `dirty_tracking_saves_a_change_to_the_payload_alone`, `dirty_tracking_follows_the_payload_after_a_save` | `SupportsDirtyTrackedSessions` | `DirtyTrackedSession()`, the store's own |
| `dirty_tracking_writes_nothing_when_nothing_changed` | `SupportsDirtyTrackedSessions` and `SupportsOptimisticConcurrency` | as above; the fact reads the `IVersioned` version instead of a last-modified column |
| `include_carries_the_payload_of_the_included_document` | `SupportsInclude` | `QueryWithIncludeAsync<T, TIncluded>(session, idSource, callback, token)`, forwarding to `Query<T>().Include<TIncluded>(idSource, callback).ToListAsync()` |
| `soft_deleted_binary_documents_keep_their_payload` | `SupportsSoftDeleteOperators` | the soft-delete seam, as for `SoftDeleteCompliance` |
| `conjoined_tenancy_keeps_each_tenants_payload` | `SupportsConjoinedDocuments` | replay `ConjoinedDocuments`, as for the tenancy suite |
| `works_with_numeric_revisions` | `SupportsNumericRevisions` | nothing |
| `works_with_optimistic_concurrency` | `SupportsOptimisticConcurrency` | replay `OptimisticConcurrencyTypes` |

`DocumentHierarchyCompliance` gained the two hierarchy facts, gated on `SupportsDocumentHierarchies` and
`SupportsBinaryDocuments`: the payload round trips through the root and the sub-class, and a binary sub-class under a
root that is not binary is refused. The stores refuse that at different moments (building the store, or resolving the
root's storage) and with different exception types, so the fact accepts any of those moments and reads the message,
which must name the sub-class and `IBinaryDocument`.

The six new flags (`RefusesBinaryPayloadComparisons`, `SupportsBatchedDocumentQueries`, `SupportsBulkInsert`,
`SupportsIdentityMapSessions`, `SupportsDirtyTrackedSessions`, `SupportsInclude`) default to false and their hooks
throw, so a store that takes the package stays green and opts in one feature at a time. None of the hooks is
binary-specific; a later suite that needs batches, bulk inserts or tracked sessions reuses them. The facts each feature
gates use their own document type and configuration, so a store without the feature never declares it. The in-memory
reference store runs the batch and bulk-insert facts; it has no identity map, dirty tracking, Include or patching.

### `DeleteEvent<T>()` with an explicit `Evolve` (jasperfx#1536)

**Behavior change.** With an explicit `Evolve` or `EvolveAsync`, a `DeleteEvent<T>()` event now drops the document at
that event, and the events after it in the same batch fold from nothing. If they create the document again, it is
stored. Before, one delete event anywhere in a batch deleted the document (or did nothing when there was none) and the
events behind it were ignored. That was not what conventional methods do, and it meant one save and two saves gave
different answers. Conventional methods are unchanged: the generated `DetermineAction` already folds in order.

What is the same as before:

- A batch with no delete event folds as it always did.
- A batch whose last delete event is followed by nothing, or only by an `Archived` marker, still deletes, or does
  nothing when there was no document. The snapshot handed back with that `Delete` is still the one the batch started
  with.
- The delete event itself is never handed to `Evolve`. Nor is anything ahead of the last delete, since it cannot change
  the outcome.

Two facts in `MultiStreamProjectionCompliance` pin the inline side, both ungated:

- `an_explicit_evolve_creates_the_document_again_after_a_delete_event_in_one_save_or_two`
- `an_explicit_evolve_still_deletes_when_the_delete_event_comes_last`

They use `ComplianceExplicitEvolveDepartmentProjection`, an inline multi-stream projection on the
`ComplianceMultiStreamProjectionBase` alias every consumer already declares. It is deliberately not partial, so no
generated dispatcher is involved. The path they cover lives entirely in JasperFx.Events: no store has its own copy, so
a store needs no flag and no hook, and runs both facts on its next package update.

**The async daemon folds in order too.** `AggregationRunner.ApplyChangesAsync` and the per-identity rebuild's fold used
to delete a document whenever its slice held a delete event, before the projection saw anything, for the explicit and
the conventional form alike. So an async projection deleted the document when a delete event and a later recreating
event landed in one page, and kept it when they landed in two. Now, when anything other than an `Archived` marker
follows the last delete event in a slice, the daemon asks the projection, which folds in order as above. Only a
verdict that ends with a document (`Store` or `UnDeleteAndStore`) takes the slice down the ordinary write path. In
every other case, including a delete that comes last, the delete short-circuit runs exactly as before, with its stream
archiving, side effects, cache eviction and `ProjectionDeleted` fan-out to composite stages unchanged.

**An explicit `Evolve` now loads every event in the async daemon.** The event types an aggregation projection reports
are each store's async loader allow list, and an empty list means every event. An explicit `Evolve`, `EvolveAsync` or
`DetermineAction` handles every event, so its list is empty, but `DeleteEvent<T>()` and `TransformsEvent<T>()` were
concatenated onto it, which narrowed the loader to exactly those types. An async projection of that kind loaded the
delete events and nothing else, so it never built a document. Inline was not affected, because it applies no loader
filter. Those registrations now only extend an allow list that already exists, from `IncludeType<T>()` or the
aggregate's own methods; with none, the list stays empty.

One more fact covers both, gated only by the existing `SupportsAsyncDaemon`:

- `the_async_daemon_creates_the_document_again_after_a_delete_event_in_the_same_page`, which also rebuilds the
  projection and checks the result again.

## The duplication rule (jasperfx#1465)

Decided by the Critter Stack owner on 2026-12-21: **any test that is logically duplicated in Marten,
Polecat and Fisher is a candidate to move up to the compliance tests.** Where a test is in fact
maintained in more than one store, kept in step by hand, the shared suite is its home, and the store
copies are deleted once the store enrolls the suite. That replaces the older position that general
LINQ and patching were out of shared scope permanently: in practice both were kept in step across the
three stores by hand (about 400 Marten LINQ tests have parity copies in Polecat or Fisher, following
Marten issue numbers one for one, and `patching_api` has counterparts in both sibling stores), which is
exactly the duplication a shared suite removes.

What still does **not** belong here:

* Behaviour that exists in only one store. A test with no counterpart elsewhere stays with its product.
* Storage internals: table layout, DDL and schema migration, table partitioning, node distribution /
  HotCold, high-water detection internals. If a behaviour only makes sense in terms of one engine's
  storage, it belongs in that product's own test suite.
* Anything a store cannot reach through the shared interfaces or a small, documented fixture seam.
  Where a shared suite needs a seam, the seam is part of the change, and it defaults off.

**The suites are also the specification for the Kotlin/JVM port** (JasperFx/CritterStackOnTheJVM,
`CritterStack.*`). The one exception is automatic dirty checking for documents, which the JVM port will
not support, so keep dirty-tracking facts separable from identity-map and pending-change facts. A suite
tied to .NET query syntax (a LINQ suite, a patching suite written as expressions) needs a JVM-side
translation rather than a port, and says so in its remarks.

Tests that are duplicated but are .NET integration features rather than store behaviour (ASP.NET Core
streaming, ETags and health checks, EF Core projections, pgvector projections) live in a separate .NET
integration compliance package (jasperfx#1475) rather than here, so these suites stay close to pure
store behaviour and to what the JVM port adopts.

## Daemon tests that stay with each store (jasperfx#1482)

jasperfx#1470 and jasperfx#1482 moved the daemon contract tests the stores duplicate into
`ExtendedProgressionCompliance`, `HighWaterAdvanceCompliance`, `ReadYourWritesCompliance`,
`TransientBatchBuildCompliance`, `MultiDatabaseDaemonCompliance`, `DaemonErrorHandlingCompliance` and two
coordinator facts in `ProjectionCoordinatorCompliance`. These stay in the stores on purpose:

* **`late_events_in_skipped_ranges` and `high_water_skip_retention`** (Marten and Polecat). They test the
  high water detector's skip ledger and late-event ledger: which ranges it skipped, how long it keeps them,
  and how it probes them for events that committed late. There is no shared surface for either ledger, or for
  the options that drive them (the stale-sequence threshold, the skip retention and the probe), and each store
  keeps its ledger in its own tables. A shared port could only assert storage internals, which the duplication
  rule leaves with the store. Should a ledger reach the shared contract (for example a read of skipped ranges
  on `IEventDatabase`), the facts that read it can move up then.
* **The coordinator's distributor and locks.** Which `IProjectionDistributor` a mode picks (Marten's
  `service_registrations`, Polecat's `solo_takes_no_locks_and_hot_cold_does` and
  `master_table_tenancy_gets_the_multi_database_distributor`), a coordinator built directly in `Disabled` mode,
  and how promptly a stopped or disposed host gives its advisory lock or app lock back (Marten's
  `Bug_4874`, `Bug_4915` and `Bug_5567`, Polecat's `coordinator_disposal_tests`) read each store's own
  coordinator type and its database's lock tables. Fisher has no distributor and refuses `HotCold`.
* **Marten's own daemon pipeline API.** `ConfigureDaemonPolly`, `daemon_batch_pipeline_defaults` and the
  event projection that fails from projection code in `transient_batch_build_failures` test Marten's options,
  not the daemon contract. So does Marten's fake-daemon check of `ExplicitProjectionCoordinator` in
  `Bug_5842`.
* **Event loaders called directly.** Polecat's `event_loader_resiliency_tests` and Fisher's
  `daemon_event_loading` call the store's `IEventLoader` with hand-built requests. The behaviour they pin
  is in `DaemonErrorHandlingCompliance`, through the daemon; the loader requests stay with the store.

jasperfx#1493 gave the rest of the duplicated daemon tests their seams: the coordinator host's options
(daemon modes, a second `HotCold` node, the daemon registered twice, sessions on the ancillary store, a
paused shard restarted; see "The host's options" above), `ComplianceSubscription.StartsFromPresent` and
`Fails` for the from-present subscription that fails before its first commit,
`CreatePermanentDatabaseException` for a permanent native database error from projection code (the transient
half was already `CreateTransientBatchBuildException`, from jasperfx#1482), the failure's lifecycle and the
parked count read back through `AllProjectionProgress`, which needed no seam, and `LoggerProvider` with
`SupportsCoordinatorHostLogging` for what a daemon logs through the host. These stay with each store:

* **The failure columns themselves.** Marten's `Bug_5048_shard_failure_progression_columns` and Polecat's
  `shard_failure_progression_columns_tests` also read the progression row's failure columns directly: the
  category stored as the enum's name rather than its ordinal, and every column nulled by a start. That is how
  each store lays its row out; `ExtendedProgressionCompliance` pins what a poller reads back.
* **A real failing statement.** Marten's `database_errors_in_projection_code` provokes a real 42703 through its
  own command path from an `EventProjection`, and checks the `PostgresException` is reachable from what the
  daemon reports. The shared fact throws the driver's exception from a snapshot's `Apply()`, so the command
  path and the exception graph stay with the store.
* **Registration details.** Which service types and options a registration produces (Marten's
  `daemon_mode_externally_managed` reading its own `IProjectionCoordinator` and `AsyncMode`, Polecat's
  `the_mode_lands_on_the_marked_store_and_not_on_the_default_one`) are each product's own API. The shared
  facts pin what the host does with them.
* **Master-table tenancy at runtime.** Polecat's `coordinator_master_table_tenancy_tests` and its Marten and
  Fisher counterparts add, disable, enable and remove tenants in a master table while hosts run, on this node
  and on another. Sharing them needs a coordinator host over master-table tenancy, a fixture seam that
  provisions a database per tenant on demand, and an agreed way to reach the store's
  `IDynamicTenantSource<T>` from the host. Each of those is a design decision, so it waits for one.
* **What a store logs on its own.** Polecat's and Fisher's `daemon_logging` share two facts with
  `ProjectionCoordinatorCompliance`: the hosted daemon, and a daemon built through
  `BuildProjectionDaemonAsync(DatabaseId)`, log a park and the `ParkedLimitReachedException` through the host's
  `ILoggerFactory`. The rest stays with each store: the identity access line each store writes when it builds a
  daemon (worded differently in each), the daemon's logger category (each store's own daemon type), a daemon
  handed its own logger through the store's `BuildProjectionDaemonAsync(logger:)` overload, and a store built
  without a container having no logger factory (`Options.LogFactory`, `DefaultDaemonLogger()`). Those read each
  product's own API and messages.
* **Default error policies.** Marten's `error_handling_defaults`, Polecat's `polecat_6_default_tests` and
  Fisher's `restore_v1_defaults` read each product's defaults and its `RestoreVxDefaults()` switch, which are
  product configuration. What the daemon does under each policy is `DaemonErrorHandlingCompliance`,
  `ParkedIdentityCompliance` and `DeadLetterCompliance`.

## The shared LINQ suites (jasperfx#1473)

The `Linq*Compliance` suites are the LINQ tests the three stores kept in step by hand, moved up under the
duplication rule. Membership is decided by duplication, not by operator coverage:

* a fact moves up only if at least two of the three stores already tested the behaviour, and each fact names its
  sources in a `// Ported from:` comment;
* SQL-shape and expression-parsing tests, PostgreSQL-only operators (full text, JSONB containment, jsonpath) and
  store-only APIs (`Include`, `Stats`, paged lists, compiled queries, raw JSON, the `IsOneOf`/`In`/`IsEmpty` markers)
  stay in each store;
* where the stores answer differently, the fact pins the answer two of them share and a capability flag on the fixture
  lets the third excuse itself, with the reason recorded on the flag (`DocumentStorageComplianceFixture.Linq.cs`):
  string case (`SupportsCaseSensitiveStringComparison`), `!=` against null (`LinqFollowsCSharpNullSemantics`), child
  collection operators, `Last`, repeated paging, `DistinctBy`, operators after a projection, and so on.

The terminators the document contract does not carry (`FirstAsync`, `SingleAsync`, `SumAsync`, ...) reach the store
through `DocumentStorageComplianceFixture.LinqTerminators`, a `ComplianceLinqTerminators` the store implements by
forwarding to its own extension methods. Many facts use LINQ to Objects as the oracle, as the stores' own ports did; the
in-memory reference store answers through LINQ to Objects, so it runs every non-refusal fact. For the JVM port these
suites need a translation into its property-path DSL rather than a port: they are the behavioural reference.

`LinqWhereCompliance` also holds the LINQ facts over a C# union member, on .NET 11 only and behind
`SupportsUnionTypes` (jasperfx#1529); see "C# union types" above.

A `Where` after an anonymous-type or object-initializer `Select`, nested anonymous projections included, and a
`Count(predicate)` / `Any(predicate)` after one (jasperfx#1490, marten#6389) sit behind `SupportsWhereAfterAnonymousSelect`:
Polecat and Marten 10.6 translate them, Fisher refuses them. One fact runs with no flag,
`a_where_after_a_projection_is_applied_or_refused_never_dropped`: a store may refuse such a query, but answering as though
the `Where` were not there (what Marten did before marten#6389) is a failure everywhere.

A join of a join (fisher#804) is refused by Marten and Polecat, and `a_join_of_a_join_is_refused` pins that. Fisher
translates chained joins on purpose, so `SupportsChainedJoins` (default `false`) turns the refusal into a skip and runs
`a_join_of_a_join_answers_every_joined_row` instead, which checks every joined row. The in-memory reference store claims it.

Three shapes Marten kept local tests for after marten#6412 (jasperfx#1562), each behind a flag that defaults to `false`
in `DocumentStorageComplianceFixture.Issue1562D.cs`:

* `SupportsAnonymousTypeGroupByProjections`: a `GroupBy` whose `Select` projects into an anonymous type, which Marten
  parses separately from a member-init class. `several_aggregates_over_one_group_into_an_anonymous_type`,
  `average_over_a_group_into_an_anonymous_type` and `long_count_over_a_group_into_an_anonymous_type` are the member-init
  facts again in that form (Marten's `group_by_operator`). Marten and Fisher project groups into anonymous types in their
  own tests; Polecat projects a count.
* `SupportsUnguardedReadsOfAnUnmatchedJoinSide`: a left or right join whose result selector reads the missing side
  with no null check, `(c, o) => new LinqJoinRow(c.Name, o!.Status, (decimal?)o.Amount)`, and reads null for it.
  `group_join_with_default_if_empty_reads_the_unmatched_side_without_a_null_check`,
  `left_join_reads_the_unmatched_side_without_a_null_check` and `right_join_reads_the_unmatched_side_without_a_null_check`
  are Marten's `group_join_operator` and `join_operators` rows, with Polecat's `Bug_1243` for the same rule. LINQ to
  Objects throws on that form, so the expected rows are written out and the in-memory store leaves the flag off.
* `SupportsChainedWheresOnAJoinedSource`: two `Where()`s chained on a join's inner source both apply.
  `two_wheres_chained_on_the_inner_source_of_an_inner_join`, Marten's
  `GroupJoin_inner_join_with_multiple_wheres_on_inner_source`.

### Indexing into document arrays (jasperfx#1523)

`LinqChildCollectionCompliance` carries the rest of the stores' indexing tests (Marten's
`Bug_5949_indexing_document_arrays.cs`, Polecat's `document_array_index_tests.cs`, Fisher's `document_array_indexes.cs`),
over a document of its own, `ComplianceIndexedDocument`, registered with the other LINQ documents: arrays and lists of
int, string, bool, double, enum, `DateTimeOffset` and `Guid` elements, jagged arrays, nested lists, three levels deep, and
arrays, lists and jagged arrays of a child record (`ComplianceIndexedChild`). The assertions were merged across the three
copies, not taken from one. Every fact checks against LINQ to Objects, with the index written as a literal and as a
captured local, in both directions where it orders.

Ungated facts:

| Fact | What it pins |
| --- | --- |
| `where_on_an_index_of_every_shape_matches_linq_to_objects` (18 cases) | `ElementAt()` on an array and a list, string array and list, double, bool (bare, negated, compared), nested lists, jagged strings, three deep, a member of an array-, list- and jagged-indexed child, two indexes compared, an index `||` another |
| `order_by_an_index_of_every_shape` (22 cases) | the same shapes as ordering keys, ascending and descending |
| `then_by_a_jagged_index_descending` | `ThenByDescending` over a jagged index |
| `select_an_index_of_every_shape` (12 cases) | the same shapes selected, and an indexed child selected whole |
| `select_an_indexed_row_of_a_jagged_array` | `x.Grid[1]`, compared as text |
| `select_indexes_into_an_anonymous_type`, `select_indexes_into_a_record` | indexes inside a projection |

Gated facts, each flag default `false` (or `Unstated`), in `DocumentStorageComplianceFixture.LinqIndexes.cs`:

| Flag | Fact | Who |
| --- | --- | --- |
| `SupportsIndexedEnumTimestampAndGuidElements` | `an_indexed_enum_timestamp_or_guid_element`: compared, timestamps ordered as instants, selected | Fisher tests enum and timestamp; Guid is in no store's copy. Marten and Polecat to check. The reference store claims it |
| `SupportsIndexingACollectionOfAnIndexedChild` | `an_index_into_a_collection_of_an_indexed_child`: `x.Children[0].Marks[0]` in `Where` and `Select` | Fisher only today. The reference store claims it |
| `ReadsAnIndexPastTheEndAsMissing` | `an_index_past_the_end_matches_nothing` | Marten, Polecat and Fisher. Not the reference store: LINQ to Objects throws `IndexOutOfRangeException` |
| `SelectsAnIndexPastTheEndAsDefault` | `selecting_an_index_past_the_end_reads_the_default` | Marten and Polecat. Fisher indexes a `Select` in .NET and throws as LINQ to Objects does |
| `MissingArrayElementsSort` (`ComplianceMissingValueOrder`: `Unstated`, `First`, `Last`) | `ordering_by_an_index_past_the_end_puts_the_missing_values_where_the_store_says`, also behind `ReadsAnIndexPastTheEndAsMissing` | Marten `Last` (PostgreSQL), Fisher `First` (SQLite), Polecat `First` (SQL Server, untested there until now) |
| `RefusesAnIndexComputedFromTheDocument` | `an_index_computed_from_the_document_is_refused`, also behind `RefusesUntranslatableLinqExpressions` | Fisher refuses `x.Values[x.Number]`. Marten and Polecat have no test of it |

**Null ordering is not settled by accident.** Missing elements sort last in Marten and first in Fisher, as their
databases sort NULL. Every ordering fact above except one orders only rows that have the element, and the one that
orders a row without it asks the fixture where the store says it goes.

Stays local: SQL-shape and index-usage tests (Fisher's `an_index_reads_as_a_json_path`), Fisher's refusal to index a
`byte[]` or a string (storage-specific: base64 and characters), and Fisher's keyset paging, `GroupBy` and `SelectMany`
over an index, which only it tests.

## What is deliberately out of scope

Storage layout and DDL, table partitioning, node distribution / HotCold, and high-water detection
internals. Tenant-partitioned events are the one partitioning that is in (jasperfx#1468): what a tenant sees,
its own sequence and its own projection progress are behaviour, and the shared contract already reports the mode
through `IEventStore.DistributesAgentsPerTenant`. The partitions, sequences and DDL behind it stay out. If a behavior only makes sense in terms of one engine's storage, it belongs in that
product's own test suite, not here.

internals, and behaviour only one store has. See the duplication rule above for what moves here.

`DocumentQueryCompliance` pins a closed **minimum translatable set** — `Where`, `Select`, `OrderBy` /
`OrderByDescending`, `ThenBy` / `ThenByDescending`, `Take`, `Skip`, `Distinct` — because a consumer
holding only an `IQueryable<T>` has no way to discover whether a store translates those or silently
does not. That set is closed by measurement (the operators `CritterWatch.Services` actually applies
to a `Query<T>()` chain), not open by principle. LINQ tests that the stores duplicate move up under
the duplication rule into suites of their own, marked as needing a JVM-side translation, rather than
growing this one.

`DocumentSearchCompliance` (jasperfx#842/#843) is the other apparent counter-example, and the line
it holds is different again. **It is not a relevance suite and must not become one.** How good a
store's ranking is depends on its tokenizer, its index parameters and whatever embedding model the
caller brought, none of which are shared — so nothing here asserts that a *better* match outranks a
worse one on text. What it pins is the handful of things a store-agnostic caller cannot discover for
itself: that nearest comes first, that the score is a **distance** (smaller is closer) on every
metric while a hybrid score is the opposite, that the store's own implicit predicates apply as they
do to `Query<T>()`, that a filter narrows *before* the limit, and that a wrong-length query vector is
refused rather than answered.

Every one of those was divergent somewhere when the suite was written, which is the argument for it:
fisher#285 ignored conjoined tenancy and the hierarchy filter outright, and neither Marten.PgVector
search had a soft-delete predicate where Polecat and Fisher both did. The suite is gated on
`SupportsVectorSearch` / `SupportsHybridSearch`, both default **false**, because
`IDocumentReadOperations.Search` carries a throwing default — a store that has not implemented search
compiles and throws, which is exactly what a capability gate is for.

⚠️ **The hierarchy facts are the cautionary half of that paragraph.** The suite cited fisher#285's
missing hierarchy filter as a reason to exist and then shipped with no fact for it — and every store
enrolled turned out to be wrong: Polecat on all three of its search surfaces (polecat#723), Marten on
vector search (marten#5440), each found by reading rather than by a test, because every store's own
search tests use a flat document type. A search returns its rows deserialized as the `T` the caller
asked for, so an unfiltered scan of a shared hierarchy table does not merely include the siblings, it
**materializes them as the sub-class that was named** — which is why those facts assert the
sub-class's own member and not only the row count. Naming a gap in a remark is not covering it.

Note the two things a fixture must do beyond flipping the flag: replay
`DocumentComplianceConfig.VectorIndexes` and `FullTextIndexes`, and — for the hierarchy facts —
replay `config.SubClasses` and flip `SupportsDocumentHierarchies`, the same seam
`DocumentStoreDiagnosticsCompliance` uses. A vector search reads a **declared** index, and every
store spells that declaration on its own options object, so a fixture that ignores the declaration
fails every fact rather than skipping — the jasperfx#672 rule again.

The one thing the hierarchy facts deliberately stay silent on is the **CLR type of each row a ROOT
search returns**. `Query<TRoot>()` resolves each row through its discriminator to its concrete type;
no store's search path does, and whether it should is a separate decision with a different blast
radius (marten#5440's other half, polecat#723 point 3). Pinning it here would fail every store over a
question none of them has answered.

Session semantics *are* now in scope, via the document contract above, and so are session listeners
(`IDocumentCommitListener`, jasperfx#679). Patching, bulk insert and LINQ joins / grouping / `Include`
were left out when jasperfx#647 declined to abstract them; under the duplication rule they come in as
the stores' duplicated tests move up. Schema management and the parts of the stores' `Advanced`
surfaces that only one store has stay out. Patching came in with jasperfx#1474: it is still not on the session
contract, but every store returns the shared `IPatchExpression<T>`, so `PatchingCompliance` reaches it through two
fixture members.

Soft deletes and document metadata stay off the session *contract* as well, but they are no longer
unpinned (jasperfx#785). The survey behind that issue found that their declarative half was already
shared (`ISoftDeleted`, `ITracked`, `IVersioned` in `JasperFx.Metadata`). What was missing was a ruling
on how the stores behave, not an abstraction. `SoftDeleteCompliance` reaches the rest through three
fixture seam members with throwing defaults, behind `SupportsSoftDeleteOperators`:
`QuerySoftDeletedAsync` runs one of the four marker operators through the store's own extension method,
for the `DcbHasTagLinqCompliance` reason. `UndoDeleteWhere` and `HardDeleteWhere` queue the store's own
operations. Its load-bearing fact is that **a soft-delete operator against a type that is not
soft-deleted is refused** (polecat#558). Loading a soft-deleted document by id is the one divergence
it pins rather than rules on: null by default, or the document flagged deleted on a store that sets
`LoadExcludesSoftDeletedDocuments` false, as Marten does and documents. `DocumentMetadataCompliance` needs no seam beyond a
`SetSessionMetadata` default that works for any `IMetadataContext` session. It pins `ITracked` stamping
behind `SupportsTrackedDocuments`, and reads created / last-modified through `IDocumentStoreDiagnostics`. jasperfx#1488
added three flagged groups: metadata columns mapped onto document members (`SupportsMappedMetadataMembers`, replaying
`DocumentComplianceConfig.MapMetadataTo<T>`), the `ModifiedSince` / `ModifiedBefore` / `CreatedSince` / `CreatedBefore`
filters, applied through the store's own operators in `ApplyMetadataTimestampFilter` (`SupportsMetadataTimestampQueries`,
with `TrackCreatedTimestamps<T>` for a store whose created column is opt-in), and session headers (`SupportsSessionHeaders`,
`SetSessionHeader`).

**A tenant axis does not reopen any of it**, and that is worth stating plainly because it has already
been proposed once. jasperfx#898 asked for tenant-scoping facts over bulk insert, patching, soft
deletes and a delete-all-tenant-data call; all four were declined, and `DocumentConjoinedTenancyCompliance`
covers the tenant behaviour of the contract's own operations instead. The argument for adding them is
always locally reasonable — tenancy makes any operation more interesting, and an unscoped
`DeleteWhere` really is dangerous — but it proves too much: every excluded surface becomes interesting
under tenancy, so accepting it once is accepting the whole list. Pinning tenant scoping over an
operation is also pinning the operation, on every store, forever. Tenant offboarding is the one with a
genuine claim to be tenancy rather than a document-db feature; it stays out because the only way to
reach it is each store's own `Advanced` surface, and it is not uniformly implemented (Polecat lacks the
API, filed there).

The same line runs through `DocumentConjoinedTenancyCompliance`'s own query fact: its operators are
`DocumentQueryCompliance`'s closed minimum translatable set plus the async terminators. `GroupBy`,
`Sum`, `LoadMany` and compiled queries were named in the issue and left out, because a suite asserting
that `GroupBy` is tenant-scoped is a suite asserting that `GroupBy` translates.

New cross-store event sourcing behavior should land as a compliance suite first, and only then be
enrolled by each product.

## Contract members, failure categories and facts that only the reference store runs (jasperfx#1469)

An inventory of Marten's tests against 3.34.0 found parts of the shared contract that no running fact
checked. 3.35.0 covers them:

* `DocumentWriteContractCompliance` asserts `Insert` (a duplicate fails with the lifted
  `DocumentAlreadyExistsException`), `Update` (a missing document fails with the fixture's
  `NonExistentDocumentExceptionType`, Marten's `NonExistentDocumentException`), `CheckExistsAsync`,
  `StoreObjects`, and the shared session hooks `AddSaveListener` and `AddTransactionParticipant`. The
  hook facts are gated by `SupportsSharedSaveListeners` and `SupportsSharedTransactionParticipants`,
  both default false because the contract's defaults refuse; Fisher implements both (fisher#581), the
  in-memory reference store implements the listener.
* `EventFailureCategoryCompliance` asserts four `ComplianceExceptionKind`s that were declared and never
  asserted: `NonExistentStream` (`AppendOptimistic` and `AppendExclusive` on a missing stream, every
  store), `UnknownEventType` (behind `SupportsUnknownEventTypes` and the `MakeEventTypeUnknownAsync`
  seam), `EventDeserializationFailure` (behind the existing `SupportsUnreadableEvents` /
  `MakeEventUnreadableAsync` seam) and `StreamLocked` (behind `SupportsStreamLocking` and the
  `OpenSessionThatGivesUpOnLocksQuickly` seam).

Some facts run on no product store, and that is recorded rather than left to look like dead code. They
all run on the in-memory reference store, which is the point of having one:

* The 8 `BackfillCompliance` facts. Marten (marten#5632), Polecat (polecat#1055) and Fisher (the backfill
  half of fisher#643) excuse the suite until each runs projection backfills. Note that
  `InMemoryEventStoreTests` is not part of CI (`./build.sh TestInMemoryEventStore` runs it locally), so a
  change to this suite needs that run.
* The 3 tenant-scoped-write facts of `DocumentConjoinedTenancyCompliance`, gated by
  `SupportsTenantScopedWrites` until each store's session forwards `IDocumentWriteOperations.ForTenant` to
  its own `ForTenant`. Marten and Polecat now forward it; Fisher does not yet. They run in CI through
  `EventStoreTests`. The 5 tenant-view facts beside them (jasperfx#1502) are also gated by
  `SupportsTenantScopedReads`.
* The identity-less tag-document fact of `SingleTagProjectionCompliance`, gated by
  `SupportsIdentityLessTagDocuments`: every Marten, Polecat and Fisher document needs an identity member,
  so this is a divergence the stores keep rather than a gap.

Not shared yet, because the shared document interfaces lack the members: **document session tracking**
(the identity map, `Eject`, pending changes) and **batch queries**. Those suites wait on the interface
members. When they come, keep the automatic dirty-checking facts in their own suite, apart from the
identity-map and pending-change facts, because the JVM port will not support dirty checking.

## Daemon timings for the suites (jasperfx#1478)

Every store fixture gives its store the shared fast daemon timings from one call in `BuildStoreAsync`:

```csharp
UseComplianceDaemonTimings(options.Projections);   // Marten's and Polecat's StoreOptions.Projections
```

`ComplianceDaemonTimings` sets `DaemonSettings.ShardHeartbeatInterval` to 500 ms, `SlowPollingTime` to
100 ms and `FastPollingTime` to 50 ms, and nothing else: the stale-sequence threshold, the gap-skip and
high-water timings and `IdentityRebuildGuard.DefaultLiveWindow` keep their defaults, because shortening
them changes what is tested rather than how long a fact waits. The facts that wait on a shard heartbeat
(a durable parked request, a slice-index prune) size their wait from the fixture's
`ShardHeartbeatInterval`, ten beats and at least five seconds, so they stay correct on a fixture that
keeps the default ten seconds. `AsyncDaemonCompliance.a_running_shard_beats_at_the_configured_heartbeat_interval`
holds a store that shortened the interval to it, and skips on one that did not.

## Guarding against a suite left out silently (jasperfx#1091)

A store can enroll in the suites partially, and nothing used to tell a suite left out on purpose from
one forgotten (marten#5788: `SupportsNumericRevisions => true`, no `NumericRevisionCompliance` subclass).
Add one test to the store's compliance assembly:

```csharp
[Fact]
public void every_compliance_suite_is_enrolled_or_excused()
    => ComplianceSuiteInventory.AssertEnrolled(
        typeof(some_compliance_class).Assembly,
        new MyDocumentComplianceFixture(),   // or the event-store fixture; each family is checked separately
        excused: new Dictionary<Type, string>
        {
            [typeof(SingleTenantedEventSlicingCompliance<,,>)] = "the precondition cannot be built here: ...",
        });
```

It works over types, not names. It fails when a leaf abstract suite has no concrete subclass closed over
the fixture and no excuse; when an excused suite is enrolled anyway; when an excused suite is gated by a
capability flag (`[RequiresCapability("SupportsX")]` on the suite) that is `true` on the fixture; and when
an excuse names a suite that does not exist. Suites gated by one flag across all facts carry the
attribute; suites gated by several flags, or by a few facts, do not.
