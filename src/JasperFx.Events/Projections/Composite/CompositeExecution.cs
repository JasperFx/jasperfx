using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

public class CompositeExecution<TOperations, TQuerySession> : ProjectionExecution<TOperations, TQuerySession>
    where TOperations : TQuerySession, IStorageOperations
{
    private readonly IReadOnlyList<ExecutionStage> _inners;
    private readonly EventFilterable _filtering;
    private readonly bool _replayEligible;

    public CompositeExecution(ShardName shardName, AsyncOptions options, IEventStore<TOperations, TQuerySession> store, IEventDatabase database, IJasperFxProjection<TOperations> projection, ILogger logger, IReadOnlyList<ExecutionStage> inners, bool replayEligible = true) : base(shardName, options, store, database, projection, logger)
    {
        _inners = inners;
        _replayEligible = replayEligible;

        // The composite projection is itself an EventFilterable; the replay loader uses it to scope the
        // single pass the same way the continuous shard does.
        _filtering = projection as EventFilterable ?? new EventFilterable();
    }

    public override bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = null;
        if (!_replayEligible)
        {
            return false;
        }

        var loader = _store.BuildEventLoader(_database, _logger, _filtering, _options, _shardName);
        executor = new CompositeReplayExecutor(_shardName, loader, this, _database, _options, _logger);
        return true;
    }

    // Members that skip failing events don't build again by themselves: what they wrote, and what it led to in later
    // stages, is in the one batch of the composite. So that batch is thrown away and all of it is built again, with the
    // event left out for the member that failed on it.
    protected override async Task<IProjectionBatch> buildBatchAsync(EventRange range)
    {
        if (!_store.ErrorHandlingOptions(Mode).SkipApplyErrors)
        {
            return await base.buildBatchAsync(range).ConfigureAwait(false);
        }

        var repeated = new RepeatedBuild();
        while (true)
        {
            _cancellation.Token.ThrowIfCancellationRequested();

            ShardName failed;
            IReadOnlyList<ApplyEventException> failures;
            try
            {
                return await buildBatchWithNoSkippingAsync(range, _cancellation.Token).ConfigureAwait(false);
            }
            catch (CompositeMemberApplyException e)
            {
                failed = e.Member;
                failures = e.Failures;

                // One event can fail for several documents, and is left out once
                var skipped = 0;
                foreach (var failure in failures)
                {
                    if (range.CompositeBuild!.TrySkip(failed, failure.Event)) skipped++;
                }

                // Nothing was left out, so the next attempt would fail in the same way
                if (skipped == 0) ExceptionDispatchInfo.Throw(e.InnerException!);
            }
            catch (CompositeMemberFailedException e)
            {
                if (!repeated.CanRepeat(e.InnerException!)) ExceptionDispatchInfo.Throw(e.InnerException!);

                await repeated.WaitAsync(_cancellation.Token).ConfigureAwait(false);
                continue;
            }

            foreach (var failure in failures)
            {
                range.Agent.MarkSkipped(failure.Event.Sequence);
                await range.Agent.RecordDeadLetterEventAsync(new DeadLetterEvent(failure.Event, failed, failure))
                    .ConfigureAwait(false);
            }
        }
    }

    protected override async Task<IProjectionBatch> buildBatchWithNoSkippingAsync(EventRange range, CancellationToken cancellationToken)
    {
        range.CompositeBuild ??= new CompositeBuild(_inners);
        range.CompositeBuild.StartAttempt(range);

        IProjectionBatch<TOperations, TQuerySession>? batch = null;
        try
        {
            batch = await _store.StartProjectionBatchAsync(range, _database, Mode, _options, cancellationToken);

            range.ActiveBatch = batch;

            foreach (var stage in _inners)
            {
                // marten#4729: member executions default to ShardExecutionMode.Continuous and are never
                // touched by CompositeReplayExecutor (which only sets the parent's Mode). Without this the
                // optimized composite rebuild would run members in Continuous and fire their side effects
                // (RaiseSideEffects -> PublishMessage/AppendEvent), unlike the classic single-stream rebuild.
                // Propagating the composite's Mode keeps members in CatchUp/Rebuild during a rebuild
                // (side effects suppressed) and in Continuous during genuine continuous operation.
                foreach (var execution in stage.Executions)
                {
                    execution.Mode = Mode;
                }

                await stage.ExecuteDownstreamAsync(range);
            }

            // Compact each child execution's aggregate caches now that every stage has run.
            // BuildBatchAsync skipped per-stage compaction because downstream stages need to
            // read the upstream's in-flight entities; we do it once here at the composite
            // boundary instead. See JasperFx/marten#4329.
            foreach (var stage in _inners)
            {
                foreach (var execution in stage.Executions)
                {
                    await execution.CompactCachesAsync();
                }
            }

            return batch;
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
    }
}
