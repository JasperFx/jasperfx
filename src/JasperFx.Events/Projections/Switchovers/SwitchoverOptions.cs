namespace JasperFx.Events.Projections.Switchovers;

/// <summary>
///     How a projection switches over to a new copy of its tables (jasperfx#1572).
/// </summary>
public sealed class SwitchoverOptions
{
    public const long DefaultMaxGap = 1000;
    public static readonly TimeSpan DefaultCatchUpTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultSwitchTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultCompareDocumentsAge = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultCompareDocumentsTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Who starts the switch. <see cref="ProjectionSwitchMode.Held" /> by default: the copy waits for a person, and
    ///     every event is processed twice until then.
    /// </summary>
    public ProjectionSwitchMode SwitchMode { get; set; } = ProjectionSwitchMode.Held;

    /// <summary>
    ///     Who starts the switchover, for the status and for tools that show who did what. The machine and process
    ///     when null.
    /// </summary>
    public string? Caller { get; set; }

    /// <summary>
    ///     Only with <see cref="ProjectionSwitchMode.WhenReady" />: the nodes begin a switch by themselves only before this
    ///     time, by the database's clock, and after it the switch waits for a person. Null for no limit. A time that has
    ///     passed when the switchover starts is refused.
    /// </summary>
    public DateTimeOffset? WhenReadyUntil { get; set; }

    /// <summary>
    ///     The most events a shard of the copy may be behind its live shard when a switch begins. Counts events, not
    ///     time. Default 1,000.
    /// </summary>
    public long MaxGap { get; set; } = DefaultMaxGap;

    /// <summary>
    ///     How long the live shards may be held, from the request on, until every shard of the copy has caught up. After
    ///     that the switch is given up and the live shards go on. Default 30 seconds.
    /// </summary>
    public TimeSpan CatchUpTimeout { get; set; } = DefaultCatchUpTimeout;

    /// <summary>
    ///     How long the store's own part of the switch may take after that, with everything it waits for. Default 60
    ///     seconds: a store waits for older snapshots for at most half of it, and for locks until three quarters of it
    ///     are gone. A switch that finds neither doesn't wait.
    /// </summary>
    public TimeSpan SwitchTimeout { get; set; } = DefaultSwitchTimeout;

    /// <summary>
    ///     The store compares the ids of the copy's documents with the live ones once when the copy becomes ready, and
    ///     again before a switch when the last comparison is older than this. Default 1 hour.
    /// </summary>
    public TimeSpan CompareDocumentsAge { get; set; } = DefaultCompareDocumentsAge;

    /// <summary>
    ///     How long one comparison may take. One that isn't done in time is a notice and stops nothing. Default 10 minutes.
    /// </summary>
    public TimeSpan CompareDocumentsTimeout { get; set; } = DefaultCompareDocumentsTimeout;

    // A store may hand out its own instance as the default
    internal SwitchoverOptions With(ProjectionSwitchMode mode, string? caller = null, DateTimeOffset? whenReadyUntil = null)
    {
        var options = (SwitchoverOptions)MemberwiseClone();
        options.SwitchMode = mode;
        if (caller != null) options.Caller = caller;
        if (whenReadyUntil != null) options.WhenReadyUntil = whenReadyUntil;
        return options;
    }

    internal void AssertValid()
    {
        if (CompareDocumentsTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(CompareDocumentsTimeout), CompareDocumentsTimeout,
                "The time has to be positive.");
        }

        if (WhenReadyUntil != null && SwitchMode != ProjectionSwitchMode.WhenReady)
        {
            throw new ArgumentException($"Only {nameof(ProjectionSwitchMode.WhenReady)} can have a time limit.",
                nameof(WhenReadyUntil));
        }

        if (MaxGap < 0) throw new ArgumentOutOfRangeException(nameof(MaxGap), MaxGap, "The gap can't be negative.");
        if (CatchUpTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(CatchUpTimeout), CatchUpTimeout, "The time has to be positive.");
        }

        if (SwitchTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(SwitchTimeout), SwitchTimeout, "The time has to be positive.");
        }
    }
}

/// <summary>
///     How often a daemon looks for switchovers (jasperfx#1572). Only on a store with
///     <see cref="IEventStore.SupportsProjectionSwitchovers" />.
/// </summary>
public sealed class SwitchoverPolling
{
    /// <summary>While the database has no switchover under way. Default 30 seconds.</summary>
    public TimeSpan Idle { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>While it has one. Default 2 seconds.</summary>
    public TimeSpan Active { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>On a node that holds live shards for a switch. Default 250 milliseconds.</summary>
    public TimeSpan Switching { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    ///     A node writes that it still runs a shard of the copy at least this often. A report that is three times as old
    ///     doesn't count any more. Default 5 seconds.
    /// </summary>
    public TimeSpan Report { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a failed agent of a copy waits for its first retry. Doubles with every failure.</summary>
    public TimeSpan FirstRetry { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between two tries. Default 5 minutes.</summary>
    public TimeSpan LongestRetry { get; set; } = TimeSpan.FromMinutes(5);

    internal TimeSpan ReportLifetime => Report * 3;
}
