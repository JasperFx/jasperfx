using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

public partial class SubscriptionAgent : ISubscriptionAgent, IAsyncDisposable
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Block<Command> _commandBlock;
    private readonly ISubscriptionExecution _execution;
    private readonly IEventLoader _loader;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly ShardStateTracker _tracker;

    private TaskCompletionSource? _rebuild;
    private IDaemonRuntime _runtime = new NulloDaemonRuntime();
    private ITimer? _heartbeatTimer;

    // #4721: true while a continuous-startup optimized rebuild runs OFF the command-loop consumer.
    // Only ever read/written on the command-loop thread (Apply), so it needs no synchronization.
    // While set, the command loop keeps draining RangeCompleted/HighWater bookkeeping but does NOT
    // start continuous loading, so the rebuild's MarkSuccessAsync posts cannot deadlock the bounded
    // command channel and continuous loading cannot race the rebuild over the same events.
    private bool _replaying;
    private Task? _replayTask;

    // marten#6538: both from the request of the last StartAsync
    private bool _disableOptimizedReplay;
    private LiveStart? _liveStart;
    private SilentReplay? _silentReplay;

    // The continuous-startup optimized rebuild running off the command loop (#4721), for tests that wait on it
    internal Task? ReplayTask => _replayTask;

    // jasperfx#598/#610: blue/green side-effect gate state. _sideEffectGateMark is the highest PRIOR
    // version's persisted progression (0 = no gate); while committed progression sits below it this
    // agent runs normally but suppresses side effects, and clamps its loading ceiling to the mark so
    // no page ever straddles it. Both are only WRITTEN on the command-loop thread; the suppression
    // flag is volatile because the executions read it from their own threads through
    // EventRange.Agent.SideEffectsSuppressed.
    private long _sideEffectGateMark;
    private volatile bool _sideEffectsSuppressed;

    // jasperfx#598/#610: the daemon's warm-up governor and this agent's standing on it.
    // 0 = no slot wanted or held, 1 = a waiter is queued, 2 = a slot is held. Interlocked rather than
    // command-loop-only because the release has to be safe from DisposeAsync racing the waiter.
    private SemaphoreSlim? _warmupThrottle;
    private int _warmupSlot;

    public SubscriptionAgent(ShardName name, AsyncOptions options, TimeProvider timeProvider, IEventLoader loader,
        ISubscriptionExecution execution, ShardStateTracker tracker, ISubscriptionMetrics metrics, ILogger logger)
    {
        Options = options;
        _timeProvider = timeProvider;
        _loader = loader;
        _execution = execution;
        _tracker = tracker;
        Metrics = metrics;
        _logger = logger;
        Name = name;

        _commandBlock = new Block<Command>(Apply);

        ProjectionShardIdentity = name.Identity;

        // Last-resort sink for exceptions escaping the command loop. Without this, a failed
        // command fell into Block<T>'s invisible default error handler and the agent silently
        // stopped making progress (jasperfx#506). ReportCriticalFailureAsync does not post back
        // onto the command block, so there is no recursion here
        _commandBlock.OnError = (command, ex) =>
        {
            _logger.LogError(ex, "Error processing daemon command {Command} for shard {Identity}",
                command, ProjectionShardIdentity);

            _ = Task.Run(async () =>
            {
                try
                {
                    await ReportCriticalFailureAsync(ex).ConfigureAwait(false);
                }
                catch (Exception reportingException)
                {
                    _logger.LogError(reportingException,
                        "Failure while reporting a critical failure for shard {Identity}",
                        ProjectionShardIdentity);
                }
            });
        };
    }

    // marten#6551: whether a start at 0 beside events goes through them in a replay, which raises no side effects
    internal bool HasOptimizedReplay => _execution.TryBuildReplayExecutor(out _);

    // Exposed so tests can assert how the daemon composed this agent's loader (jasperfx#494)
    internal IEventLoader Loader => _loader;

    // Epic #486 WS3: surface the owning daemon's batch-write governor to the projection
    // executions (they only see this agent via EventRange.Agent). The runtime is the daemon
    // once StartAsync/ReplayAsync has run; the Nullo default yields null = unbounded.
    public SemaphoreSlim? BatchWriteThrottle => _runtime.BatchWriteThrottle;

    public TenantBatchQueue? TenantBatchQueue => _runtime.TenantBatchQueueFor(Name);

    public string ProjectionShardIdentity { get; }

    public CancellationToken CancellationToken => _cancellation.Token;

    // Making the setter internal so the test harness can override it
    // It's naughty, will make some people get very upset, and
    // makes unit testing much simpler. I'm not ashamed
    public long LastEnqueued { get; set; }

    public long LastCommitted { get; set; }

    public long HighWaterMark { get; set; }

    // jasperfx#525: highest range ceiling a deferred rebuild has BUFFERED (accumulated in memory) but not yet
    // committed. Kept >= LastCommitted at all times. Loading back-pressure is measured against this rather than
    // LastCommitted so a deferred rebuild — whose LastCommitted intentionally lags until the next flush — keeps
    // pumping pages instead of stalling. Only touched on the command-loop thread.
    private long _bufferedCeiling;

    // The store's tenant load budget, when this is a tenant shard and one is configured. Bound at StartAsync and
    // ReplayAsync. The pages it covers are released as they commit, and everything still held on stop or failure.
    private TenantLoadGovernor? _loadGovernor;
    private int _loadGrantPending; // 1 while a granted reservation for the next page has not been used
    private readonly object _loadedLock = new();
    private readonly Queue<(long Ceiling, int Events)> _loadedPages = new();
    private long _loadedEvents;

    public TenantLoadGovernor? TenantLoadGovernor => _loadGovernor;

    // Volatile: the warm-up slot waiter (jasperfx#598) runs off the command loop and reads this to
    // decide whether the slot it just won still has an owner.
    private volatile bool _disposed;

    public async ValueTask DisposeAsync()
    {
        // jasperfx#540: be idempotent. A faulted start is now torn down at the point of failure (see
        // JasperFxAsyncDaemon.tryStartAgentAsync), and the daemon's start caller ALSO disposes the agent
        // on a false return -- so the same agent can legitimately be disposed twice. Guard so the second
        // call is a harmless no-op rather than re-cancelling/re-completing/re-disposing the execution.
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // jasperfx#598: hand back the warm-up slot before anything else, so a shard torn down mid
        // warm-up cannot starve the next one out of the throttle for the daemon's lifetime.
        releaseWarmupSlot();
        releaseLoadBudget();

        await stopHeartbeatAsync().ConfigureAwait(false);

        await _cancellation.CancelAsync().ConfigureAwait(false);
        _commandBlock.Complete();
        await _execution.DisposeAsync().ConfigureAwait(false);
    }

    // jasperfx#1022: the heartbeat is a recurring System.Threading.Timer, so the runtime's timer queue roots
    // it, and its callback roots this agent and everything the agent holds (tracker, execution, loader, and
    // through them the store). Every path that ends the agent has to come through here, not only
    // DisposeAsync: a graceful stop that left it armed kept every stopped daemon's agents -- and their hosts
    // -- alive for the life of the process.
    private async ValueTask stopHeartbeatAsync()
    {
        var timer = Interlocked.Exchange(ref _heartbeatTimer, null);
        if (timer != null)
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }
    }

    public ShardName Name { get; }

    public AsyncOptions Options { get; }

    public ErrorHandlingOptions ErrorOptions { get; private set; } = new();

    /// <inheritdoc />
    public long StorageGeneration { get; internal set; }

    public async Task ReportCriticalFailureAsync(Exception ex, long lastProcessed)
    {
        await ReportCriticalFailureAsync(ex).ConfigureAwait(false);
        await MarkSuccessAsync(lastProcessed);
    }

    /// <summary>
    ///     The exception this agent most recently reported through <see cref="ReportCriticalFailureAsync(Exception)" />.
    ///     Set synchronously, before the failure is published, so a caller that has awaited the work that
    ///     faulted can read it without depending on the tracker's asynchronous delivery to listeners
    ///     (jasperfx#1134).
    /// </summary>
    internal Exception? CriticalException { get; private set; }

    public async Task ReportCriticalFailureAsync(Exception ex)
    {
        CriticalException = ex;

        // jasperfx#1339: read before this method cancels the agent itself. A failure that reaches here after the agent
        // was told to stop (or after an earlier failure stopped it) is classified as never transient when it looks like
        // a side effect of that stop, so a supervisor does not restart a shard that was stopped on purpose.
        var wasStopping = _cancellation.IsCancellationRequested || _disposed;

        try
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
            await _execution.HardStopAsync().ConfigureAwait(false);
            releaseLoadBudget();

            // jasperfx#565: every failure path in the daemon funnels through here, so this is the one
            // place the reason gets classified. Published on the ShardState AND held on the agent, because
            // the two consumers differ: the tracker feeds observers and the persisted extended progression
            // row, while an external supervisor (Wolverine's EventSubscriptionAgent) polls the live agent.
            // PauseReason keeps carrying the full exception text it always did.
            var failure = ShardFailure.For(ex, _timeProvider.GetUtcNow(), wasStopping);

            // jasperfx#1572: the store refuses the batch of an agent that missed a switch of the projection's tables the
            // way it refuses a second agent's. Only the first is nobody's mistake, and the daemon starts it again.
            if (failure.Category == ShardFailureCategory.ProgressionOutOfOrder &&
                await _runtime.WasStorageSwitchedAsync(Name, StorageGeneration).ConfigureAwait(false))
            {
                failure = failure with { Category = ShardFailureCategory.StorageSwitched };
            }

            Failure = failure;

            // jasperfx#1501: decided by the classified category rather than the exception's type, so a progression
            // conflict that reaches here wrapped, or as a store's duplicate key on the progression row's first insert,
            // stops the shard as a bare ProgressionProgressOutOfOrderException always has
            if (failure.Category is ShardFailureCategory.ProgressionOutOfOrder or ShardFailureCategory.StorageSwitched)
            {
                PausedTime = null;
                Status = AgentStatus.Stopped;
                await _tracker.PublishAsync(stamp(new ShardState(Name, LastCommitted)
                {
                    Action = ShardAction.Stopped,
                    Exception = ex,
                    AgentStatus = "Stopped",
                    PauseReason = failure.Detail,
                    Failure = failure,
                    LastHeartbeat = _timeProvider.GetUtcNow()
                }));
            }
            else
            {
                PausedTime = _timeProvider.GetUtcNow();
                Status = AgentStatus.Paused;
                await _tracker.PublishAsync(stamp(new ShardState(Name, LastCommitted)
                {
                    Action = ShardAction.Paused,
                    Exception = ex,
                    AgentStatus = "Paused",
                    PauseReason = failure.Detail,
                    Failure = failure,
                    LastHeartbeat = _timeProvider.GetUtcNow()
                }));
            }

            if (Mode == ShardExecutionMode.Rebuild)
            {
                _rebuild?.SetException(ex);
            }

            await DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to pause subscription agent {Name}", ProjectionShardIdentity);
        }
    }

    long ISubscriptionAgent.Position => LastCommitted;

    public AgentStatus Status { get; private set; } = AgentStatus.Running;

    public async Task StopAndDrainAsync(CancellationToken token)
    {
        try
        {
            // Let the command block finish first
            _commandBlock.Complete();

            await _cancellation.CancelAsync().ConfigureAwait(false);

            // jasperfx#1231: wait for the command the loop is in the middle of before draining the execution. That is
            // usually a page load, which the cancellation above ends, and a load that comes back after a stop drops
            // its page (loadNextAsync). Draining first let a page that was loading land in an execution block that
            // was already complete: "The channel has been closed", reported as this shard's failure, which failed a
            // CatchUpAsync that had stopped the agent itself.
            await waitForCommandLoopAsync(token).ConfigureAwait(false);

            await _execution.StopAndDrainAsync(token).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            // Just get out of here.
        }
        catch (OperationCanceledException)
        {
            // Nothing, just from shutting down
        }
        catch (Exception e)
        {
            throw new ShardStopException(ProjectionShardIdentity, e);
        }
        finally
        {
            // jasperfx#598: a graceful stop does not dispose the agent (the daemon disposes what it drops,
            // but a caller holding an agent of its own may not), so this is the only place a shard stopped
            // mid warm-up is sure to hand its throttle slot back. Without it, one stopped shard starves the
            // warm-up throttle for the daemon's lifetime.
            releaseWarmupSlot();

            // Pages a drained execution never committed would otherwise hold the store's load budget forever
            releaseLoadBudget();

            // jasperfx#1022: a drained agent cannot run again (its command block is complete), so nothing is
            // lost by stopping its heartbeat here, whether or not anything disposes it afterward.
            await stopHeartbeatAsync().ConfigureAwait(false);

            _logger.LogInformation("Stopped projection agent {Name}", ProjectionShardIdentity);
            Status = AgentStatus.Stopped;
            await _tracker.PublishAsync(stamp(new ShardState(Name, LastCommitted)
            {
                Action = ShardAction.Stopped,
                AgentStatus = "Stopped",
                LastHeartbeat = _timeProvider.GetUtcNow()
            }));
        }
    }

    // Bounded by the same token as the drain that follows it. If the command outlives the token, the drain below is
    // cut short the same way, and the late load still drops its page because the agent is already cancelled.
    private async Task waitForCommandLoopAsync(CancellationToken token)
    {
        try
        {
            await _commandBlock.WaitForCompletionAsync().WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Out of time for this stop; carry on to the execution, which completes its block either way
        }
    }

    public async Task HardStopAsync()
    {
        await _execution.HardStopAsync().ConfigureAwait(false);
        await DisposeAsync().ConfigureAwait(false);

        // jasperfx#716: set the agent's OWN status too, exactly as StopAndDrainAsync's finally does.
        // Publishing AgentStatus="Stopped" on the tracker only reaches the observers and the persisted
        // extended-progression row; an external supervisor that POLLS this object read Running on an
        // agent this method has just disposed. Wolverine's EventSubscriptionAgent is exactly such a
        // supervisor -- GH-3519 made its wrapper Status delegate here so NodeAgentController could see a
        // dead shard -- and its own guards are spelled `Status != AgentStatus.Stopped`.
        //
        // The rebuild path happens to mask it: rebuildProjection hard-stops the continuous agent and
        // then rebuildAgent's stopIfRunningAsync reaches the SAME registered object and StopAndDrains
        // it, which does set Stopped. The exposure is a caller with nothing behind it -- most obviously
        // tryStartAgentAsync's teardown of a faulted start, whose own comment cites GH-3519 as the thing
        // it is protecting.
        Status = AgentStatus.Stopped;

        await _tracker.PublishAsync(stamp(new ShardState(Name, LastCommitted)
        {
            Action = ShardAction.Stopped,
            AgentStatus = "Stopped",
            LastHeartbeat = _timeProvider.GetUtcNow()
        }));
    }

    public async Task StartAsync(SubscriptionExecutionRequest request)
    {
        Mode = request.Mode;
        _execution.Mode = request.Mode;
        ErrorOptions = request.ErrorHandling;
        _runtime = request.Runtime;
        StorageGeneration = request.StorageGeneration;
        bindLoadGovernor();

        // jasperfx#565: a fresh start supersedes whatever paused this agent last. Clearing it here (rather
        // than leaving the last reason hanging around) is what keeps a supervisor from alerting on a
        // failure the operator already recovered from.
        Failure = null;

        _disableOptimizedReplay = request.DisableOptimizedReplay;
        _liveStart = request.LiveStart;
        _silentReplay = request.SilentReplay;

        // jasperfx#598/#610: arm the blue/green side-effect gate BEFORE the Start command is posted, so the
        // very first page the command loop loads is already clamped to the gate mark and already suppressed.
        // Only meaningful for a Continuous start: a Rebuild suppresses side effects wholesale anyway.
        if (request.Mode == ShardExecutionMode.Continuous && request.SideEffectGateMark > request.Floor)
        {
            _sideEffectGateMark = request.SideEffectGateMark;
            _sideEffectsSuppressed = true;
            _warmupThrottle = request.Runtime.SideEffectGateWarmupThrottle;

            _logger.LogInformation(
                "Projection agent {Name} is starting inside the blue/green side-effect gate: it runs from {Floor} with side effects SUPPRESSED and enables them on reaching the prior version's mark of {Mark}",
                ProjectionShardIdentity, request.Floor, _sideEffectGateMark);
        }

        // jasperfx#1263: before the first page, so that batch finds the set loaded instead of reading it again
        var loadedParked = request.Mode == ShardExecutionMode.Continuous && await loadParkedAsync().ConfigureAwait(false);

        await _commandBlock.PostAsync(Command.Started(request.StartingHighWater ?? _tracker.HighWaterMark, request.Floor));
        await _tracker.PublishAsync(stamp(new ShardState(Name, request.Floor)
        {
            Action = ShardAction.Started,
            AgentStatus = "Running",
            LastHeartbeat = _timeProvider.GetUtcNow()
        }));

        startHeartbeatTimer();

        // jasperfx#1263: a replay or discard asked for while the shard was stopped runs now, not after the next event
        if (loadedParked) pollParkedRequests();

        _logger.LogInformation("Started projection agent {Name}", ProjectionShardIdentity);
    }

    /// <summary>
    /// jasperfx#598/#610: true while this agent is catching up over events the PRIOR version of the
    /// projection already processed, so <c>RaiseSideEffects</c> must not fire for them. Read by the
    /// executions off their own threads via <see cref="EventRange.Agent"/>.
    /// </summary>
    public bool SideEffectsSuppressed => _sideEffectsSuppressed;

    // Stamp what this agent knows about itself onto every state it publishes. EVERY publish in this
    // class goes through here — a publish that skips it reports the agent's defaults rather than its
    // actual condition, which is exactly the bug jasperfx#681 was.
    private ShardState stamp(ShardState state)
    {
        // jasperfx#681: ShardMode.rebuilding had no writer anywhere in the tree, so every state this
        // agent published claimed `continuous` — including the ones published during a replay. The
        // agent already knows better; it just knows it on a different enum. Only Rebuild maps to
        // rebuilding: CatchUp is a shard catching up under normal operation, and telling those two
        // apart is the whole point of the distinction.
        state.Mode = Mode == ShardExecutionMode.Rebuild ? ShardMode.rebuilding : ShardMode.continuous;

        // jasperfx#598/#610: the warm-up window, so an operator watching the shard can tell "running,
        // but not emitting side effects yet" from "running normally" — the distinction that was
        // invisible while the warm-up hid inside the start path.
        //
        // Mark first, flag second: completeSideEffectGateAsync clears the flag before zeroing the mark, so
        // a publisher on another thread (MarkSuccessAsync, the heartbeat timer) racing the flip either
        // stamps a consistent pair or stamps nothing — never "suppressed, gated on 0".
        var mark = Interlocked.Read(ref _sideEffectGateMark);
        if (mark > 0 && _sideEffectsSuppressed)
        {
            state.SideEffectsSuppressed = true;
            state.SideEffectGateMark = mark;
        }

        // marten#6003: null for a shard that doesn't park, so a consumer can tell it from one with nothing parked
        if (_execution.TryGetParkingHost(out var parking) && parking.ParkedCount is { } parked)
        {
            state.ParkedCount = parked;
        }

        // jasperfx#1321
        if (Mode == ShardExecutionMode.Rebuild)
        {
            state.RebuildStrategy = _rebuildStrategy;
            state.RebuildProgress = _rebuildProgress;
        }

        return state;
    }

    // jasperfx#1321: only set, and only published, while this agent replays
    private RebuildStrategyDecision? _rebuildStrategy;
    private volatile RebuildByIdentityStatus? _rebuildProgress;

    // jasperfx#1572: for the report on a copy that is built by identity, whose tracker nobody reads
    internal RebuildByIdentityStatus? RebuildProgress => _rebuildProgress;

    public async ValueTask MarkRebuildProgressAsync(RebuildByIdentityStatus progress)
    {
        _rebuildProgress = progress;
        await _tracker.PublishAsync(stamp(new ShardState(Name, LastCommitted)
        {
            Action = ShardAction.Updated,
            LastHeartbeat = _timeProvider.GetUtcNow(),
            AgentStatus = Status.ToString()
        }));
    }

    // jasperfx#598/#610: the ceiling this agent may load up to. Inside the gate's warm-up window that is
    // the gate mark rather than the real high water, so no page ever STRADDLES the mark — a straddling
    // page would force a choice between re-emitting side effects the prior version already emitted and
    // dropping the ones only this version owes. The real high water still drives the reported gap.
    private long loadingCeiling()
    {
        var mark = Interlocked.Read(ref _sideEffectGateMark);
        return mark > 0 ? Math.Min(HighWaterMark, mark) : HighWaterMark;
    }

    // jasperfx#598/#610: committed progression has reached the prior version's mark, so everything from
    // here on is history the prior version never covered. Enable side effects, give the warm-up slot back,
    // and say so on the tracker and in the log. Runs on the command-loop thread only.
    private async Task completeSideEffectGateAsync()
    {
        _sideEffectsSuppressed = false;
        var mark = Interlocked.Exchange(ref _sideEffectGateMark, 0);
        releaseWarmupSlot();

        _logger.LogInformation(
            "Projection agent {Name} finished its side-effect-suppressed warm-up at {Mark}; side effects are enabled from here on",
            ProjectionShardIdentity, mark);

        await _tracker.PublishAsync(stamp(new ShardState(Name, LastCommitted)
        {
            Action = ShardAction.Updated,
            AgentStatus = Status.ToString(),
            LastHeartbeat = _timeProvider.GetUtcNow()
        }));
    }

    // jasperfx#598/#610: admission to the daemon's warm-up throttle. Returns true when this agent may
    // load — either the throttle is unset (unbounded) or a slot is already held. Otherwise it queues a
    // waiter OFF the command loop and returns false; the loop resumes on Command.WarmupSlotGranted.
    // Waiting inline would wedge this agent's high-water and completion bookkeeping for the whole queue
    // time, which at hundreds of gated shards is exactly the stall this issue exists to remove.
    private bool tryEnterWarmup()
    {
        var throttle = _warmupThrottle;
        if (throttle == null)
        {
            return true;
        }

        var standing = Interlocked.CompareExchange(ref _warmupSlot, 1, 0);
        if (standing == 2) return true;   // already holding a slot
        if (standing == 1) return false;  // a waiter is already queued

        _ = Task.Run(() => awaitWarmupSlotAsync(throttle));
        return false;
    }

    private async Task awaitWarmupSlotAsync(SemaphoreSlim throttle)
    {
        try
        {
            await throttle.WaitAsync(_cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Torn down while queued. A cancelled wait never took a permit, and the standing was
            // already reset to 0 by DisposeAsync's release, so there is nothing to hand back.
            return;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        Interlocked.Exchange(ref _warmupSlot, 2);

        // The agent may have been disposed between the permit being granted and this line. Check AFTER
        // publishing the standing so the release below and DisposeAsync's release cannot both fire:
        // whichever runs second sees a standing of 0 from the other's Interlocked.Exchange.
        if (_disposed || _cancellation.IsCancellationRequested)
        {
            releaseWarmupSlot();
            return;
        }

        try
        {
            await _commandBlock.PostAsync(Command.WarmupSlotGranted()).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The grant will never be consumed (the block is completed, the agent is going away), so
            // the slot would sit held forever. Hand it straight back.
            _logger.LogDebug(e, "Could not deliver a side-effect gate warm-up slot to {Name}; releasing it",
                ProjectionShardIdentity);
            releaseWarmupSlot();
        }
    }

    private void releaseWarmupSlot()
    {
        if (Interlocked.Exchange(ref _warmupSlot, 0) == 2)
        {
            _warmupThrottle.SafeRelease();
        }
    }

    private bool tryBuildReplayExecutor(SubscriptionExecutionRequest request,
        [NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = null;
        if (request.DisableOptimizedReplay || !_execution.TryBuildReplayExecutor(out executor)) return false;

        // jasperfx#1571: by identity only when the daemon decided so. It knows what the projection can't, such as a slice
        // index that isn't complete, and it only hands over a ceiling when it did.
        if (executor is IRebuildsByIdentity byIdentity &&
            request.RebuildStrategy is not { Effective: RebuildStrategy.ByIdentity })
        {
            executor = byIdentity.BySequence;
        }

        return executor != null;
    }

    public async Task ReplayAsync(SubscriptionExecutionRequest request, long highWaterMark, TimeSpan timeout)
    {
        Mode = ShardExecutionMode.Rebuild;
        _rebuild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _execution.Mode = ShardExecutionMode.Rebuild;
        ErrorOptions = request.ErrorHandling;
        _runtime = request.Runtime;
        StorageGeneration = request.StorageGeneration;
        bindLoadGovernor();
        Failure = null; // jasperfx#565: see StartAsync
        LastCommitted = request.Floor; // Force it to start here!
        _bufferedCeiling = request.Floor; // jasperfx#525
        _rebuildStrategy = request.RebuildStrategy; // jasperfx#1321
        _rebuildProgress = null;

        try
        {
            if (tryBuildReplayExecutor(request, out var executor))
            {
                _logger.LogInformation("Starting optimized rebuild for projection/subscription {ShardName}",
                    Name.Identity);
                if (executor is IHasIdleTimeout idle)
                {
                    // jasperfx#1321: a rebuild by identity is under the timeout page by page, not as a whole. It can
                    // be far larger than anything a fixed time fits, and what it has done is kept either way.
                    idle.IdleTimeout = timeout;
                    await executor.StartAsync(request, this, request.Cancellation).ConfigureAwait(false);
                }
                else
                {
                    using var cancellationSource =
                        CancellationTokenSource.CreateLinkedTokenSource(request.Cancellation);
                    cancellationSource.CancelAfter(timeout);
                    await executor.StartAsync(request, this, cancellationSource.Token).ConfigureAwait(false);
                }

                // jasperfx#1277: a replay executor reports a failed page by pausing or stopping this agent, not by
                // throwing, and nothing on this branch waits on _rebuild. Throw the shard's failure here, as the
                // paged branch below does, or the rebuild is reported as done.
                throwIfTheReplayFailed();
            }
            else
            {
                await _tracker.PublishAsync(stamp(new ShardState(Name, request.Floor) { Action = ShardAction.Started }));
                await _commandBlock.PostAsync(Command.Started(highWaterMark, request.Floor));

                await _rebuild.Task.TimeoutAfterAsync((int)timeout.TotalMilliseconds).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to rebuild projection {Name}", ProjectionShardIdentity);
            throw;
        }
        finally
        {
            // jasperfx#681: drop out of Rebuild BEFORE the teardown, so the Stopped state disposal
            // publishes does not still claim to be rebuilding. A consumer that tracks "is this shard
            // rebuilding" off the last state it saw would otherwise latch on rebuilding forever, which
            // is a worse failure than the one this issue reported. Safe here: everything that reads
            // Mode to decide the rebuild's outcome (ReportCriticalFailureAsync, the RangeCompleted
            // branch of the command loop) has already run against the completed _rebuild task.
            Mode = ShardExecutionMode.Continuous;

            await DisposeAsync().ConfigureAwait(false);
        }
    }

    private void throwIfTheReplayFailed()
    {
        if (_rebuild is { Task.IsFaulted: true } rebuild)
        {
            ExceptionDispatchInfo.Capture(rebuild.Task.Exception!.InnerException ?? rebuild.Task.Exception).Throw();
        }

        // Reporting the failure can itself fail after the status changed but before _rebuild was faulted, and a hard
        // stop in the middle of the replay leaves no failure at all. Either way the replay did not finish.
        if (Status != AgentStatus.Running)
        {
            if (CriticalException != null)
            {
                ExceptionDispatchInfo.Capture(CriticalException).Throw();
            }

            throw new InvalidOperationException(
                $"The rebuild of {ProjectionShardIdentity} ended with the shard {Status.ToString().ToLowerInvariant()}");
        }
    }

    public void MarkSkipped(long sequence)
    {
        Metrics.IncrementSkips();
    }

    public Task RecordDeadLetterEventAsync(DeadLetterEvent @event)
    {
        return _runtime.RecordDeadLetterEventAsync(@event);
    }

    public Task RecordDeadLetterEventAsync(IEvent @event, Exception ex)
    {
        var dlEvent = new DeadLetterEvent(@event, Name, new ApplyEventException(@event, ex));
        return _runtime.RecordDeadLetterEventAsync(dlEvent);
    }

    public DateTimeOffset? PausedTime { get; private set; }

    /// <summary>
    /// jasperfx#565: the classified reason this agent last paused or stopped, or null while it is healthy.
    /// Set in <see cref="ReportCriticalFailureAsync(Exception)"/> and cleared by a start or a replay, so a
    /// supervisor polling it never reads a stale reason against a running agent.
    /// </summary>
    public ShardFailure? Failure { get; private set; }

    public ISubscriptionMetrics Metrics { get; }

    public async ValueTask MarkSuccessAsync(long processedCeiling)
    {
        var now = _timeProvider.GetUtcNow();
        _liveStart?.MarkSuccess(processedCeiling);
        _silentReplay?.MarkSuccess(processedCeiling);
        await _commandBlock.PostAsync(Command.Completed(processedCeiling));
        await _tracker.PublishAsync(stamp(new ShardState(Name, processedCeiling)
        {
            Action = ShardAction.Updated,
            LastAdvanced = now,
            LastHeartbeat = now,

            // jasperfx#1225: the agent's own status, not a hardcoded "Running". A commit that lands after the agent
            // paused or stopped (ReportCriticalFailureAsync(ex, lastProcessed) publishes one right after Paused)
            // must not tell the extended progression writer the shard is running again.
            AgentStatus = Status.ToString()
        }));
    }

    // jasperfx#525: a deferred-rebuild execution buffered a range without committing. Advance the buffered
    // ceiling on the command loop so the loader keeps pumping the next page while committed progression waits
    // for the next flush.
    public async ValueTask MarkRangeBufferedAsync(long ceiling)
    {
        await _commandBlock.PostAsync(Command.RangeBuffered(ceiling));
    }

    public void MarkHighWater(long sequence)
    {
        _commandBlock.Post(Command.HighWaterMarkUpdated(sequence));
    }

    public ShardExecutionMode Mode { get; private set; } = ShardExecutionMode.Continuous;


    public async Task Apply(Command command, CancellationToken _)
    {
        try
        {
            await applyAsync(command).ConfigureAwait(false);
        }
        finally
        {
            // A grant this pass did not load with goes straight back, so the next agent in line isn't kept waiting
            if (command.Type == CommandType.LoadGranted)
            {
                returnUnusedLoadGrant();
            }
        }
    }

    private async Task applyAsync(Command command)
    {
        if (_cancellation.IsCancellationRequested)
        {
            return;
        }

        switch (command.Type)
        {
            case CommandType.HighWater:
                // Ignore the high water mark if it's lower than
                // already encountered. Not sure how that could happen,
                // but still be ready for that.
                if (command.HighWaterMark <= HighWaterMark)
                {
                    return;
                }

                HighWaterMark = command.HighWaterMark;
                break;

            case CommandType.Start:
                // A Start seed below the position this agent is resuming from used to throw here, which
                // funnels into ReportCriticalFailureAsync and PAUSES the shard -- and under a
                // node-distributed daemon nothing ever restarts a paused agent, so one bad seed took a
                // tenant's projection out until the next deployment. The premise no longer holds either:
                // the seed is a SNAPSHOT of the mark taken at start (per tenant since marten#4717, so it
                // can be missing entirely, or holding below a sequence gap this shard was already walked
                // past), not a store-wide invariant. Clamp to the committed position and say so. Nothing
                // is replayed or skipped: loading only ever starts above LastCommitted, so an agent whose
                // mark equals its position simply idles until the real mark is routed to it.
                var startingHighWater = command.HighWaterMark;
                if (command.LastCommitted > startingHighWater)
                {
                    _logger.LogWarning(
                        "Projection/subscription {Identity} was started with a high water seed of {Seed}, below its own committed position of {LastCommitted}. Starting at the committed position and waiting for the next high water reading",
                        ProjectionShardIdentity, startingHighWater, command.LastCommitted);

                    startingHighWater = command.LastCommitted;
                }

                HighWaterMark = startingHighWater;
                LastCommitted = LastEnqueued = command.LastCommitted;
                _bufferedCeiling = LastCommitted; // jasperfx#525

                // The Mode guard matters for jasperfx#480: a bounded rebuild that disabled the
                // optimized replay (ReplayAsync above) posts Start in Rebuild mode with a replay
                // executor available — kicking off the executor here would overshoot the custom
                // ceiling. Unreachable in Rebuild mode before #480 (ReplayAsync would have taken
                // the optimized branch), so this is behavior-preserving for every other path.
                //
                // jasperfx#598/#610: the suppression guard matters for the same reason, and this is the
                // path that now needs it. A freshly deployed gated version starts Continuous at
                // LastCommitted 0, which is exactly this branch's trigger — and a store-implemented
                // replay executor replays to its OWN detected high-water, not to the gate mark, so it
                // would run straight past the prior version's mark and then hand off to continuous
                // execution with nothing left to suppress. Before #598 this could not happen because
                // the warm-up had already pushed committed progression to the mark before Continuous
                // ever started.
                //
                // marten#6538: a shard that was running before the first event arrived, and paused or stopped before
                // it finished a page, is at 0 as well. The replay would swallow the side effects it owes.
                if (Mode != ShardExecutionMode.Rebuild && !_sideEffectsSuppressed && !_disableOptimizedReplay &&
                    LastCommitted == 0 && HighWaterMark > 0 && _execution.TryBuildReplayExecutor(out var executor))
                {
                    _logger.LogInformation("Starting optimized rebuild for projection/subscription {ShardName}",
                        Name.Identity);
                    var replayRequest =
                        new SubscriptionExecutionRequest(0, ShardExecutionMode.CatchUp, ErrorOptions, _runtime);
                    if (Name.TenantId != null)
                    {
                        // marten#4717: a tenant-scoped composite replays only to its own tenant's
                        // high-water (this agent's seeded HighWaterMark), not the store-wide max.
                        replayRequest = replayRequest with { StartingHighWater = HighWaterMark };
                    }

                    // #4721: run the optimized rebuild OFF this command-loop consumer. The replay executor
                    // posts a RangeCompleted command per page via MarkSuccessAsync; if we awaited it inline
                    // here, those posts would pile up in the bounded command channel whose only reader is
                    // THIS handler — once the channel fills (10k) the post blocks, the reader is blocked
                    // awaiting it, and the shard silently wedges at a batch boundary. Running it on a
                    // separate task frees this reader to drain those posts. The _replaying flag suppresses
                    // continuous loading until the rebuild signals completion with Command.ReplayCompleted.
                    _replaying = true;
                    _replayTask = Task.Run(() => runOptimizedRebuildAsync(executor, replayRequest));
                    return;
                }


                break;

            case CommandType.ReplayCompleted:
                // #4721: the off-consumer optimized rebuild finished. The trailing RangeCompleted posts it
                // emitted have already advanced LastCommitted to the replay ceiling (FIFO, single reader),
                // so align LastEnqueued and fall through to resume normal continuous operation — picking up
                // any events that arrived past the replay ceiling while the rebuild was running.
                _replaying = false;
                LastEnqueued = LastCommitted;

                // marten#6270: the replay ran the execution in CatchUp (CompositeReplayExecutor.StartAsync sets it,
                // and a composite copies it onto every member), which keeps RaiseSideEffects quiet. Put the agent's
                // own mode back, or side effects stay off until the shard restarts.
                _execution.Mode = Mode;
                break;

            case CommandType.RangeCompleted:
                LastCommitted = command.LastCommitted;
                if (LastCommitted > _bufferedCeiling)
                {
                    _bufferedCeiling = LastCommitted; // jasperfx#525: keep the buffered marker >= committed
                }

                releaseLoadedThrough(LastCommitted);

                await _tracker.PublishAsync(stamp(new ShardState(Name, LastCommitted)));

                // jasperfx#1325: requests that waited on the first commit go to the rebuilder now, before the idle
                // check below, so one with nothing left in flight is carried by a batch of its own
                releaseHeldIdentityRebuilds();

                // jasperfx#1201: a request that arrived after the last in-flight page had already read the pending
                // set gets a batch of its own once nothing is in flight. One null check when none was ever made.
                if (_identityRebuilder is { HasUnboundRequests: true })
                {
                    await carryIdentityRebuildsIfIdleAsync().ConfigureAwait(false);
                }

                if (LastCommitted == HighWaterMark && Mode == ShardExecutionMode.Rebuild)
                {
                    // We're done, get out of here!
                    _rebuild?.TrySetResult();
                }

                break;

            case CommandType.RangeBuffered:
                // jasperfx#525: a deferred rebuild buffered up to this ceiling without committing. Advance the
                // back-pressure marker (LastCommitted stays put) and fall through to keep pumping the next page.
                if (command.LastCommitted > _bufferedCeiling)
                {
                    _bufferedCeiling = command.LastCommitted;
                }

                releaseLoadedThrough(command.LastCommitted);

                break;

            case CommandType.LoadGranted:
                // The tenant load budget reserved this agent's next page. Fall through and load with it; the
                // finally in Apply hands it back if nothing below loads.
                break;

            case CommandType.WarmupSlotGranted:
                // jasperfx#598/#610: the throttle handed this shard a warm-up slot. Nothing to reconcile —
                // the standing was already published by the waiter; fall through and start loading.
                break;

            case CommandType.IdentityRebuild:
                takeIdentityRebuild((IdentityRebuildTicket)command.Payload!);
                break;

            case CommandType.IdentityRebuildReady:
                await carryIdentityRebuildsIfIdleAsync().ConfigureAwait(false);
                break;
        }

        // jasperfx#598/#610: the warm-up window closes the moment COMMITTED progression reaches the prior
        // version's mark. Committed (not enqueued, not buffered) is the whole point: it is what the next
        // start re-reads, so a crash anywhere inside the window resumes suppressed rather than replaying
        // side effects the prior version already emitted. Checked before the early returns below so the
        // agent flips and keeps loading in the same pass instead of stalling at its clamped ceiling.
        if (_sideEffectsSuppressed && LastCommitted >= Interlocked.Read(ref _sideEffectGateMark))
        {
            await completeSideEffectGateAsync().ConfigureAwait(false);
        }

        // Mind the gap! Measured against the REAL high water even inside the warm-up window, so a
        // suppressed shard still reports how far behind the store it genuinely is.
        Metrics.UpdateGap(HighWaterMark, LastCommitted);

        // #4721: while the off-consumer optimized rebuild is running we keep draining bookkeeping
        // (above) but must NOT kick off continuous loading — otherwise the normal loader would race
        // the rebuild over the same events. Command.ReplayCompleted clears the flag and falls through.
        if (_replaying)
        {
            return;
        }

        // jasperfx#598/#610: while inside the gate's warm-up window, only load once the daemon's warm-up
        // throttle has granted this shard a slot. Refusal is not a stall of the AGENT — it is started,
        // assigned, heartbeating and observable throughout, which is the entire point of moving the
        // warm-up out of the start path — it just isn't one of the N shards replaying right now.
        if (_sideEffectsSuppressed && !tryEnterWarmup())
        {
            return;
        }

        // jasperfx#598/#610: clamped to the gate mark while suppressed, the real high water otherwise.
        var ceiling = loadingCeiling();

        // jasperfx#525: measure in-flight (loaded-but-unprocessed) events against the buffered ceiling, not
        // committed progression. During a deferred rebuild LastCommitted lags until the next flush, so using it
        // here would make in-flight grow without bound and wedge the loader; the buffered ceiling advances as
        // each page is processed, so this stays equal to LastEnqueued - LastCommitted in every non-deferred path.
        var inflight = LastEnqueued - Math.Max(LastCommitted, _bufferedCeiling);

        // Back pressure, slow down
        if (inflight >= Options.MaximumHopperSize)
        {
            return;
        }

        // If all caught up, do nothing!
        // Not sure how either of these numbers could actually be higher than
        // the high water mark
        if (LastCommitted >= ceiling)
        {
            return;
        }

        if (LastEnqueued >= ceiling)
        {
            return;
        }

        // You could maybe get a full size batch, so go get the next
        if (ceiling - LastEnqueued > Options.BatchSize)
        {
            await loadNextWithinBudgetAsync().ConfigureAwait(false);
        }
        else
        {
            // If the execution is busy, let's let events accumulate a little
            // more
            var twoBatchSize = 2 * Options.BatchSize;
            if (inflight < twoBatchSize)
            {
                await loadNextWithinBudgetAsync().ConfigureAwait(false);
            }
        }
    }

    // #4721: drives a continuous-startup optimized rebuild on a task SEPARATE from the command-loop
    // consumer (see the CommandType.Start branch). Because this runs off the consumer, the replay
    // executor's per-page MarkSuccessAsync posts are free to be drained by Apply, so the bounded
    // command channel never deadlocks. On success it posts Command.ReplayCompleted so the agent
    // resumes continuous operation on the command-loop thread; on failure it routes through the normal
    // critical-failure path (which pauses/stops the shard and cancels), leaving _replaying moot.
    private async Task runOptimizedRebuildAsync(IReplayExecutor executor, SubscriptionExecutionRequest replayRequest)
    {
        try
        {
            await executor.StartAsync(replayRequest, this, _cancellation.Token).ConfigureAwait(false);

            // The replay executor swallows member failures and pauses/stops the agent rather than
            // throwing. Only resume continuous operation if the shard is still healthy.
            if (Status == AgentStatus.Running && !_cancellation.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "Finished with optimized rebuild for projection/subscription {ShardName}, proceeding to normal, continuous operation",
                    Name.Identity);

                await _commandBlock.PostAsync(Command.ReplayCompleted()).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (_cancellation.IsCancellationRequested)
        {
            // jasperfx#1339, as jasperfx#1231 did for continuous page loads: the agent was stopped (or already failed)
            // while the replay ran, so what the replay throws now is the stop's doing. Not only an
            // OperationCanceledException: a load the stop interrupts can come back as an EventLoaderException around a
            // cancelled statement or a disposed connection. Reporting it paused an agent that had just been stopped,
            // with a failure no supervisor would restart.
            if (!CancellationExceptions.IsCancellationLike(e))
            {
                _logger.LogInformation(e,
                    "Discarding a failure from the optimized rebuild/replay of {ShardName} because the agent is being stopped, but the exception does not look like a cancellation side effect",
                    Name.Identity);
            }
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Error trying to perform an optimized rebuild/replay of subscription {ShardName}",
                Name.Identity);
            await ReportCriticalFailureAsync(e).ConfigureAwait(false);
        }
    }

    private void startHeartbeatTimer()
    {
        // A second start must not orphan the first timer, which nothing could dispose afterward
        Interlocked.Exchange(ref _heartbeatTimer, null)?.Dispose();

        // jasperfx#1478: the interval comes from DaemonSettings.ShardHeartbeatInterval through the runtime, and
        // the timer from the agent's TimeProvider, so a test can drive the beat with a fake clock
        var interval = _runtime.ShardHeartbeatInterval;

        // DaemonSettings refuses a non-positive interval, but a runtime is an interface anyone can implement, and a
        // zero period would arm a timer that fires once and never beats again
        if (interval <= TimeSpan.Zero) interval = DaemonSettings.DefaultShardHeartbeatInterval;
        HeartbeatInterval = interval;
        _heartbeatTimer = _timeProvider.CreateTimer(_ =>
        {
            if (_cancellation.IsCancellationRequested) return;

            try
            {
                var state = stamp(new ShardState(Name, LastCommitted)
                {
                    Action = ShardAction.Updated,
                    LastHeartbeat = _timeProvider.GetUtcNow(),
                    AgentStatus = Status.ToString()
                });

                _tracker.PublishAsync(state).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error publishing heartbeat for {Name}", ProjectionShardIdentity);
            }

            // marten#6003: durable replay and discard requests, from any process, are run by the node that runs
            // the shard. Only looked for while the shard holds something parked.
            pollParkedRequests();

            // marten#6003: a slice index kept for parking drops rows that fell out of its window
            maintainSliceIndex();
        }, null, interval, interval);
    }

    /// <summary>
    /// jasperfx#1478: the interval the heartbeat was last armed with, from
    /// <see cref="IDaemonRuntime.ShardHeartbeatInterval"/>. Null until the agent first starts.
    /// </summary>
    internal TimeSpan? HeartbeatInterval { get; private set; }

    private async Task loadNextWithinBudgetAsync()
    {
        var governor = _loadGovernor;
        if (governor == null)
        {
            await loadNextAsync().ConfigureAwait(false);
            return;
        }

        var reserved = Options.BatchSize;
        if (Interlocked.Exchange(ref _loadGrantPending, 0) == 0 && !governor.TryReserve(this, reserved, onLoadGranted))
        {
            // In line for the budget. The grant posts Command.LoadGranted and the loop resumes loading from there.
            return;
        }

        var page = await loadNextAsync().ConfigureAwait(false);

        // Keep only what the page actually holds until it commits
        var held = Math.Min(page?.Count ?? 0, reserved);
        if (held > 0)
        {
            lock (_loadedLock)
            {
                _loadedPages.Enqueue((page!.Ceiling, held));
                _loadedEvents += held;
            }
        }

        governor.Release(reserved - held);

        // A stop or dispose that ran while this page was loading found nothing recorded yet. Checked after recording,
        // so either this or the stop's own release gives the page back.
        if (_disposed || _cancellation.IsCancellationRequested)
        {
            releaseLoadBudget();
        }
    }

    // Runs off the command loop, once the governor has taken the reservation for this agent
    private void onLoadGranted()
    {
        Interlocked.Exchange(ref _loadGrantPending, 1);

        // Checked after publishing the grant, so this and releaseLoadBudget cannot both miss it
        if (_disposed || _cancellation.IsCancellationRequested)
        {
            returnUnusedLoadGrant();
            return;
        }

        try
        {
            _commandBlock.Post(Command.LoadGranted());
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Could not deliver a tenant load budget grant to {Name}; releasing it",
                ProjectionShardIdentity);
            returnUnusedLoadGrant();
        }
    }

    private void returnUnusedLoadGrant()
    {
        if (Interlocked.Exchange(ref _loadGrantPending, 0) == 1)
        {
            _loadGovernor?.Release(Options.BatchSize);
        }
    }

    private void releaseLoadedThrough(long ceiling)
    {
        var governor = _loadGovernor;
        if (governor == null) return;

        long released = 0;
        lock (_loadedLock)
        {
            while (_loadedPages.TryPeek(out var page) && page.Ceiling <= ceiling)
            {
                _loadedPages.Dequeue();
                _loadedEvents -= page.Events;
                released += page.Events;
            }
        }

        governor.Release(released);
    }

    // On stop, dispose or failure: leave the line and give back the unused grant and every uncommitted page
    private void releaseLoadBudget()
    {
        var governor = _loadGovernor;
        if (governor == null) return;

        governor.Withdraw(this);
        returnUnusedLoadGrant();

        long held;
        lock (_loadedLock)
        {
            held = _loadedEvents;
            _loadedEvents = 0;
            _loadedPages.Clear();
        }

        governor.Release(held);
    }

    private void bindLoadGovernor()
    {
        // A restarted agent starts over from what it last committed, so nothing it loaded before is still held
        releaseLoadBudget();
        _loadGovernor = _runtime.TenantLoadGovernorFor(Name);
    }

    // ---- marten#6003: parked identities ----

    /// <inheritdoc />
    public int ParkedCount =>
        _execution.TryGetParkingHost(out var host) && host.ParkedCount is { } count ? count : 0;

    private int _pollingParked;

    // jasperfx#1263: the parked set is otherwise loaded by the first batch, and a shard with no new events builds none,
    // which left a durable request waiting on it until the next event. One read per start, nothing when it doesn't park.
    private async Task<bool> loadParkedAsync()
    {
        if (!_execution.TryGetParkingHost(out var host)) return false;

        try
        {
            await host.LoadParkedAsync(Name, this, _cancellation.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e)
        {
            // The first batch loads it instead
            if (!_cancellation.IsCancellationRequested)
            {
                _logger.LogWarning(e, "Could not load the parked identities of {Name} at start",
                    ProjectionShardIdentity);
            }

            return false;
        }
    }

    // Called by the runner after a batch that parked or unparked something committed
    internal void ParkedSetChanged(ShardAction action)
    {
        try
        {
            var state = stamp(new ShardState(Name, LastCommitted)
            {
                Action = action,
                AgentStatus = Status.ToString(),
                LastHeartbeat = _timeProvider.GetUtcNow()
            });

            _ = _tracker.PublishAsync(state);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error publishing the parked identities of {Name}", ProjectionShardIdentity);
        }
    }

    private int _maintainingSliceIndex;

    private void maintainSliceIndex()
    {
        if (_disposed || _cancellation.IsCancellationRequested) return;
        if (Status != AgentStatus.Running || Mode != ShardExecutionMode.Continuous) return;
        if (Interlocked.CompareExchange(ref _maintainingSliceIndex, 1, 0) != 0) return;

        var committed = LastCommitted;
        _ = Task.Run(async () =>
        {
            try
            {
                await _execution.MaintainSliceIndexAsync(committed, _cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error maintaining the slice index of {Name}", ProjectionShardIdentity);
            }
            finally
            {
                Interlocked.Exchange(ref _maintainingSliceIndex, 0);
            }
        });
    }

    private void pollParkedRequests()
    {
        if (_disposed || _cancellation.IsCancellationRequested) return;
        if (Status != AgentStatus.Running || Mode != ShardExecutionMode.Continuous) return;
        if (!_execution.TryGetParkingHost(out var host) || host.ParkedCount is not > 0) return;

        // One poll at a time, and it holds until every request it submitted has finished, so a request still in
        // flight is never submitted twice
        if (Interlocked.CompareExchange(ref _pollingParked, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await runRequestedParkedActionsAsync(host).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error running the requested parked-identity actions of {Name}",
                    ProjectionShardIdentity);
            }
            finally
            {
                Interlocked.Exchange(ref _pollingParked, 0);
            }
        });
    }

    /// <summary>
    /// marten#6003: run the durable replay and discard requests for this shard's parked identities now, rather than
    /// on the next heartbeat. Returns what each one did.
    /// </summary>
    internal async Task<IReadOnlyList<ParkedReplayResult>> RunRequestedParkedActionsAsync()
    {
        if (!_execution.TryGetParkingHost(out var host)) return [];
        return await runRequestedParkedActionsAsync(host).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ParkedReplayResult>> runRequestedParkedActionsAsync(IParkedIdentityHost host)
    {
        var requested = await host.LoadRequestedActionsAsync(_cancellation.Token).ConfigureAwait(false);
        if (requested.Count == 0) return [];

        _logger.LogInformation("Shard {Name} runs {Count} requested parked-identity actions", ProjectionShardIdentity,
            requested.Count);

        return await Task.WhenAll(requested.Select(row =>
                ReplayParkedAsync(row.TenantId, row.Identity, row.RequestedAction ?? ParkedAction.Replay,
                    _cancellation.Token)))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// marten#6003: is this identity parked on this shard?
    /// </summary>
    internal bool IsParked(string tenantId, object identity)
        => _execution.TryGetParkingHost(out var host) && host.TryFindParked(tenantId, identity, out _);

    /// <summary>
    /// marten#6003: every identity this shard holds parked, oldest first.
    /// </summary>
    internal IReadOnlyList<ParkedIdentity> ParkedIdentities()
        => _execution.TryGetParkingHost(out var host) ? host.ParkedSnapshot() : [];

    /// <summary>
    /// marten#6003: replay or discard one parked identity, bound to the next batch this shard builds. A failed replay
    /// is an outcome, not an exception: the identity stays parked with the new error on its row.
    /// </summary>
    internal async Task<ParkedReplayResult> ReplayParkedAsync(string tenantId, object identity, ParkedAction action,
        CancellationToken token)
    {
        if (!_execution.TryGetParkingHost(out var host))
        {
            return new ParkedReplayResult(identity, ParkedReplayOutcome.NotParked, 0);
        }

        if (!host.TryFindParked(tenantId, identity, out var parked))
        {
            // jasperfx#1258: a batch commits its parks, runs the store's after-commit hooks, and only then are they in
            // the parked set. Wait out a park of this identity that is in that window before answering.
            await host.WaitForParkInFlightAsync(tenantId, identity, token).ConfigureAwait(false);

            if (!host.TryFindParked(tenantId, identity, out parked))
            {
                return new ParkedReplayResult(identity, ParkedReplayOutcome.NotParked, 0);
            }
        }

        try
        {
            var result = await RebuildIdentityAsync(new IdentityRebuildRequest(tenantId, parked.Identity)
            {
                SkipFailingEvents = action == ParkedAction.Discard,

                // A multi-stream identity resumes from its stored document over the events after its resume point
                ResumesParkedIdentity = true
            }, token).ConfigureAwait(false);

            var outcome = !result.Unparked
                ? ParkedReplayOutcome.NotParked
                : action == ParkedAction.Discard
                    ? ParkedReplayOutcome.Discarded
                    : ParkedReplayOutcome.Replayed;

            return new ParkedReplayResult(parked.Identity, outcome, result.BoundCeiling);
        }
        catch (IdentityRebuildRefusedException)
        {
            throw;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            return new ParkedReplayResult(parked.Identity, ParkedReplayOutcome.FailedAgain, 0, e);
        }
    }

    // jasperfx#1201: set on the command loop the first time a per-identity rebuild is taken
    private IIdentityRebuilder? _identityRebuilder;

    // jasperfx#1325: requests taken while the shard's first batch was in flight but not yet recorded as committed.
    // Only touched on the command loop; each one's registration refuses it if the agent stops or fails first.
    private List<(IdentityRebuildTicket Ticket, CancellationTokenRegistration Stopped)>? _awaitingFirstCommit;

    /// <summary>
    /// jasperfx#1201: rebuild one identity of this agent's single-stream projection, bound to the next batch the
    /// shard builds. See <see cref="IProjectionDaemon.RebuildIdentityAsync(string, IdentityRebuildRequest, CancellationToken)" />.
    /// </summary>
    public async Task<IdentityRebuildResult> RebuildIdentityAsync(IdentityRebuildRequest request,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(request);

        var ticket = new IdentityRebuildTicket(request.Member ?? Name.Name, request);

        if (!_execution.TryGetIdentityRebuilder(out var rebuilder))
        {
            throw ticket.Refusal(IdentityRebuildRefusal.NotASingleStreamProjection);
        }

        if (rebuilder.Refuse(ticket) is { } refusal) throw refusal;

        // A shard that stops before its command loop takes the ticket would otherwise leave it waiting forever
        await using var stopped = _cancellation.Token.Register(() =>
        {
            if (ticket.TryMarkAbandoned()) ticket.TryFault(ticket.Refusal(IdentityRebuildRefusal.ShardStopped));
        });

        if (_disposed || _cancellation.IsCancellationRequested)
        {
            if (ticket.TryMarkAbandoned()) throw ticket.Refusal(IdentityRebuildRefusal.ShardStopped);
        }
        else
        {
            try
            {
                await _commandBlock.PostAsync(Command.IdentityRebuild(ticket)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is InvalidOperationException or ObjectDisposedException or OperationCanceledException)
            {
                if (ticket.TryMarkAbandoned()) throw ticket.Refusal(IdentityRebuildRefusal.ShardStopped);
            }
        }

        return await ticket.Task.WaitAsync(token).ConfigureAwait(false);
    }

    // On the command loop
    private void takeIdentityRebuild(IdentityRebuildTicket ticket)
    {
        if (!ticket.TryMarkSubmitted()) return;

        routeIdentityRebuild(ticket);
    }

    // On the command loop, for a ticket this loop has already taken
    private void routeIdentityRebuild(IdentityRebuildTicket ticket)
    {
        if (ticket.IsFinished) return;

        IdentityRebuildRefusal? refusal = null;
        if (Mode == ShardExecutionMode.Rebuild || _replaying)
        {
            refusal = IdentityRebuildRefusal.ShardIsRebuilding;
        }
        else if (Status != AgentStatus.Running)
        {
            refusal = IdentityRebuildRefusal.ShardStopped;
        }
        else if (LastCommitted <= 0 && LastEnqueued > LastCommitted)
        {
            // jasperfx#1325: the first batch is in flight. Its progression may already be committed, since this
            // agent records the commit only once the batch's post-commit work returns, so a caller that saw the
            // shard caught up in the database lands here. Hold the request until that commit is recorded.
            holdUntilFirstCommit(ticket);
            return;
        }
        else if (LastCommitted <= 0)
        {
            // Nothing was ever enqueued, so there is no commit to wait for
            refusal = IdentityRebuildRefusal.ShardHasNeverCommitted;
        }
        else if (!_execution.TryGetIdentityRebuilder(out var rebuilder))
        {
            refusal = IdentityRebuildRefusal.NotASingleStreamProjection;
        }
        else if (rebuilder.Refuse(ticket) is { } why)
        {
            ticket.TryFault(why);
            return;
        }
        else
        {
            _identityRebuilder = rebuilder;

            // The committed position right now is where a long stream is pre-folded to, off this loop
            rebuilder.Submit(ticket, LastCommitted,
                async () => await _commandBlock.PostAsync(Command.IdentityRebuildReady()).ConfigureAwait(false));
            return;
        }

        ticket.TryFault(ticket.Refusal(refusal.Value));
    }

    // jasperfx#1325: every path that ends this agent (a stop, a disposal, or the in-flight batch failing, which pauses
    // the shard through ReportCriticalFailureAsync) cancels it, so a held request can't wait forever: it is refused
    // as ShardStopped, just as a request the shard took and never bound is.
    private void holdUntilFirstCommit(IdentityRebuildTicket ticket)
    {
        var stopped = _cancellation.Token.Register(static state =>
        {
            var held = (IdentityRebuildTicket)state!;
            held.TryFault(held.Refusal(IdentityRebuildRefusal.ShardStopped));
        }, ticket);

        (_awaitingFirstCommit ??= new()).Add((ticket, stopped));
    }

    // On the command loop, once a commit is recorded. Each held request goes through the same checks again, so a
    // shard that is no longer running still refuses it.
    private void releaseHeldIdentityRebuilds()
    {
        if (_awaitingFirstCommit is not { Count: > 0 } held || LastCommitted <= 0) return;

        _awaitingFirstCommit = null;
        foreach (var (ticket, stopped) in held)
        {
            stopped.Dispose();
            routeIdentityRebuild(ticket);
        }
    }

    // On the command loop. A request is carried by the next batch the shard builds; when nothing is in flight there
    // is no next batch, so enqueue an empty page (C, C] at the committed position to carry it. Its batch writes the
    // re-fold and records progression C again, which moves nothing.
    private async Task carryIdentityRebuildsIfIdleAsync()
    {
        if (_identityRebuilder is not { HasUnboundRequests: true }) return;
        if (_replaying || Mode == ShardExecutionMode.Rebuild || Status != AgentStatus.Running) return;
        if (LastEnqueued != LastCommitted || LastCommitted <= 0) return;

        var page = new EventPage(LastCommitted);
        page.CalculateCeiling(Math.Max(Options.BatchSize, 1), LastCommitted);
        page.HighWaterMark = HighWaterMark;

        await _execution.EnqueueAsync(page, this).ConfigureAwait(false);
    }

    private async Task<EventPage?> loadNextAsync()
    {
        var request = new EventRequest
        {
            // jasperfx#598/#610: the clamped ceiling, so a page inside the side-effect gate's warm-up
            // window stops exactly at the prior version's mark rather than straddling it
            HighWater = loadingCeiling(),
            BatchSize = Options.BatchSize,
            Floor = LastEnqueued,
            ErrorOptions = ErrorOptions,
            Runtime = _runtime,
            Name = Name,
            Metrics = Metrics,

            // marten#6003: a single-stream aggregation parks the stream of an event the store can't read
            ParksUnreadableEvents = Mode == ShardExecutionMode.Continuous &&
                                    _execution.TryGetParkingHost(out var parking) &&
                                    parking.ParksUnreadableEvents(ErrorOptions)
        };

        try
        {
            var page = await _loader.LoadAsync(request, _cancellation.Token).ConfigureAwait(false);

            // jasperfx#1231: this agent was stopped while the page loaded, and the stop has completed (or is about to
            // complete) the execution. Whoever runs the shard next resumes from committed progression, so the page
            // is dropped here rather than posted into a closed block.
            if (_cancellation.IsCancellationRequested)
            {
                return null;
            }

            // Passing this along helps the individual executions "know" when to switch from
            // continuous mode to "catch up" and vice versa
            page.HighWaterMark = HighWaterMark;

            if (_logger.IsEnabled(LogLevel.Debug) && Mode == ShardExecutionMode.Continuous)
            {
                _logger.LogDebug("Loaded {Number} of Events from {Floor} to {Ceiling} for Subscription {Name}",
                    page.Count, page.Floor, page.Ceiling, ProjectionShardIdentity);
            }

            LastEnqueued = page.Ceiling;

            await _execution.EnqueueAsync(page, this);
            return page;
        }
        catch (Exception e) when (_cancellation.IsCancellationRequested)
        {
            // jasperfx#1231: a load or a post that fails once this agent was told to stop is the stop's doing, not
            // a failure of the shard. Reporting it paused an agent that had just been stopped, and put the
            // exception on the tracker for whoever was listening, such as CatchUpAsync.
            _logger.LogDebug(e, "Discarding a page load for {Name} that ended after the agent was stopped",
                ProjectionShardIdentity);
            return null;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to load events");
            await ReportCriticalFailureAsync(e).ConfigureAwait(false);
            return null;
        }
    }
}