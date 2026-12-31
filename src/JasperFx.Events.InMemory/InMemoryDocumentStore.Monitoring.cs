using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Composite;
using JasperFx.Events.Projections.Definitions;

namespace JasperFx.Events.InMemory;

// jasperfx#1569: what a monitoring tool reads about projection definitions and unfinished rebuilds, without the store
public partial class InMemoryDocumentStore
{
    private readonly List<RecordedProjectionDefinition> _recordedDefinitions = new();

    /// <summary>
    /// jasperfx#1569: this store records no definitions by itself. Turned on by <see cref="RecordProjectionDefinition" />,
    /// which tests and samples use to stand for a store that does.
    /// </summary>
    public bool TracksProjectionDefinitions { get; private set; }

    /// <summary>
    /// jasperfx#1569: record a projection definition, as a store that tracks definitions does when a shard starts. It
    /// replaces the row of the same name and version. For tests and samples: this store compares nothing by itself.
    /// </summary>
    public void RecordProjectionDefinition(RecordedProjectionDefinition recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        lock (_recordedDefinitions)
        {
            _recordedDefinitions.RemoveAll(x =>
                x.DatabaseIdentifier == recorded.DatabaseIdentifier && x.Name == recorded.Name &&
                x.Version == recorded.Version);
            _recordedDefinitions.Add(recorded with { Members = [] });
            TracksProjectionDefinitions = true;
        }
    }

    internal IReadOnlyList<RecordedProjectionDefinition> RecordedDefinitionsIn(string databaseIdentifier)
    {
        lock (_recordedDefinitions)
        {
            return _recordedDefinitions.Where(x => x.DatabaseIdentifier == databaseIdentifier)
                .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Version).ToArray();
        }
    }

    /// <summary>
    /// jasperfx#1569: a rebuild of a composite here tears down only the members that changed when
    /// <see cref="CompositeProjection{TOperations,TQuerySession}.KeepUnchangedMembers" /> applies.
    /// </summary>
    public bool KeepsUnchangedMembersOf(string compositeName)
        => Projections.TryFindProjection(compositeName, out var source) &&
           source is CompositeProjection<IInMemoryDocumentSession, IInMemoryQuerySession> { KeepUnchangedMembersApplies: true };

    internal IReadOnlyList<RebuildByIdentityStatus> UnfinishedRebuildPlans()
    {
        using (EnterReadGate())
        {
            return _rebuildPlans
                .Select(x => ShardName.TryParse(x.Key, out var shard)
                    ? RebuildByIdentityStatus.RollUp(shard!, x.Value.Values.Select(row => row.Status).ToArray())
                    : null)
                .OfType<RebuildByIdentityStatus>()
                .Where(x => x.IsUnfinished)
                .OrderBy(x => x.Shard.Identity, StringComparer.Ordinal)
                .ToArray();
        }
    }
}
