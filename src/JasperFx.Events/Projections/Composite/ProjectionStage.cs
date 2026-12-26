using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

[UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
    Justification = "Class-level: OptionsDescription(this) reads PublicProperties on subject's runtime type for diagnostic rendering only. The runtime stage subclass is preserved via its registration; missing properties degrade the diagnostic readout gracefully.")]
public class ProjectionStage<TOperations, TQuerySession>(int order)
    where TOperations : TQuerySession, IStorageOperations
{
    public int Order { get; } = order;

    private readonly List<IProjectionSource<TOperations, TQuerySession>> _projections = new();

    public OptionsDescription ToDescription(IEventStore store) => ToDescription(store, null);

    /// <param name="store"></param>
    /// <param name="priorVersion">The version the members run as, when this is a stage of a prior version</param>
    internal OptionsDescription ToDescription(IEventStore store, uint? priorVersion)
    {
        var description = new OptionsDescription(this);
        var @set = description.AddChildSet("Projections");

        foreach (var projection in Projections)
        {
            var member = projection.Describe(store);
            if (priorVersion is { } version)
            {
                member.Version = version;
                member.ShardNames = member.ShardNames
                    .Select(x => ShardName.Compose(x.Name, x.ShardKey, x.TenantId, version)).ToArray();
            }

            @set.Rows.Add(member);
        }

        return description;
    }

    public void Add(IProjectionSource<TOperations, TQuerySession> projection) => _projections.Add(projection);

    /// <summary>
    /// Add a member that can be created again. The prior version of a composite that keeps one gets an instance of its
    /// own then, so that nothing the projection holds on to is shared between the versions (marten#6420).
    /// </summary>
    public void Add(IProjectionSource<TOperations, TQuerySession> projection,
        Func<IProjectionSource<TOperations, TQuerySession>> another)
    {
        _projections.Add(projection);
        _factories[projection] = another;
    }

    private readonly Dictionary<IProjectionSource<TOperations, TQuerySession>, Func<IProjectionSource<TOperations, TQuerySession>>>
        _factories = new(ReferenceEqualityComparer.Instance);

    internal IProjectionSource<TOperations, TQuerySession>? AnotherInstanceOf(
        IProjectionSource<TOperations, TQuerySession> projection)
    {
        if (!_factories.TryGetValue(projection, out var factory)) return null;

        var another = factory();
        if (another is ProjectionBase source && projection is ProjectionBase original)
        {
            source.Name = original.Name;
            source.Logger = original.Logger;
        }

        return another;
    }

    /// <summary>
    /// marten#6420: this is a stage of the prior version of a composite. Its members run under the version of the
    /// composite, because a member that both versions share has the version the code is moving to.
    /// </summary>
    internal bool RunsAsOneVersion { get; init; }

    public IReadOnlyList<IProjectionSource<TOperations, TQuerySession>> Projections => _projections;

    /// <summary>
    /// The progression identity a member of this stage runs under, given its composite parent's shard name —
    /// the one place it is spelled, so the execution and <see cref="CompositeProjection{TOperations,TQuerySession}.ConstituentShardNames"/>
    /// cannot drift apart (jasperfx#1080).
    /// </summary>
    internal ShardName MemberShardName(IProjectionSource<TOperations, TQuerySession> projection, ShardName parent)
    {
        // jasperfx#419: propagate the parent composite's tenant binding to every member stage.
        // When the composite is caught up/rebuilt for a single tenant the parent ShardName carries
        // that tenant id; dropping it here (a bare store-global constructor) was the marten#4679
        // root cause -- every per-tenant member wrote the same store-global progression row.
        return ShardName.Compose(projection.Name, tenantId: parent.TenantId,
                version: RunsAsOneVersion ? parent.Version : projection.Version)
            // Tag the member with its composite parent name + stage ordinal so monitors can
            // group a composite drill-in by stage. Metadata only — Identity is unchanged.
            .ForCompositeStage((uint)Order, parent.Name);
    }

    public ExecutionStage BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILoggerFactory loggerFactory, ShardName parent)
    {
        var executions = Projections.Select(projection =>
        {
            var shardName = MemberShardName(projection, parent);
            return projection.As<ISubscriptionFactory<TOperations, TQuerySession>>()
                .BuildExecution(store, database, loggerFactory, shardName);
        }).ToArray();

        return new ExecutionStage(executions);
    }

    public ExecutionStage BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILogger logger, ShardName parent)
    {
        var executions = Projections.Select(projection =>
        {
            var shardName = MemberShardName(projection, parent);
            return projection.As<ISubscriptionFactory<TOperations, TQuerySession>>()
                .BuildExecution(store, database, logger, shardName);
        }).ToArray();

        return new ExecutionStage(executions);
    }
}