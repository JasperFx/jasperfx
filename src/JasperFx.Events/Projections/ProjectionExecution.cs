using System.Diagnostics.CodeAnalysis;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections;

public class ProjectionExecution<TOperations, TQuerySession> : ISubscriptionExecution
    where TOperations : TQuerySession, IStorageOperations
{
    private readonly Block<EventRange> _building;
    protected readonly CancellationTokenSource _cancellation = new();
    private readonly CancellationTokenSource _abandonQueued;
    protected readonly IEventDatabase _database;
    protected readonly ILogger _logger;
    protected readonly AsyncOptions _options;
    private readonly IJasperFxProjection<TOperations> _projection;
    protected readonly ShardName _shardName;
    protected readonly IEventStore<TOperations, TQuerySession> _store;
    private volatile bool _draining;

    public ProjectionExecution(ShardName shardName, AsyncOptions options,
        IEventStore<TOperations, TQuerySession> store, IEventDatabase database,
        IJasperFxProjection<TOperations> projection, ILogger logger)
    {
        _shardName = shardName;
        _options = options;
        _store = store;
        _database = database;
        _projection = projection;
        _logger = logger;

        // Fires on a hard stop or dispose through _cancellation, and on the start of a drain
        _abandonQueued = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);

        _building = new Block<EventRange>(processRangeAsync);
        _building.OnError = onBlockFailure;
    }

    // Last-resort sink for exceptions that escape processRangeAsync (which has its own error
    // handling) or that fault the block itself. Without this, such failures fell into Block<T>'s
    // invisible default error handler and the shard died with zero log output (jasperfx#506)
    private void onBlockFailure(EventRange? range, Exception ex)
    {
        _logger.LogError(ex, "Exception escaped the projection execution block for shard {Name}",
            _shardName.Identity);

        if (range?.Agent != null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await range.Agent.ReportCriticalFailureAsync(ex).ConfigureAwait(false);
                }
                catch (Exception reportingException)
                {
                    _logger.LogError(reportingException,
                        "Failure while reporting a critical failure for shard {Name}", _shardName.Identity);
                }
            });
        }
    }

    public ShardName ShardName => _shardName;

    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);

        _building.Complete();
    }

    public ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent subscriptionAgent)
    {
        if (_draining || _cancellation.IsCancellationRequested)
        {
            return new ValueTask();
        }

        var range = new EventRange(subscriptionAgent, page.Floor, page.Ceiling)
        {
            Events = page
        };

        return _building.PostAsync(range);
    }

    public async Task ProcessImmediatelyAsync(SubscriptionAgent subscriptionAgent, EventPage page, CancellationToken cancellation)
    {
        var range = new EventRange(subscriptionAgent, page.Floor, page.Ceiling)
        {
            Events = page
        };

        await processRangeAsync(range, cancellation);
    }

    public async Task StopAndDrainAsync(CancellationToken token)
    {
        // Queued pages are left to whoever runs the shard next, from the progression the in-flight page marks.
        // That includes a page still waiting for its turn on the tenant batch queue.
        _draining = true;
        await _abandonQueued.CancelAsync().ConfigureAwait(false);

        try
        {
            await _building.WaitForCompletionAsync().WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
            onStopped();
        }
    }

    public async Task HardStopAsync()
    {
        await _cancellation.CancelAsync().ConfigureAwait(false);
        _building.Complete();
        onStopped();
    }

    // jasperfx#1573: a batch may carry requests that somebody waits for
    private protected virtual void onCommitted(EventRange range)
    {
    }

    private protected virtual void onFailed(Exception exception)
    {
    }

    private protected virtual void onStopped()
    {
    }

    public ShardExecutionMode Mode { get; set; }

    public virtual bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    public Task ProcessRangeAsync(EventRange range)
    {
        return processRangeAsync(range, CancellationToken.None);
    }

    bool ISubscriptionExecution.TryGetAggregateCache<TId, TDoc>([NotNullWhen(true)] out IAggregateCaching<TId, TDoc>? caching)
    {
        caching = null;
        return false;
    }

    private async Task processRangeAsync(EventRange range, CancellationToken _)
    {
        // A composite member writes into its parent's batch, inside the parent's turn. Queueing it again
        // would wait on the very turn it is running in.
        var queue = range.BatchBehavior == BatchBehavior.Individual ? range.Agent.TenantBatchQueue : null;
        if (queue == null)
        {
            await executeRangeAsync(range).ConfigureAwait(false);
            return;
        }

        await queue.RunAsync(() => executeRangeAsync(range), _abandonQueued.Token).ConfigureAwait(false);
    }

    private async Task executeRangeAsync(EventRange range)
    {
        if (_draining || _cancellation.IsCancellationRequested)
        {
            return;
        }

        using var activity = range.Agent.Metrics.TrackExecution(range);

        try
        {
            // Deliberately not a using declaration. A composite member is handed the parent composite's
            // shared batch, which the composite executes and disposes once every stage has run; a member
            // that disposed it would release the batch's session while later stages and the composite's
            // own flush still had operations to write. Same rule as GroupedProjectionExecution.
            var batch = await buildBatchAsync(range);

            // Executing the SQL commands for the ProjectionUpdateBatch. This disposes the batch.
            if (range.BatchBehavior == BatchBehavior.Individual)
            {
                await applyBatchOperationsToDatabaseAsync(range, batch).ConfigureAwait(false);
            }

            range.Agent.Metrics.UpdateProcessed(range.Size);
        }
        catch (Exception e) when (_cancellation.IsCancellationRequested)
        {
            // Shard is being torn down. A genuine cancellation side effect isn't a failure, but
            // anything else is at least logged before the teardown discards it (jasperfx#507)
            if (!CancellationExceptions.IsCancellationLike(e))
            {
                _logger.LogInformation(e,
                    "Discarding a failure while processing events for {Name} because the shard is being stopped, but the exception does not look like a cancellation side effect",
                    _shardName.Identity);
            }
        }
        catch (Exception e) when (range.BatchBehavior == BatchBehavior.Composite &&
                                  _store.ErrorHandlingOptions(Mode).SkipApplyErrors &&
                                  Composite.CompositeMemberApplyException.For(_shardName, e) != null)
        {
            activity?.AddException(e);
            throw Composite.CompositeMemberApplyException.For(_shardName, e)!;
        }
        catch (Exception e)
        {
            activity?.AddException(e);
            _logger.LogError(e,
                "Error trying to build and apply changes to event subscription {Name} from {Floor} to {Ceiling}",
                _shardName.Identity, range.SequenceFloor, range.SequenceCeiling);
            onFailed(e);
            await range.Agent.ReportCriticalFailureAsync(e).ConfigureAwait(false);
        }
        finally
        {
            activity?.Stop();
        }
    }

    protected virtual async Task<IProjectionBatch> buildBatchAsync(EventRange range)
    {
        IProjectionBatch? batch = null;
        try
        {
            var options = _store.ErrorHandlingOptions(Mode);

            // A composite member leaves skipping to the composite
            batch = options.SkipApplyErrors && range.BatchBehavior == BatchBehavior.Individual
                ? await buildBatchWithSkipping(range, _cancellation.Token).ConfigureAwait(false)
                : await buildBatchResilientlyAsync(range, _cancellation.Token).ConfigureAwait(false);
            return batch;
        }
        catch
        {
            // ⚠️ Null-checked, because the ONLY path that reaches this catch before `batch` is
            // assigned is the build throwing -- which is the very case this catch exists for. An
            // unguarded dispose raised a NullReferenceException that REPLACED the projection's own
            // exception (the `throw` below never ran), so every projection failure during batch
            // construction reported "Object reference not set to an instance of an object" and the
            // real cause was gone. See https://github.com/JasperFx/jasperfx/issues/847.
            if (batch is not null)
            {
                await batch.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    private async Task applyBatchOperationsToDatabaseAsync(EventRange range, IProjectionBatch batch)
    {
        // Epic #486 WS3: bound concurrent batch execute/commit sessions per database. Only
        // BatchBehavior.Individual ranges reach this method (composite members ride the parent's
        // batch and never execute), so the slot economy cannot deadlock on nested batches.
        var writeThrottle = range.Agent.BatchWriteThrottle;
        if (writeThrottle != null)
        {
            try
            {
                await writeThrottle.WaitAsync(_cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                // Shard is being torn down while queued for a write slot — nothing was executed,
                // so don't mark success and don't treat the teardown as a failure
                await batch.DisposeAsync().ConfigureAwait(false);
                return;
            }
        }

        try
        {
            // Polly is already around the basic retry here, so anything that gets past this
            // probably deserves a full circuit break
            await batch.ExecuteAsync(_cancellation.Token).ConfigureAwait(false);
            onCommitted(range);

            // A timed-out drain or a hard stop already reported the shard stopped; a late page must not undo that
            if (_cancellation.IsCancellationRequested)
            {
                return;
            }

            await range.Agent.MarkSuccessAsync(range.SequenceCeiling);

            if (Mode == ShardExecutionMode.Continuous)
            {
                _logger.LogInformation("Shard '{_shardName.Identity}': Executed updates for {Range}",
                    _shardName.Identity, range);
            }
        }
        catch (Exception e)
        {
            if (!_cancellation.IsCancellationRequested)
            {
                _logger.LogError(e,
                    "Failure in shard '{_shardName.Identity}' trying to execute an update batch for {Range}",
                    _shardName.Identity,
                    range);
                throw;
            }

            if (!CancellationExceptions.IsCancellationLike(e))
            {
                _logger.LogInformation(e,
                    "Discarding a failure while executing an update batch for {Range} in shard '{Identity}' because the shard is being stopped, but the exception does not look like a cancellation side effect",
                    range, _shardName.Identity);
            }
        }
        finally
        {
            writeThrottle.SafeRelease();
            await batch.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<IProjectionBatch> buildBatchWithSkipping(EventRange range,
        CancellationToken cancellationToken)
    {
        IProjectionBatch? batch = null;
        while (batch == null && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                batch = await buildBatchResilientlyAsync(range, cancellationToken).ConfigureAwait(false);
            }
            // jasperfx#1029: a systemic database failure is not this event's fault, so it pauses the shard
            // rather than being dead-lettered -- otherwise every following event would be skipped the same way
            catch (ApplyEventException e) when (!ProjectionExceptions.IsSystemicDatabaseFailure(e) &&
                                               range.Events.Any(x => x.Sequence == e.Event.Sequence))
            {
                await range.SkipEventSequence(e.Event.Sequence).ConfigureAwait(false);
                await range.Agent.RecordDeadLetterEventAsync(new DeadLetterEvent(e.Event, range.ShardName, e))
                    .ConfigureAwait(false);
            }
        }

        return batch!;
    }

    // jasperfx#1256: a build that fails transiently is built again for as long as the store's pipeline retries
    private protected Task<IProjectionBatch> buildBatchResilientlyAsync(EventRange range, CancellationToken cancellationToken)
        => ResilientBatchBuild.BuildAsync(_store.ResiliencePipeline, range,
            token => buildBatchWithNoSkippingAsync(range, token), cancellationToken);

    protected virtual async Task<IProjectionBatch> buildBatchWithNoSkippingAsync(EventRange range, CancellationToken cancellationToken)
    {
        IProjectionBatch<TOperations, TQuerySession>? batch = null;
        try
        {
            batch = range.ActiveBatch as IProjectionBatch<TOperations, TQuerySession> ??
                    await _store.StartProjectionBatchAsync(range, _database, Mode, _options, cancellationToken);

            var groups = range.Events.GroupBy(x => x.TenantId).ToArray();
            foreach (var group in groups)
            {
                var eventList = group.ToList();
                await using var session = batch.SessionForTenant(group.Key);

                // Call enrichment hook if the projection supports it
                if (_projection is IEventEnrichment<TQuerySession> enrichable)
                {
                    await enrichable.EnrichEventsAsync(session, eventList, cancellationToken);
                }

                await _projection.ApplyAsync(session, eventList, cancellationToken);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Subscription {Name} failed while creating a SQL batch for updates for events from {Floor} to {Ceiling}",
                _shardName.Identity, range.SequenceFloor, range.SequenceCeiling);

            if (batch != null)
            {
                await batch!.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }

        return batch;
    }
}