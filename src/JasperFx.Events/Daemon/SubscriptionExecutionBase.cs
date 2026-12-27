using System.Diagnostics.CodeAnalysis;
using JasperFx.Blocks;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JasperFx.Events.Daemon;

/// <summary>
///     Implement on IEventStorage!
/// </summary>
/// <typeparam name="T"></typeparam>
public interface ISubscriptionRunner<T>
{
    Task ExecuteAsync(T subscription, IEventDatabase database, EventRange range, ShardExecutionMode mode,
        CancellationToken token);
}

public class SubscriptionExecution<T> : SubscriptionExecutionBase
{
    private readonly ISubscriptionRunner<T>? _runner;
    private readonly T _subscription;

    public SubscriptionExecution(object storage, T subscription, IEventDatabase database, ShardName name,
        ILogger logger) : base(database, name, logger)
    {
        _runner = storage as ISubscriptionRunner<T>;
        if (_runner == null)
        {
            throw new ArgumentOutOfRangeException(nameof(storage),
                $"Must implement {typeof(ISubscriptionRunner<T>).FullNameInCode()}");
        }

        _subscription = subscription;
    }

    protected override Task executeRangeAsync(IEventDatabase database, EventRange range, ShardExecutionMode mode,
        CancellationToken cancellationToken)
    {
        // Deliberately the mode the base passed in, not this.Mode: jasperfx#598/#610 hands down Rebuild
        // for a range inside the blue/green side-effect gate's warm-up window even though the execution
        // itself is running Continuous, so a subscription sees the same "this is replayed history, do
        // not act on it" signal the pre-#598 warm-up replay gave it.
        return _runner!.ExecuteAsync(_subscription, database, range, mode, cancellationToken);
    }
}

public abstract class SubscriptionExecutionBase : ISubscriptionExecution, IHasLogger
{
    private readonly CancellationTokenSource _cancellation = new();
    private readonly IEventDatabase _database;
    private readonly Block<EventRange> _executionBlock;
    private readonly ILogger _logger;
    private volatile bool _draining;


    public SubscriptionExecutionBase(IEventDatabase database, ShardName name, ILogger logger)
    {
        _database = database;
        _logger = logger;

        _executionBlock = new Block<EventRange>(executeRange);
        _executionBlock.OnError = onBlockFailure;

        // TODO -- revisit this.
        ShardIdentity = $"{name.Identity}@{database.Identifier}";
        ShardName = name;
    }

    // Last-resort sink for exceptions that escape executeRange (which has its own error handling)
    // or that fault the block itself. Without this, such failures fell into Block<T>'s invisible
    // default error handler and the subscription died with zero log output (jasperfx#506)
    private void onBlockFailure(EventRange? range, Exception ex)
    {
        _logger.LogError(ex, "Exception escaped the subscription execution block for {Name}", ShardIdentity);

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
                        "Failure while reporting a critical failure for {Name}", ShardIdentity);
                }
            });
        }
    }

    public ILogger? Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// Override this to attach a different ILogger<T> than the
    /// concrete type of this projection
    /// </summary>
    /// <param name="loggerFactory"></param>
    public virtual void AttachLogger(ILoggerFactory loggerFactory)
    {
        Logger = loggerFactory.CreateLogger(GetType());
    }

    public ShardName ShardName { get; }

    public string ShardIdentity { get; }

    public ValueTask DisposeAsync()
    {
        _executionBlock.Complete();
        return new ValueTask();
    }

    public ValueTask EnqueueAsync(EventPage page, ISubscriptionAgent subscriptionAgent)
    {
        if (_cancellation.IsCancellationRequested)
        {
            return new ValueTask();
        }

        var range = new EventRange(subscriptionAgent, page.Floor, page.Ceiling)
        {
            Events = page
        };

        return _executionBlock.PostAsync(range);
    }

    public Task ProcessImmediatelyAsync(SubscriptionAgent subscriptionAgent, EventPage page, CancellationToken cancellation)
    {
        var range = new EventRange(subscriptionAgent, page.Floor, page.Ceiling)
        {
            Events = page
        };

        return executeRange(range, cancellation);
    }

    public Task ProcessRangeAsync(EventRange range)
    {
        return executeRange(range, CancellationToken.None);
    }

    bool ISubscriptionExecution.TryGetAggregateCache<TId, TDoc>([NotNullWhen(true)] out IAggregateCaching<TId, TDoc>? caching)
    {
        caching = null;
        return false;
    }

    public async Task StopAndDrainAsync(CancellationToken token)
    {
        // Queued ranges are left to whoever runs the shard next, from the progression the in-flight range marks
        _draining = true;

        try
        {
            await _executionBlock.WaitForCompletionAsync().WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
        }
    }

    public async Task HardStopAsync()
    {
        _executionBlock.Complete();
        await _cancellation.CancelAsync().ConfigureAwait(false);
    }

    public ShardExecutionMode Mode { get; set; } = ShardExecutionMode.Continuous;

    public bool TryBuildReplayExecutor([NotNullWhen(true)] out IReplayExecutor? executor)
    {
        executor = default;
        return false;
    }

    private async Task executeRange(EventRange range, CancellationToken _)
    {
        if (_draining || _cancellation.IsCancellationRequested)
        {
            return;
        }

        using var activity = range.Agent.Metrics.TrackExecution(range);

        try
        {
            // jasperfx#598/#610: a range inside the side-effect gate's warm-up window covers events the
            // PRIOR version of this subscription already processed, so it is handed down as Rebuild even
            // though this execution is running Continuous. The execution's own bookkeeping below (logging,
            // metrics, completion) keeps using the real Mode.
            var mode = range.Agent.SideEffectsSuppressed ? ShardExecutionMode.Rebuild : Mode;

            await executeRangeAsync(_database, range, mode, _cancellation.Token);

            // A timed-out drain or a hard stop already reported the shard stopped; a late range must not undo that
            if (_cancellation.IsCancellationRequested)
            {
                return;
            }

            await range.Agent.MarkSuccessAsync(range.SequenceCeiling);

            if (Mode == ShardExecutionMode.Continuous)
            {
                _logger.LogInformation("Subscription '{ShardIdentity}': Executed for {Range}",
                    ShardIdentity, range);
            }

            range.Agent.Metrics.UpdateProcessed(range.Size);
        }
        // jasperfx#1549: a cancellation is only this execution stopping when its OWN token was cancelled. An
        // OperationCanceledException from anything else -- HttpClient reports its timeout as a TaskCanceledException --
        // is a failure like any other and falls through to ReportCriticalFailureAsync below, so the shard pauses
        // (transient, through the TimeoutException inside it) instead of sitting "healthy" with the page dropped.
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
        {
        }
        catch (Exception e) when (_cancellation.IsCancellationRequested)
        {
            // Subscription is being torn down. A genuine cancellation side effect isn't a failure,
            // but anything else is at least logged before the teardown discards it (jasperfx#507)
            if (!CancellationExceptions.IsCancellationLike(e))
            {
                _logger.LogInformation(e,
                    "Discarding a failure while processing subscription {Name} because the subscription is being stopped, but the exception does not look like a cancellation side effect",
                    ShardIdentity);
            }
        }
        catch (Exception e)
        {
            activity?.AddException(e);
            _logger.LogError(e, "Error trying to process subscription {Name}", ShardIdentity);
            await range.Agent.ReportCriticalFailureAsync(e).ConfigureAwait(false);
        }
        finally
        {
            activity?.Stop();
        }
    }

    protected abstract Task executeRangeAsync(IEventDatabase database, EventRange range, ShardExecutionMode mode,
        CancellationToken cancellationToken);
}