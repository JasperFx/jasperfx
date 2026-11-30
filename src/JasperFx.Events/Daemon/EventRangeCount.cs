namespace JasperFx.Events.Daemon;

/// <summary>
///     One answer from <see cref="IEventDatabase.CountEventsInRangesAsync" />: how many events a database
///     holds in one sequence range (jasperfx#1312).
///     <para>
///     A lag computed as <c>highWaterMark - shard.Sequence</c> is a sequence distance, which equals the work
///     left only when the sequence has no holes. Archived events, per-tenant partitioning and rolled-back
///     appends all leave holes, so during a rebuild the distance can overstate progress badly. Counting the
///     events in the range describes the work itself: pending work is the count over
///     <c>(shard.Sequence, highWaterMark]</c>, and events processed between two observations is the count over
///     <c>(previousSequence, currentSequence]</c>.
///     </para>
/// </summary>
/// <param name="TenantId">The tenant of the range asked about, echoed back. Null means every tenant.</param>
/// <param name="After">The exclusive lower bound of the range asked about, echoed back.</param>
/// <param name="UpTo">The inclusive upper bound of the range asked about, echoed back.</param>
/// <param name="Count">
///     How many non-archived events the database holds with <paramref name="After" /> &lt; sequence &lt;=
///     <paramref name="UpTo" />. Zero for an empty, zero-width or inverted range.
/// </param>
public record EventRangeCount(string? TenantId, long After, long UpTo, long Count);
