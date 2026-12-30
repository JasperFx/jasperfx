using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

public class CompositeExecution<TOperations, TQuerySession> : ProjectionExecution<TOperations, TQuerySession>,
    ISubscriptionExecution
    where TOperations : TQuerySession, IStorageOperations
{
    private readonly IReadOnlyList<ExecutionStage> _inners;
    private readonly EventFilterable _filtering;
    private readonly bool _replayEligible;
    private readonly CompositeProjection<TOperations, TQuerySession>? _composite;
    private readonly CompositeIdentityRebuilds<TOperations, TQuerySession>? _identityRebuilds;

    public CompositeExecution(ShardName shardName, AsyncOptions options, IEventStore<TOperations, TQuerySession> store, IEventDatabase database, IJasperFxProjection<TOperations> projection, ILogger logger, IReadOnlyList<ExecutionStage> inners, bool replayEligible = true) : base(shardName, options, store, database, projection, logger)
    {
        _inners = inners;
        _replayEligible = replayEligible;
        _composite = projection as CompositeProjection<TOperations, TQuerySession>;
        if (_composite != null)
        {
            _identityRebuilds = new CompositeIdentityRebuilds<TOperations, TQuerySession>(_composite, store, database,
                shardName, logger);
        }

        // The composite projection is itself an EventFilterable; the replay loader uses it to scope the
        // single pass the same way the continuous shard does.
        _filtering = projection as EventFilterable ?? new EventFilterable();
    }

    /// <summary>
    /// jasperfx#684: <see cref="CompositeProjection{TOperations,TQuerySession}.KeepUnchangedMembers" /> applies. Set by
    /// the composite when it builds this execution.
    /// </summary>
    internal bool KeepsUnchangedMembers { get; init; }

    private IReadOnlySet<string>? _deletionsTaken;

    // The position each kept member skips to, read from the members' own progression rows before the first range.
    // Null until then, and always null when members are not kept.
    private Dictionary<ISubscriptionExecution, long>? _keptThrough;

    private async Task<IReadOnlyDictionary<ISubscriptionExecution, long>?> keptThroughAsync(EventRange range,
        CancellationToken token)
    {
        if (!KeepsUnchangedMembers) return null;

        if (_keptThrough == null)
        {
            var kept = new Dictionary<ISubscriptionExecution, long>();
            foreach (var execution in _inners.SelectMany(x => x.Executions))
            {
                if (execution is CompositeExecution<TOperations, TQuerySession>) continue;

                // A member's row only runs ahead of the composite's when the composite was bumped (or rebuilt) and the
                // member was not. In lockstep, which is every range after the replay passes it, the two are equal.
                var position = await _database.ProjectionProgressFor(execution.ShardName, token).ConfigureAwait(false);
                if (position > range.SequenceFloor)
                {
                    kept[execution] = position;
                    _logger.LogInformation(
                        "Composite member {Member} kept its progress at {Position}, so it skips the replay of {Composite} up to there",
                        execution.ShardName.Identity, position, _shardName.Identity);
                }
            }

            _keptThrough = kept;
        }

        // Once every kept member is past its position it is an ordinary member again
        return _keptThrough.Values.Any(x => x > range.SequenceFloor) ? _keptThrough : null;
    }

    public override bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
    {
        // jasperfx#1573: only for a rebuild. A continuous shard that starts at 0 asks too.
        if (Mode == ShardExecutionMode.Rebuild &&
            _composite is { } composite &&
            RebuildStrategyDecision.For(composite.Options, composite, _store).Effective == RebuildStrategy.ByIdentity)
        {
            executor = new CompositeByIdentityReplayExecutor<TOperations, TQuerySession>(composite, _store, _database,
                _logger, buildSinglePass);
            return true;
        }

        executor = buildSinglePass();
        return executor != null;
    }

    private IReplayExecutor? buildSinglePass()
    {
        if (!_replayEligible) return null;

        var loader = _store.BuildEventLoader(_database, _logger, _filtering, _options, _shardName);
        return new CompositeReplayExecutor(_shardName, loader, this, _database, _options, _logger);
    }

    void ISubscriptionExecution.AbandonBuild()
    {
        foreach (var execution in _inners.SelectMany(x => x.Executions)) execution.AbandonBuild();
    }

    // jasperfx#1571: the members move in lockstep with the composite, so what it committed is what they did
    async Task ISubscriptionExecution.MaintainSliceIndexAsync(long committed, CancellationToken token)
    {
        foreach (var execution in _inners.SelectMany(x => x.Executions))
        {
            await execution.MaintainSliceIndexAsync(committed, token).ConfigureAwait(false);
        }
    }

    // jasperfx#1573
    bool ISubscriptionExecution.TryGetIdentityRebuilder([NotNullWhen(true)] out IIdentityRebuilder? rebuilder)
    {
        rebuilder = _identityRebuilds;
        return rebuilder != null;
    }

    private protected override void onCommitted(EventRange range)
    {
        if (range.Repair != null) _identityRebuilds?.Complete(range.Repair, range.SequenceCeiling);
    }

    private protected override void onFailed(Exception exception) => _identityRebuilds?.FaultBound(exception);

    private protected override void onStopped() => _identityRebuilds?.AbandonAll();

    // Members that skip failing events don't build again by themselves: what they wrote, and what it led to in later
    // stages, is in the one batch of the composite. So that batch is thrown away and all of it is built again, with the
    // event left out for the member that failed on it. The same goes for the rebuild of one document that fails: it is
    // left out, and the rest of the batch carries on.
    protected override async Task<IProjectionBatch> buildBatchAsync(EventRange range)
    {
        while (true)
        {
            _cancellation.Token.ThrowIfCancellationRequested();

            ShardName failed;
            IReadOnlyList<ApplyEventException> failures;
            try
            {
                return await buildBatchResilientlyAsync(range, _cancellation.Token).ConfigureAwait(false);
            }
            catch (CompositeRepairException e)
            {
                _logger.LogWarning(e.InnerException,
                    "The rebuild of {Identity} in {Projection} failed; {Shard} carries on without it",
                    range.Repair?.Request.Identity, range.Repair?.Request.Member, _shardName.Identity);
                _identityRebuilds!.FaultBound(e.InnerException!);
                continue;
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
        // The store's resilience pipeline builds a range again too
        range.CompositeBuild ??= new CompositeBuild(_inners, _deletionsTaken ??= _composite?.MembersWhoseDeletionsAreTaken(_shardName));
        range.CompositeBuild.StartAttempt(range);

        IProjectionBatch<TOperations, TQuerySession>? batch = null;
        try
        {
            batch = await _store.StartProjectionBatchAsync(range, _database, Mode, _options, cancellationToken);

            range.ActiveBatch = batch;

            var keptThrough = await keptThroughAsync(range, cancellationToken).ConfigureAwait(false);

            // jasperfx#1573: not while some members skip the range. The request waits for a batch that all of them build.
            range.Repair = keptThrough == null && Mode != ShardExecutionMode.Rebuild ? _identityRebuilds?.Take() : null;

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

                await stage.ExecuteDownstreamAsync(range, keptThrough);
            }

            if (range.Repair?.Request.InSameBatch is { } inSameBatch)
            {
                try
                {
                    await inSameBatch(batch).ConfigureAwait(false);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new CompositeRepairException(e);
                }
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
            // The caller says what became of a rebuild that failed
            if (e is not CompositeRepairException)
            {
                _logger.LogError(e,
                    "Subscription {Name} failed while creating a SQL batch for updates for events from {Floor} to {Ceiling}",
                    _shardName.Identity, range.SequenceFloor, range.SequenceCeiling);
            }

            if (batch != null)
            {
                await batch!.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }
}
