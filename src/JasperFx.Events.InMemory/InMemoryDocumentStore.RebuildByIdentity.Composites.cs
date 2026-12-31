using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;

namespace JasperFx.Events.InMemory;

// jasperfx#1573: what the members of a composite tell each other while it is rebuilt by identity
public partial class InMemoryDocumentStore
{
    // By the member's shard, and guarded like the plans. Each value is immutable, so an undo puts the old one back.
    private readonly Dictionary<string, IReadOnlyDictionary<(string Tenant, string Identity), RebuildOutput>>
        _rebuildOutputs = new();

    private readonly Dictionary<string, IReadOnlySet<RebuildInput>> _rebuildInputs = new();

    /// <summary>jasperfx#1573: the store keeps the outputs and inputs of a composite's members.</summary>
    public bool SupportsRebuildByIdentityOfComposites => true;

    /// <summary>For tests: a store that has no place for <see cref="RebuildOutput.DeletedBefore" />.</summary>
    internal bool KeepsDeletedBefore { get; set; } = true;

    // Inside a projection batch's commit. An identity that is built again replaces what it was before.
    internal void WriteRebuildOutputs(RebuildByIdentityPlan plan, IReadOnlyList<RebuildOutput> outputs,
        InMemoryChangeSet changes)
    {
        var shard = plan.Shard.Identity;
        var previous = _rebuildOutputs.GetValueOrDefault(shard);
        var changed = previous == null
            ? new Dictionary<(string, string), RebuildOutput>()
            : new Dictionary<(string, string), RebuildOutput>(previous);
        foreach (var output in outputs) changed[(output.TenantId, output.Identity)] = output;

        setRows(_rebuildOutputs, shard, changed, changes);
    }

    internal IReadOnlyList<RebuildOutput> RebuildOutputsOf(ShardName member, RebuildOutput? after, int count)
    {
        using (EnterReadGate())
        {
            if (!_rebuildOutputs.TryGetValue(member.Identity, out var outputs)) return [];

            return outputs.Values
                .Where(x => after == null || compare(x, after) > 0)
                .Order(Comparer<RebuildOutput>.Create(compare))
                .Take(count)
                .ToList();
        }

        static int compare(RebuildOutput x, RebuildOutput y)
            => string.CompareOrdinal(x.TenantId, y.TenantId) is not 0 and var tenant
                ? tenant
                : string.CompareOrdinal(x.Identity, y.Identity);
    }

    internal Task AddRebuildInputsAsync(ShardName reader, IReadOnlyList<RebuildInput> inputs, CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            var changed = _rebuildInputs.TryGetValue(reader.Identity, out var previous)
                ? new HashSet<RebuildInput>(previous)
                : [];
            changed.UnionWith(inputs);

            setRows(_rebuildInputs, reader.Identity, changed, changes);
            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    internal IReadOnlyList<RebuildInput> RebuildInputsFor(RebuildByIdentityPlan plan,
        IReadOnlyList<RebuildIdentityTicket> page)
    {
        using (EnterReadGate())
        {
            if (!_rebuildInputs.TryGetValue(plan.Shard.Identity, out var inputs)) return [];

            var wanted = page.Select(x => x.Identity).ToHashSet();
            return inputs.Where(x => x.TenantId == plan.TenantId && wanted.Contains(x.Identity)).ToList();
        }
    }

    internal Task DeleteRebuildInputsAndOutputsAsync(IReadOnlyList<ShardName> outputsOf,
        IReadOnlyList<ShardName> inputsOf, CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            DeleteRebuildInputsAndOutputs(outputsOf, inputsOf, changes);
            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    // Inside a commit
    internal void DeleteRebuildInputsAndOutputs(IReadOnlyList<ShardName> outputsOf, IReadOnlyList<ShardName> inputsOf,
        InMemoryChangeSet changes)
    {
        foreach (var shard in outputsOf) setRows(_rebuildOutputs, shard.Identity, null, changes);
        foreach (var shard in inputsOf) setRows(_rebuildInputs, shard.Identity, null, changes);
    }

    // One transaction for the composite and all of its members: a member whose progression moved by itself would be
    // ahead of the documents that the later stages still have to make
    internal Task CompleteCompositeRebuildAsync(ShardName composite,
        IReadOnlyList<IReadOnlyList<RebuildByIdentityPlan>> members, CancellationToken token)
        => CommitAtomicallyAsync(changes =>
        {
            foreach (var plans in members) completeRebuild(plans, changes);

            writeRebuiltProgression(composite, members[0][0].Ceiling, changes);

            var shards = members.Select(x => x[0].Shard).ToArray();
            DeleteRebuildInputsAndOutputs(shards, shards, changes);
            return Task.CompletedTask;
        }, new InMemoryChangeSet(), token);

    private static void setRows<T>(Dictionary<string, T> rows, string shard, T? value, InMemoryChangeSet changes)
        where T : class
    {
        var previous = rows.GetValueOrDefault(shard);
        write(value);
        changes.OnUndo(() => write(previous));

        void write(T? next)
        {
            if (next == null) rows.Remove(shard);
            else rows[shard] = next;
        }
    }
}
