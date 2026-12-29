namespace JasperFx.Events.Projections.Definitions;

/// <summary>
/// marten#6006: a store refuses to start a shard, because the definition of its projection isn't the one its documents
/// were built under and the version is the same. A store throws it from
/// <see cref="IEventStore{TOperations,TQuerySession}.BeforeShardStartAsync" />, and the daemon then reports the start as
/// refused (<see cref="Daemon.ShardStartFailureReason.DefinitionChanged" />) and not as faulted. Any other exception
/// from that step is a fault.
/// </summary>
/// <remarks>
/// The daemon logs the refusal as a warning once for each <see cref="Description" /> it finds a shard refused with, so
/// keep anything that differs from one attempt to the next out of it, such as the time.
/// </remarks>
public class ProjectionDefinitionChangedException : Exception
{
    /// <param name="shard">The shard that is refused.</param>
    /// <param name="comparison">The stored definition compared with the running one.</param>
    public ProjectionDefinitionChangedException(ShardName shard, ProjectionDefinitionComparison comparison)
        : this(shard, (comparison ?? throw new ArgumentNullException(nameof(comparison))).Describe())
    {
        Comparison = comparison;
    }

    /// <summary>For a store that writes its own description and still passes on the comparison behind it.</summary>
    /// <param name="shard">The shard that is refused.</param>
    /// <param name="comparison">The stored definition compared with the running one.</param>
    /// <param name="description">What changed and what to do about it, in the store's words. It is used as it is:
    /// <see cref="ProjectionDefinitionComparison.Describe" /> isn't added to it.</param>
    public ProjectionDefinitionChangedException(ShardName shard, ProjectionDefinitionComparison comparison,
        string description) : this(shard, description)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        Comparison = comparison;
    }

    /// <param name="shard">The shard that is refused.</param>
    /// <param name="description">What changed and what to do about it, normally
    /// <see cref="ProjectionDefinitionComparison.Describe" /> with what the store adds to it.</param>
    public ProjectionDefinitionChangedException(ShardName shard, string description)
        : base(
            $"The definition of projection '{(shard ?? throw new ArgumentNullException(nameof(shard))).Name}' (version {shard.Version}) changed without a new version. {description}")
    {
        Shard = shard;
        Description = description;
    }

    /// <summary>The shard that is refused, with its tenant under per-tenant partitioning.</summary>
    public ShardName Shard { get; }

    /// <summary>The projection's registered name.</summary>
    public string ProjectionName => Shard.Name;

    /// <summary>What changed and what to do about it.</summary>
    public string Description { get; }

    /// <summary>The comparison behind it, when the store passed one.</summary>
    public ProjectionDefinitionComparison? Comparison { get; }
}
