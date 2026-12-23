using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

/// <summary>
///     A projection source that is a wrapper around a projection the user actually wrote.
/// </summary>
/// <remarks>
///     ⚠️ <b>This exists so that a validity check asks the user's own projection rather than the
///     wrapper.</b> <see cref="ProjectionGraph{TOperations,TQuerySession}.AssertValidity{T}" /> tests
///     each registered source with <c>OfType&lt;IValidatedProjection&lt;T&gt;&gt;</c>, and a wrapper is
///     not its inner projection's type — so a hand-written <see cref="IJasperFxProjection{T}" /> that
///     implemented <see cref="IValidatedProjection{T}" /> was never asked, and its configuration
///     checks silently never ran. It failed OPEN, which is the worst way for a validation to fail: a
///     projection whose checks are the thing standing between a misconfiguration and a corrupted
///     read model registered without complaint. See
///     <see href="https://github.com/JasperFx/jasperfx/issues/845" />.
/// </remarks>
public interface IProjectionWrapper
{
    /// <summary>The projection the user registered, which this source wraps.</summary>
    object InnerProjection { get; }
}

public class ProjectionWrapper<TOperations, TQuerySession> :
    ProjectionBase,
    IProjectionSource<TOperations, TQuerySession>,
    ISubscriptionFactory<TOperations, TQuerySession>,
    IProjectionWrapper,
    IInlineProjection<TOperations>
    where TOperations : TQuerySession, IStorageOperations
{
    private readonly IJasperFxProjection<TOperations> _projection;

    public ProjectionWrapper(IJasperFxProjection<TOperations> projection, ProjectionLifecycle lifecycle)
    {
        _projection = projection;
        Lifecycle = lifecycle;
        Name = projection.GetType().Name;

        Inner = _projection;

        // TODO -- unit test this!
        Version = 1;
        if (_projection.GetType().TryGetAttribute<ProjectionVersionAttribute>(out var att))
        {
            Version = att.Version;
        }

        if (projection is ISubscriptionSource subscriptionSource)
        {
            Type = subscriptionSource.Type;
        }
        else
        {
            Type = SubscriptionType.EventProjection;
        }

        if (projection is ProjectionBase source)
        {
            // TODO -- Unit test all of this in JasperFx.Events
            Name = source.Name;
            Version = source.Version;
            PriorVersion = source.PriorVersion;
            KeepsServedVersion = source.KeepsServedVersion;
            ExpectedPriorVersion = source.ExpectedPriorVersion;

            replaceOptions(source.Options);

            if (source is EventFilterable filterable)
            {
                StreamType = filterable.StreamType;
                IncludedEventTypes.AddRange(filterable.IncludedEventTypes);
                IncludeArchivedEvents = filterable.IncludeArchivedEvents;
            }

            foreach (var publishedType in source.PublishedTypes()) RegisterPublishedType(publishedType);
        }

        Options.DeleteTablesPublishedBy(projection);

        // wolverine#6713: a bare projection names the documents it writes by implementing IPublishesTypes
        Options.DeleteTypesPublishedBy(projection);
    }

    public override void UsePriorVersion(uint? version)
    {
        base.UsePriorVersion(version);
        if (_projection is ProjectionBase source) source.UsePriorVersion(version);
    }

    [ChildDescription] public IJasperFxProjection<TOperations> Inner { get; }

    object IProjectionWrapper.InnerProjection => Inner;

    public Type ProjectionType => _projection.GetType();

    Task IInlineProjection<TOperations>.ApplyAsync(TOperations operations, IEnumerable<StreamAction> streams,
        CancellationToken cancellation)
    {
        var events = streams.SelectMany(x => x.Events).ToList();
        return _projection.ApplyAsync(operations, events, cancellation);
    }

    public SubscriptionType Type { get; }

    public ShardName[] ShardNames()
    {
        return [ShardName.Compose(Name, version: Version)];
    }

    public Type ImplementationType => _projection.GetType();

    public SubscriptionDescriptor Describe(IEventStore store)
    {
        return new SubscriptionDescriptor(this, store);
    }

    public IReadOnlyList<AsyncShard<TOperations, TQuerySession>> Shards()
    {
        return
        [
            new AsyncShard<TOperations, TQuerySession>(Options, ShardRole.Projection,
                ShardName.Compose(Name, version: Version), this, this)
        ];
    }

    public bool TryBuildReplayExecutor(IEventStore<TOperations, TQuerySession> store, IEventDatabase database,
        [NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    public IInlineProjection<TOperations> BuildForInline()
    {
        return this;
    }

    public ISubscriptionExecution BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database,
        ILoggerFactory loggerFactory,
        ShardName shardName)
    {
        var logger = loggerFactory.CreateLogger(GetType());
        return new ProjectionExecution<TOperations, TQuerySession>(shardName, Options, store, database, _projection,
            logger);
    }

    public ISubscriptionExecution BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database,
        ILogger logger,
        ShardName shardName)
    {
        return new ProjectionExecution<TOperations, TQuerySession>(shardName, Options, store, database, _projection,
            logger);
    }

    public override string ToString()
    {
        return $"{_projection}, {nameof(Name)}: {Name}, {nameof(Version)}: {Version}";
    }
}