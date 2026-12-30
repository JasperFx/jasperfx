# Running a Projection in Several Shards <Badge type="tip" text="3.44" />

An async projection normally runs as one shard: one agent on one node that reads every event of the projection in order. `AsyncOptions.ShardCount` splits it into several, each with the events of its own part of the streams:

```cs
public partial class OrderSummaryProjection : SingleStreamProjection<OrderSummary, Guid>
{
    public OrderSummaryProjection()
    {
        // Four shards. The default is 1.
        Options.ShardCount = 4;
    }

    // Apply methods as usual
}
```

Each shard has its own agent, loader, write batches and progress. The shards can run on different nodes, a rebuild replays them at the same time, and one that is slow or paused doesn't hold up the others.

It isn't faster by itself. Every shard reads the whole sequence range and leaves out the streams of the others, so N shards read it N times. It pays off when applying the events and writing the documents is what takes the time, or when one node is too little. Measure before and after.

## Which projections

The number is a power of two from 1 to 1,024. The event store has to support it, and all of this has to be true:

- The projection's identity is the stream: a single-stream projection, or a multi-stream projection that groups with `IdentityFromStream<T>()` only and has no slice index.
- Its lifecycle is `Async`.
- It is registered on its own, not in a composite projection.
- It isn't resolved from the application's container.
- It doesn't call `SubscribeFromPriorVersionMark()`.

Anything else is refused when the store is built, with an `InvalidProjectionException` that says why. A store that hasn't taken this up refuses every number but 1.

## Slices and shard names

Every stream belongs to one of 1,024 *slices*. A shard has a range of them, which is its shard key:

| `ShardCount` | Shards of `OrderSummary` |
|---|---|
| 1 | `OrderSummary:All` |
| 2 | `OrderSummary:0000-0511`, `OrderSummary:0512-1023` |
| 4 | `OrderSummary:0000-0255`, `OrderSummary:0256-0511`, `OrderSummary:0512-0767`, `OrderSummary:0768-1023` |

With one shard the name is what it always was. Where a shard name is used to look something up, such as `FetchProjectionLagAsync()`, the key `All` stands for every range of the projection.

### The slice of a stream {#the-slice-of-a-stream}

`StreamSlices.For()` answers it. **The definition is permanent.** With another one, streams would move to shards that have another position, and events would be applied twice or not at all.

1. Take the bytes of the stream's identity.
   - For a `Guid`, its 16 bytes in the order they are written as text (network byte order, RFC 9562). That isn't the order of `Guid.ToByteArray()`.
   - For a string, its UTF-8 bytes as stored, without a byte order mark, normalization or a change of case.
   - The tenant isn't part of it.
2. Hash them with SHA-256.
3. The first ten bits of the digest are the slice, as an unsigned number: `(digest[0] << 2) | (digest[1] >> 6)`. There are two to the tenth slices, so there is no modulus.

An event store computes the same in its own query language. These values hold for all of them:

| Stream | Digest starts with | Slice |
|---|---|---|
| `00000000-0000-0000-0000-000000000000` | `3747` | 221 |
| `01234567-89ab-cdef-0123-456789abcdef` | `223e` | 136 |
| `6f9619ff-8b86-d011-b42d-00c04fc964ff` | `f23b` | 968 |
| `"order-1"` | `0baf` | 46 |
| `"back\slash"` | `1498` | 82 |
| `"東京"` | `1300` | 76 |

## Changing the number of shards {#changing-the-number-of-shards}

The number isn't changed in place for a projection that has data. The shards of the old and the new layout own the same streams, so they would apply events a second time. There are two ways:

- **Give the projection a new version.** The new version builds its own documents beside the old one, which keeps running. This is the way for a rolling deployment.
- **Rebuild the projection** once every node has the new number. The rebuild removes the progress of the old layout.

Until then the new shards don't start. The daemon logs a warning once, and a start by name throws a `ShardStartException` with the reason `ShardStartFailureReason.ShardCountChanged` and a `ShardCountChangedException` inside. The reason isn't transient, and it can't be accepted like a changed definition. It goes the other way too: a node that still has the old number doesn't start its shards beside the new ones.

A layout without progress has written nothing, so a projection that never ran can change its number freely.

[`projections definitions --check`](/events/projection-definitions) reports a changed number as `shard.count`, with the answer *Re-fold*.

## What else changes

- **Settings hold for each shard.** `BatchSize`, `MaximumHopperSize` and `MaxParkedIdentitiesPerShard` apply to every shard, and so do the memory and the connections a shard takes.
- **Parking.** A failing identity parks in the shard that has its stream. `ReplayParkedIdentityAsync()`, `DiscardParkedIdentityAsync()` and `RebuildIdentityAsync()` go to that shard, and are refused with `ShardNotRunningHere` on a node that doesn't run it, also when the node runs other shards of the projection.
- **A rebuild on one node** replays every shard there. Until it is done the shards don't start on any node, with the reason `ShardStartFailureReason.RebuildIncomplete`. A rebuild that was interrupted has to be started again. A shard that is already running on another node stops at its next commit, because its progress is gone.
- **Rebuilds** go by sequence. A projection that asks for [rebuilding by identity](/events/rebuilding-by-identity) is rebuilt by sequence, and the daemon reports why.
- **Side effects behind a prior version.** When a new version has another number of shards than the one before it, its side effects start after the *lowest* position of the old shards with the same streams. Some can run twice when the old shards were not equally far, and none are left out.

## For event stores

A store supports it by overriding `ProjectionGraph.ShardCountRefusal` to return null, and then:

- `BuildEventLoader()` gets a shard name. When `SliceRange.TryParse()` reads its key, the loader returns only the events of streams whose slice is in the range. An empty page still moves the shard to the end of what it read.
- The teardown of a rebuild removes the progression rows of every number of shards the projection version had.
- `IEventDatabase.FetchProjectionPositionsAsync()` returns the positions of one projection. The daemon calls it before every start of a projection's shard, so it should be one small query.
- Where nodes with different configurations can run against one database, the first position of a range is written together with `ShardLayout.Fence` on the row of the projection's `All` shard. A node that still runs the projection as one shard then can't commit its first batch, whatever version it has. The fence isn't progress: `AllProjectionProgress()` leaves it out, and `FetchProjectionPositionsAsync()` returns it.
- There too, the teardown of a rebuild writes `ShardLayout.RebuildFence` in the same place, and on the rows of the ranges when a projection goes back to one shard. The daemon doesn't start a shard beside it. `AfterProjectionRebuiltAsync()` turns it into the ordinary fence, or deletes those rows.

The contract is `ShardCountCompliance`, behind the fixture flag `SupportsShardCount`.
