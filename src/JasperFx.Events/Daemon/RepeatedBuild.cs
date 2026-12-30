using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

/// <summary>
/// Where failing events are skipped, a page is built again when several documents failed at once and none of it was an
/// event's fault: a connection pool that ran dry, for example. This counts how often, so that a failure that stays ends
/// in a paused shard.
/// </summary>
internal sealed class RepeatedBuild
{
    public const int Limit = 5;

    private static readonly TimeSpan FirstDelay = TimeSpan.FromMilliseconds(50);
    private int _repeats;

    public bool CanRepeat(Exception exception) => _repeats < Limit && NoEventIsAtFault(exception);

    /// <summary>
    /// Several failures, none of them of an event and none a permanent database error (jasperfx#1029).
    /// </summary>
    public static bool NoEventIsAtFault(Exception exception)
        => exception is AggregateException { InnerExceptions.Count: > 0 } aggregate &&
           !aggregate.InnerExceptions.Any(x =>
               x is ApplyEventException || ProjectionExceptions.IsSystemicDatabaseFailure(x));

    /// <summary>
    /// 50, 100, 200, 400 and 800 milliseconds. Returns early, without throwing, when the shard is stopped.
    /// </summary>
    public async Task WaitAsync(CancellationToken token)
        => await Task.Delay(FirstDelay * (1 << _repeats++), token)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
}
