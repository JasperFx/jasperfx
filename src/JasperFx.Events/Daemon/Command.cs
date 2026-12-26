using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

public class Command
{
    internal long HighWaterMark;
    internal long LastCommitted;

    internal CommandType Type;

    // jasperfx#1201: the IdentityRebuildTicket an IdentityRebuild command carries
    internal object? Payload;

    internal static Command Completed(long ceiling)
    {
        return new Command { LastCommitted = ceiling, Type = CommandType.RangeCompleted };
    }

    // #4721: signals that the off-consumer optimized rebuild has finished so the agent can
    // resume continuous operation. Carries no sequence — the trailing RangeCompleted commands
    // the rebuild already posted have advanced LastCommitted to the replay ceiling by the time
    // this is processed (single-reader FIFO channel).
    internal static Command ReplayCompleted()
    {
        return new Command { Type = CommandType.ReplayCompleted };
    }

    public static Command HighWaterMarkUpdated(long sequence)
    {
        return new Command { HighWaterMark = sequence, Type = CommandType.HighWater };
    }

    // jasperfx#525: a deferred-rebuild range was buffered up to `ceiling` without committing. Carries the
    // ceiling in LastCommitted purely to advance the buffered-ceiling back-pressure marker.
    internal static Command RangeBuffered(long ceiling)
    {
        return new Command { LastCommitted = ceiling, Type = CommandType.RangeBuffered };
    }

    // jasperfx#598/#610: the daemon's warm-up throttle granted this agent a slot, so the side-effect
    // gate's suppressed catch-up may start loading. Carries no sequence.
    internal static Command WarmupSlotGranted()
    {
        return new Command { Type = CommandType.WarmupSlotGranted };
    }

    // marten#6420: how far the version with the side effects has got
    internal static Command OwnerAdvanced(long position)
    {
        return new Command { HighWaterMark = position, Type = CommandType.OwnerAdvanced };
    }

    // The store's tenant load budget reserved this agent's next page. Carries no sequence.
    internal static Command LoadGranted()
    {
        return new Command { Type = CommandType.LoadGranted };
    }

    internal static Command IdentityRebuild(IdentityRebuildTicket ticket)
    {
        return new Command { Type = CommandType.IdentityRebuild, Payload = ticket };
    }

    internal static Command IdentityRebuildReady()
    {
        return new Command { Type = CommandType.IdentityRebuildReady };
    }

    public static Command Started(long highWater, long lastCommitted)
    {
        return new Command { HighWaterMark = highWater, LastCommitted = lastCommitted };
    }
}
