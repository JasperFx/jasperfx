using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace JasperFx.Events.Daemon;

/// <summary>
///     Paces the building of new projection versions on this node (marten#6420). One per event store, because a database
///     server is shared by the daemons of all its databases, and by the other nodes through
///     <see cref="IProjectionBuildSlotStorage" />.
/// </summary>
internal sealed class ProjectionBuildGovernor
{
    // A node that is gone keeps its slots this long. It repeats its claims well within it
    internal static readonly TimeSpan Lease = 30.Seconds();

    private readonly ConcurrentDictionary<ISubscriptionAgent, bool> _building = new();
    private readonly ConcurrentDictionary<string, ServerSlots> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger;
    private readonly DaemonSettings _settings;
    private readonly Func<IProjectionBuildSlotStorage?> _storage;
    private readonly TimeProvider _time;

    public ProjectionBuildGovernor(DaemonSettings settings, Func<IProjectionBuildSlotStorage?> storage, TimeProvider time,
        ILogger logger, Meter? meter = null, string metricsPrefix = "")
    {
        _settings = settings;
        _storage = storage;
        _time = time;
        _logger = logger;

        // In braces, as OpenTelemetry writes a count. Otherwise one exporter to Prometheus adds the unit to the name and
        // the other doesn't, and what scales on the metric has to know which it is
        meter?.CreateObservableGauge($"{metricsPrefix}.projection.build.events_behind", () => measure(sumOfGaps), "{event}",
            "Events that the new versions of projections on this node still have to process");
        meter?.CreateObservableGauge($"{metricsPrefix}.projection.build.shards", () => measure(x => x.LongCount()), "{shard}",
            "Shards on this node that build a new version of a projection and are behind");
    }

    /// <summary>How soon a node asks again when it waits for slots, and when it only has to keep its claim</summary>
    internal TimeSpan WaitingInterval { get; init; } = 2.Seconds();

    internal TimeSpan RenewalInterval { get; init; } = 10.Seconds();

    /// <summary>The slots of one database, for the lifetime of its daemon</summary>
    public DatabaseSlots ForDatabase(IEventDatabase database) => ForDatabase(() => database.DatabaseUri);

    internal DatabaseSlots ForDatabase(Func<Uri> databaseUri) =>
        new(() => _servers.GetOrAdd(databaseUri().Authority, name => new ServerSlots(name, this)));

    /// <summary>
    ///     Counts <paramref name="agent" /> in the metrics for as long as it runs
    /// </summary>
    public void Track(ISubscriptionAgent agent) => _building.TryAdd(agent, true);

    // By projection and version only. A series per tenant or database would be too many for what scales on it
    private IEnumerable<Measurement<long>> measure(Func<IEnumerable<long>, long> value)
    {
        foreach (var (agent, _) in _building)
        {
            if (agent.Status == AgentStatus.Stopped) _building.TryRemove(agent, out _);
        }

        return _building.Keys
            .GroupBy(x => (x.Name.Name, x.Name.Version))
            .Select(x => new Measurement<long>(value(x.Select(gapOf).Where(gap => gap > 0)),
                new KeyValuePair<string, object?>("projection", x.Key.Name),
                new KeyValuePair<string, object?>("version", x.Key.Version)));
    }

    private static long sumOfGaps(IEnumerable<long> gaps) => gaps.Sum();

    private static long gapOf(ISubscriptionAgent agent) =>
        agent is SubscriptionAgent subscription ? subscription.HighWaterMark - subscription.LastCommitted : 0;

    /// <summary>
    ///     The slots of one database: its own limit first, and then that of the server it is on.
    /// </summary>
    internal sealed class DatabaseSlots
    {
        // Not looked up before a shard builds, which most daemons never have
        private readonly Lazy<ServerSlots> _server;
        private int? _configured;

        public DatabaseSlots(Func<ServerSlots> server)
        {
            _server = new Lazy<ServerSlots>(() =>
            {
                var slots = server();
                slots.Add(this);
                return slots;
            });
        }

        public AdjustableThrottle Throttle { get; } = new(null);

        /// <summary>The limit of the daemon, which one that was set for the whole store replaces</summary>
        public int? Configured
        {
            get => _configured;
            set
            {
                _configured = value;
                Apply();
            }
        }

        public void Apply()
        {
            var limit = (_server.IsValueCreated ? _server.Value.Limits?.PerDatabase : null) ?? _configured;
            Throttle.Limit = limit > 0 ? limit : null;
        }

        /// <param name="besidePriorVersion">
        ///     Whether the shard belongs to a version that keeps its prior version. Other shards only take part in the limit
        ///     of the server when the application sets one, so that nothing is stored for them otherwise.
        /// </param>
        public IProjectionBuildGate GateFor(bool besidePriorVersion) =>
            new Gate(Throttle, _server.Value.AppliesTo(besidePriorVersion) ? _server.Value : null);

        public void Remove()
        {
            if (_server.IsValueCreated) _server.Value.Remove(this);
        }
    }

    private sealed class Gate(AdjustableThrottle database, ServerSlots? server) : IProjectionBuildGate
    {
        public bool TryEnter()
        {
            if (!database.TryEnter()) return false;
            if (server == null || server.TryEnter()) return true;

            database.Release();
            return false;
        }

        public async Task WaitAsync(CancellationToken token)
        {
            await database.WaitAsync(token).ConfigureAwait(false);
            if (server == null) return;

            try
            {
                await server.WaitAsync(token).ConfigureAwait(false);
            }
            catch
            {
                database.Release();
                throw;
            }
        }

        public void Release()
        {
            server?.Release();
            database.Release();
        }

        public bool ReleaseWhenOverLimit()
        {
            if (database.ReleaseWhenOverLimit())
            {
                server?.Release();
                return true;
            }

            if (server == null || !server.ReleaseWhenOverLimit()) return false;

            database.Release();
            return true;
        }
    }

    /// <summary>
    ///     The slots this node has on one database server. While anything here builds or waits to, one loop keeps the claim
    ///     of the node up to date.
    /// </summary>
    internal sealed class ServerSlots
    {
        private readonly ConcurrentDictionary<DatabaseSlots, bool> _databases = new();
        private readonly ProjectionBuildGovernor _governor;
        private readonly object _lock = new();
        private readonly string _name;
        private readonly Guid _owner = Guid.NewGuid();
        private readonly IProjectionBuildSlotStorage? _storage;
        private readonly AdjustableThrottle _throttle;
        private bool _claiming;
        private TaskCompletionSource _changed = newSignal();

        public ServerSlots(string name, ProjectionBuildGovernor governor)
        {
            _name = name;
            _governor = governor;
            _storage = governor._storage();

            // Nobody is admitted before the first claim is answered. Without storage the limit is for this node alone
            _throttle = new AdjustableThrottle(_storage == null ? configured : 0);
        }

        public ProjectionBuildLimits? Limits { get; private set; }

        private int? configured => _governor._settings.MaxConcurrentBuildsPerDatabaseServer is > 0 and var limit ? limit : null;

        public bool AppliesTo(bool besidePriorVersion) =>
            configured != null || (besidePriorVersion && _storage != null);

        public void Add(DatabaseSlots database) => _databases.TryAdd(database, true);

        public void Remove(DatabaseSlots database) => _databases.TryRemove(database, out _);

        public bool TryEnter()
        {
            if (!_throttle.TryEnter()) return false;
            changed();
            return true;
        }

        public Task WaitAsync(CancellationToken token)
        {
            var waiting = _throttle.WaitAsync(token);
            changed();
            return waiting;
        }

        public void Release()
        {
            _throttle.Release();
            changed();
        }

        public bool ReleaseWhenOverLimit()
        {
            if (!_throttle.ReleaseWhenOverLimit()) return false;
            changed();
            return true;
        }

        private static TaskCompletionSource newSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private void changed()
        {
            if (_storage == null) return;

            lock (_lock)
            {
                // Without a limit there is nothing to hurry for
                if (_claiming)
                {
                    if (_throttle.Limit != null) _changed.TrySetResult();
                    return;
                }

                if (_throttle.InUse + _throttle.Waiting == 0) return;

                _claiming = true;
            }

            _ = Task.Run(claimAsync);
        }

        private async Task claimAsync()
        {
            var granted = 0;
            var failures = 0;
            while (true)
            {
                Task signal;
                lock (_lock)
                {
                    if (_changed.Task.IsCompleted) _changed = newSignal();
                    signal = _changed.Task;
                }

                var running = _throttle.InUse;
                var wanted = running + _throttle.Waiting;
                TimeSpan wait;
                try
                {
                    var grant = await _storage!.ClaimAsync(new ProjectionBuildClaim(_name, _owner, running, wanted, granted),
                        configured, Lease, CancellationToken.None).ConfigureAwait(false);

                    granted = grant.Slots ?? 0;
                    failures = 0;
                    apply(grant, wanted);
                    wait = grant.Slots < wanted ? _governor.WaitingInterval : _governor.RenewalInterval;
                }
                catch (Exception e)
                {
                    // What runs keeps running. What waits goes on waiting: a build is never urgent enough to take a
                    // database server beyond its limit. Nobody misses a claim for nothing: that is how a node that stops
                    // gives its slots back, and its lease does so too
                    if (wanted > 0 && failures++ % 30 == 0)
                    {
                        _governor._logger.LogWarning(e,
                            "Can't ask for room to build new projection versions on database server {Server}. {Waiting} shard(s) wait for it, and this is tried again",
                            _name, _throttle.Waiting);
                    }

                    wait = _governor.WaitingInterval;
                }

                lock (_lock)
                {
                    // The claim for zero slots gave everything back, or its lease does when it could not be stored
                    if (wanted == 0 && _throttle.InUse + _throttle.Waiting == 0)
                    {
                        _throttle.Limit = 0;
                        _claiming = false;
                        return;
                    }
                }

                await Task.WhenAny(signal, Task.Delay(wait, _governor._time)).ConfigureAwait(false);
            }
        }

        private void apply(ProjectionBuildGrant grant, int wanted)
        {
            var limits = Limits;
            Limits = grant.Limits;
            if (limits != grant.Limits)
            {
                foreach (var database in _databases.Keys) database.Apply();
            }

            // After a claim for nothing the next shard has to ask again
            _throttle.Limit = wanted == 0 ? 0 : grant.Slots;
        }
    }
}
