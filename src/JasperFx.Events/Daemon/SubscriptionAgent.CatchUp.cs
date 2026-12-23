using JasperFx.Events.Projections;

namespace JasperFx.Events.Daemon;

public partial class SubscriptionAgent
{
    /// <summary>
    /// Optimized "catch up" execution of a projection or subscription meant
    /// for test automation
    /// </summary>
    /// <param name="highWaterMark"></param>
    /// <param name="state"></param>
    /// <param name="cancellation"></param>
    public async Task CatchUpAsync(long highWaterMark, ShardState state, CancellationToken cancellation)
    {
        // marten#6420: never past the version that performs the side effects
        if (SideEffects is { Silent: true } silent) highWaterMark = Math.Min(highWaterMark, silent.OwnerPosition);

        if (state.Sequence >= highWaterMark) return;

        var progression = state.Sequence;
        while (!cancellation.IsCancellationRequested && progression < highWaterMark)
        {
            // marten#6420: up to where the side effects were handed over, this version repeats what the other one did
            var done = SideEffects is { Silent: false } mine ? mine.After : 0;
            _sideEffectsSuppressed = progression < done;

            var request = new EventRequest
            {
                HighWater = _sideEffectsSuppressed ? Math.Min(highWaterMark, done) : highWaterMark,
                BatchSize = Options.BatchSize,
                Floor = progression,
                ErrorOptions = ErrorOptions,
                Runtime = _runtime,
                Name = Name,
                Metrics = Metrics
            };

            var events = await _loader.LoadAsync(request, cancellation);
            await _execution.ProcessImmediatelyAsync(this, events, cancellation);

            progression = events.Ceiling;
        }

        if (cancellation.IsCancellationRequested && progression < highWaterMark)
        {
            throw new CatchUpException(progression, highWaterMark);
        }
    }
}

public class CatchUpException : Exception
{
    public CatchUpException(long progression, long highWaterMark) : base($"CatchUp timed out. Progression is {progression}, High Water Mark was {highWaterMark}")
    {
    }
}