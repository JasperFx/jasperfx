using System.Diagnostics.CodeAnalysis;
using JasperFx.Events.Daemon;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.ContainerScoped;

/// <summary>
/// Scoped wrapper for IProjectionSource projections that are not aggregations
/// </summary>
/// <typeparam name="TSource"></typeparam>
/// <typeparam name="TOperations"></typeparam>
/// <typeparam name="TQuerySession"></typeparam>
public abstract class ProjectionSourceWrapperBase<TSource, TOperations, TQuerySession> : 
    ProjectionBase, 
    IProjectionSource<TOperations, TQuerySession>, ISubscriptionFactory<TOperations, TQuerySession>,
    IInlineProjection<TOperations>,
    Definitions.IProjectionDefinitionSource
    where TOperations : TQuerySession, IStorageOperations
    where TSource : IProjectionSource<TOperations, TQuerySession>
{
    protected readonly IServiceProvider _serviceProvider;
    private readonly Type[] _publishedTypes;

    public ProjectionSourceWrapperBase(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        using var scope = _serviceProvider.CreateScope();
        var sp = scope.ServiceProvider;
        var source = sp.GetRequiredService<TSource>();

        // ProjectionGraph.Add(TProjection, ...) validates a directly registered projection, but a
        // container-scoped projection reaches the graph as *this wrapper* and only the wrapper gets
        // validated -- so an invalid projection that a Singleton registration rejects at startup was
        // silently accepted when registered Scoped/Transient. Validate the real thing here, which is
        // the one choke point every scoped wrapper passes through. See marten#5095.
        if (source is ProjectionBase projectionBase)
        {
            projectionBase.AssembleAndAssertValidity();
        }

        base.Name = source.Name;
        base.Version = source.Version;
        ProjectionType = source.ImplementationType;
        Type = source.Type;
        Name = source.Name;
        Version = source.Version;

        replaceOptions(source.Options);
        Options.DeleteTablesPublishedBy(source);

        if (source is EventFilterable filterable)
        {
            StreamType = filterable.StreamType;
            IncludedEventTypes.AddRange(filterable.IncludedEventTypes);
            IncludeArchivedEvents = filterable.IncludeArchivedEvents;
        }

        // ReSharper disable once VirtualMemberCallInConstructor
        configureWithSource(source);

        _publishedTypes = source.PublishedTypes().ToArray();
    }

    protected virtual void configureWithSource(TSource source)
    {
        // nothing
    }

    public SubscriptionType Type { get; private set; }
    public ShardName[] ShardNames() => [ShardName.Compose(Name, version: Version)];
    public Type ImplementationType => typeof(TSource);

    public Type ProjectionType { get; }

    public IReadOnlyList<AsyncShard<TOperations, TQuerySession>> Shards()
    {
        return
        [
            new AsyncShard<TOperations, TQuerySession>(Options, ShardRole.Projection, ShardName.Compose(base.Name, version: Version), this, this)
        ];
    }

    public bool TryBuildReplayExecutor(IEventStore<TOperations, TQuerySession> store, IEventDatabase database,
        [NotNullWhen(true)]out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    public abstract ISubscriptionExecution BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILoggerFactory loggerFactory,
        ShardName shardName);

    public abstract ISubscriptionExecution BuildExecution(IEventStore<TOperations, TQuerySession> store, IEventDatabase database, ILogger logger,
        ShardName shardName);

    public async Task ApplyAsync(TOperations operations, IEnumerable<StreamAction> streams, CancellationToken cancellation)
    {
        using var scope = _serviceProvider.CreateScope();
        var sp = scope.ServiceProvider;
        var source = sp.GetRequiredService<TSource>();
        var projection = source.BuildForInline();
        await projection.ApplyAsync(operations, streams, cancellation).ConfigureAwait(false);
    }

    SubscriptionDescriptor ISubscriptionSource.Describe(IEventStore store)
    {
        using var scope = _serviceProvider.CreateScope();
        var sp = scope.ServiceProvider;
        var source = sp.GetRequiredService<TSource>();
        var description = source.Describe(store);

        // This wrapper is what was registered and what runs. The instance just resolved is a new one that has
        // never seen the name, version, lifecycle, Options or event filters registration put here, so all it
        // keeps is what it says about itself.
        description.ReadRegistrationFrom(this, store);

        return description;
    }

    /// <summary>
    /// jasperfx#1575: this wrapper is what was registered, but the projection it resolves from the container is
    /// what knows the document, the handlers and the identity rules. The name, version and lifecycle of the
    /// definition are the wrapper's.
    /// </summary>
    void Definitions.IProjectionDefinitionSource.DescribeDefinition(Definitions.ProjectionDefinitionBuilder builder)
    {
        using var scope = _serviceProvider.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<TSource>();

        if (source is Definitions.IProjectionDefinitionSource described)
        {
            described.DescribeDefinition(builder);
        }
        else
        {
            builder.CodeNotVisible(
                $"{Definitions.DefinitionTypeNames.For(typeof(TSource))} is not an aggregation or event projection the source generator hashes");
        }
    }

    IInlineProjection<TOperations> IProjectionSource<TOperations, TQuerySession>.BuildForInline()
    {
        return this;
    }

    // jasperfx#1102: an override, because this was an explicit implementation of the interface sitting beside
    // ProjectionBase's public method, which never saw _publishedTypes. Anything holding this wrapper as a
    // ProjectionBase or an IPublishesTypes was told only about Options.StorageTypes.
    public override IEnumerable<Type> PublishedTypes()
    {
        return _publishedTypes.Concat(Options.StorageTypes).Distinct().ToArray();
    }

}