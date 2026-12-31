using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Projections.Composite;

// jasperfx#1573: a wrong declaration only shows when the code runs, and during the rebuild that is after the old
// documents are gone. So the newest page of events goes through all stages first, with nothing written. It is a sample: a
// read that this page doesn't come to is still only stopped during the rebuild.
public partial class CompositeProjection<TOperations, TQuerySession>
{
    /// <summary>Why the rebuild would be stopped, or null when the sample found nothing.</summary>
    internal async Task<string?> DryRunByIdentityAsync(IEventStore<TOperations, TQuerySession> store,
        IEventDatabase database, ILogger logger, ISubscriptionAgent agent, IDaemonRuntime runtime, long ceiling,
        CancellationToken token)
    {
        IReadOnlyList<IEvent> page;
        try
        {
            page = await store.BuildEventLoader(database, logger, this, Options, agent.Name).LoadAsync(new EventRequest
            {
                Floor = Math.Max(0, ceiling - Options.BatchSize),
                HighWater = ceiling,
                BatchSize = Options.BatchSize,
                Name = agent.Name,

                // An event that can't be read ends the sample. The rebuild itself has the real options.
                ErrorOptions = new ErrorHandlingOptions(),
                Runtime = runtime,
                Metrics = agent.Metrics
            }, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            logger.LogDebug(e, "The newest events of {Shard} can't be read for a dry run, which the rebuild ignores",
                agent.Name.Identity);
            return null;
        }

        if (page.Count == 0) return null;

        // Like a running composite: what a stage made comes before the events
        IReadOnlyList<IEvent> events = page;
        var stages = BuildMemberRebuilds(store, database, logger, agent.Name)
            .GroupBy(x => x.Context.Stage)
            .OrderBy(x => x.Key);
        foreach (var stage in stages)
        {
            var outputs = new List<IEvent>();
            foreach (var (member, context) in stage)
            {
                try
                {
                    outputs.AddRange(await member.DryRunAsync(events, ceiling, agent, context, token)
                        .ConfigureAwait(false));
                }
                catch (UnfinishedDocumentException e)
                {
                    return e.Message;
                }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    logger.LogDebug(e, "The dry run of {Shard} failed, which the rebuild ignores",
                        context.Shard.Identity);
                }
            }

            events = outputs.Concat(events).ToList();
        }

        logger.LogInformation(
            "A dry run of composite {Shard} over the newest {Count} events found no read that its members don't declare",
            agent.Name.Identity, page.Count);
        return null;
    }
}
