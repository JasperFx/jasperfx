namespace JasperFx.Events.Projections;

/// <summary>
///     Where an event store keeps the rollout state of its projection versions (marten#6420): one small table in one
///     place for the whole store, however many databases the store has. <see cref="ProjectionRollouts" /> is what reads
///     and writes it.
/// </summary>
/// <remarks>
///     <para>
///     The key is the projection name, the version and the <see cref="ProjectionRolloutRecord.Scope" />. A rebuild, or
///     a reset of event data or projection progress, must leave the records alone.
///     </para>
///     <para>
///     Every node of an application, and every release of it that runs at the same time, has to come to the same place.
///     A store that has a master database uses that, a store with one database uses that one, and any other store picks
///     one of its databases in a way that does not change when a database is added.
///     </para>
/// </remarks>
public interface IProjectionRolloutStorage
{
    /// <summary>
    ///     Every record, and the time according to the storage. One round trip.
    /// </summary>
    Task<ProjectionRolloutSnapshot> FetchAsync(CancellationToken token);

    /// <summary>
    ///     Store a record only if the state that is stored for its key is <paramref name="expectedState" />, or if
    ///     nothing is stored when that is null. True when this call stored it, so of several concurrent callers exactly
    ///     one gets true.
    /// </summary>
    Task<bool> TryChangeStateAsync(ProjectionRolloutRecord record, string? expectedState, CancellationToken token);

    /// <summary>
    ///     Store records whatever their state is now. <see cref="ProjectionRolloutRecord.StateSince" /> only moves when the
    ///     state differs, <see cref="ProjectionRolloutRecord.LastUpdated" /> always does. One round trip.
    /// </summary>
    /// <remarks>
    ///     A record with an <see cref="ProjectionRolloutRecord.ObservedAt" /> has that as its
    ///     <see cref="ProjectionRolloutRecord.LastUpdated" />, or the time of the storage if that is earlier. It is skipped
    ///     when the stored record was updated after that: the agents of a database move between nodes, and what the
    ///     node that had them still has to say must not replace what the one that has them now said.
    /// </remarks>
    Task WriteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token);

    /// <summary>
    ///     Delete records by their key. One round trip.
    /// </summary>
    Task DeleteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token);
}

/// <param name="Now">The time of the storage, which is the clock the times in the records are from.</param>
/// <param name="Records">Every record that is stored.</param>
public sealed record ProjectionRolloutSnapshot(DateTimeOffset Now, IReadOnlyList<ProjectionRolloutRecord> Records)
{
    // The processes that said recently that they are there
    internal IEnumerable<ProjectionRolloutRecord> LiveNodes(TimeSpan expiry)
        => Records.Where(x => x.IsNode && x.LastUpdated >= Now - expiry);
}

/// <summary>
///     One stored record about a projection version (marten#6420).
/// </summary>
/// <param name="ProjectionName">The projection or subscription name, without its version.</param>
/// <param name="Version">The version the record is about.</param>
/// <param name="Scope">
///     What the record speaks for: <see cref="StoreScope" /> for the state of the version itself, or one database or one
///     running application, see <see cref="DatabaseScope" /> and <see cref="NodeScope" />.
/// </param>
/// <param name="State">
///     Stored by its name, so that a database written by a newer version stays readable. A
///     <see cref="ProjectionRolloutState" />, except for a node.
/// </param>
public sealed record ProjectionRolloutRecord(string ProjectionName, uint Version, string Scope, string State)
{
    /// <summary>
    ///     The scope of the state of the version, which holds for the whole store.
    /// </summary>
    public const string StoreScope = "";

    private const string DatabasePrefix = "db:";
    private const string NodePrefix = "node:";
    private const string ExemptTenantPrefix = "exempt-tenant:";
    private const string ExemptDatabasePrefix = "exempt-db:";

    /// <summary>
    ///     The state of a record of a tenant or a database that a version doesn't wait for.
    /// </summary>
    internal const string Exempt = "Exempt";

    /// <summary>
    ///     The version that is served while <see cref="Version" /> is built.
    /// </summary>
    public uint? PriorVersion { get; init; }

    /// <summary>
    ///     How many events the slowest shard of a database is behind the prior version.
    /// </summary>
    public long? Behind { get; init; }

    /// <summary>
    ///     For an operator: what a database is waiting for. For the state of the version: whether it ever replaced the prior
    ///     version completely.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>
    ///     Since when the record has its state, set by the storage.
    /// </summary>
    public DateTimeOffset? StateSince { get; init; }

    /// <summary>
    ///     When the record was last written, or when it was observed if that is known, set by the storage.
    /// </summary>
    public DateTimeOffset? LastUpdated { get; init; }

    /// <summary>
    ///     For <see cref="IProjectionRolloutStorage.WriteAsync" />: when this was true, in the time of the storage
    ///     (<see cref="ProjectionRolloutSnapshot.Now" />). Null is the moment it is written. Not stored by itself, it
    ///     becomes the <see cref="LastUpdated" />.
    /// </summary>
    public DateTimeOffset? ObservedAt { get; init; }

    /// <summary>
    ///     The scope of what the application that runs the agents of a database reports about it.
    /// </summary>
    public static string DatabaseScope(string databaseIdentifier) => DatabasePrefix + databaseIdentifier;

    /// <summary>
    ///     The scope of the heartbeat of one running application.
    /// </summary>
    public static string NodeScope(Guid nodeId) => NodePrefix + nodeId.ToString("N");

    /// <summary>
    ///     The database identifier of a record with a <see cref="DatabaseScope" />, null for any other.
    /// </summary>
    public string? Database => Scope.StartsWith(DatabasePrefix, StringComparison.Ordinal) ? Scope[DatabasePrefix.Length..] : null;

    internal static string ExemptionScope(string? tenantId, string? databaseIdentifier)
        => tenantId != null ? ExemptTenantPrefix + tenantId : ExemptDatabasePrefix + databaseIdentifier;

    internal string? ExemptTenant => after(ExemptTenantPrefix);

    internal string? ExemptDatabase => after(ExemptDatabasePrefix);

    private string? after(string prefix)
        => Scope.StartsWith(prefix, StringComparison.Ordinal) ? Scope[prefix.Length..] : null;

    internal bool IsStore => Scope.Length == 0;

    /// <summary>
    ///     The <see cref="Detail" /> of a version that was <see cref="ProjectionRolloutState.Retired" /> once, whatever its
    ///     state is now.
    /// </summary>
    internal const string RanAlone = "ran on its own";

    internal bool IsNode => Scope.StartsWith(NodePrefix, StringComparison.Ordinal);
}
