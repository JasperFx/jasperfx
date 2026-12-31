using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

public class DeadLetterEvent
{
#pragma warning disable CS8618
    public DeadLetterEvent()
#pragma warning restore CS8618
    {
    }

    public DeadLetterEvent(IEvent e, ShardName shardName, ApplyEventException ex)
    {
        // jasperfx#565: assign the identity here rather than leaving it to the store's document identity
        // generation, so the id of a dead letter is known to the process that created it BEFORE the
        // (background, retried) write lands. Stores only generate an id when the value is empty, so
        // pre-assigning changes nothing about how the row is persisted. The id is ordered for PostgreSQL
        // (and SQLite), since nothing here knows which store writes it; dead letters are rare and small.
        Id = SequentialGuid.NextPostgresOrder();

        ProjectionName = shardName.Name;
        ShardName = shardName.ShardKey;
        ProjectionVersion = VersionOf(shardName);
        Timestamp = DateTimeOffset.UtcNow;
        ExceptionMessage = ex.Message;

        EventSequence = e.Sequence;
        TenantId = e.TenantId;

        ExceptionType = ex.InnerException?.GetType()!.NameInCode()!;
    }

    public Guid Id { get; set; }
    public string ProjectionName { get; set; }
    public string ShardName { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string ExceptionMessage { get; set; }
    public string ExceptionType { get; set; }
    public long EventSequence { get; set; }

    /// <summary>
    /// The tenant of the failing event (jasperfx#450 / CritterWatch#381). Under
    /// <c>UseTenantPartitionedEvents</c> the same projection shard accumulates dead letters per
    /// tenant; this records which tenant each dead letter belongs to so per-tenant counts don't
    /// collide on <c>{ProjectionName}:{ShardName}</c>. A plain data column — the dead-letter table
    /// stays store-global / <c>TenancyStyle.Single</c> (it is not a tenant boundary). On a
    /// non-partitioned store this is simply the failing event's default tenant id.
    /// </summary>
    public string? TenantId { get; set; }

    /// <summary>
    /// marten#6541: the version of the projection whose shard skipped the event, 1 for a projection that never
    /// set one. Two versions of a projection can run side by side under the same <see cref="ProjectionName" />,
    /// and a store uses this to rebuild or rewind one version without deleting what the other versions skipped.
    /// Null on a dead letter written before the version was recorded, which belongs to no version in particular.
    /// </summary>
    public int? ProjectionVersion { get; set; }

    /// <summary>
    /// marten#6541: the value of <see cref="ProjectionVersion" /> for a dead letter of <paramref name="shardName" />.
    /// Versions 0 and 1 are the same version.
    /// </summary>
    public static int VersionOf(ShardName shardName) => (int)Math.Max(1, shardName.Version);

    /// <summary>
    /// jasperfx#565: does this dead letter describe the same failing event as <paramref name="failure" />
    /// on the shard named by <paramref name="shardName" />?
    ///
    /// <para>
    /// This is the traceability link between the two halves of a per-event failure, which are recorded on
    /// different paths and never at the same time. A shard that PAUSES (the error options do not skip)
    /// reports a <see cref="ShardFailure" /> and writes nothing here — the event was not skipped, so
    /// inflating the dead-letter counts stores use as their "projection is unhealthy" signal would be a
    /// lie, and a restart loop would rewrite the row on every attempt. A shard that SKIPS
    /// (<see cref="ErrorHandlingOptions.SkipApplyErrors" /> and friends) writes a dead letter and keeps
    /// running. Same event, same projection, same shard, same sequence, same tenant — so an operator (or
    /// CritterWatch) that has one can find the other, whether the deployment flipped the skip flag after
    /// the pause or the other way round.
    /// </para>
    /// </summary>
    public bool DescribesSameFailureAs(ShardName shardName, ShardFailure failure)
    {
        if (failure.Event == null) return false;

        return ProjectionName == shardName.Name
               && ShardName == shardName.ShardKey
               && EventSequence == failure.Event.Sequence
               // marten#6541: another version of the projection is another shard. A dead letter from before the
               // version was recorded doesn't know it, and the rest of the match decides.
               && (ProjectionVersion == null || ProjectionVersion == VersionOf(shardName))
               // A failure detected before the event materialized may not know its tenant; don't let that
               // veto a match the sequence already established.
               && (failure.Event.TenantId == null || TenantId == null || TenantId == failure.Event.TenantId);
    }

    public override string ToString()
    {
        return
            $"{nameof(ProjectionName)}: {ProjectionName}, {nameof(ShardName)}: {ShardName}, {nameof(EventSequence)}: {EventSequence}";
    }
}