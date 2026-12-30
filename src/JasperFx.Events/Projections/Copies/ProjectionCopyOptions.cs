namespace JasperFx.Events.Projections.Copies;

/// <summary>
///     How a copy of a projection's tables is built and switched to (jasperfx#1572).
/// </summary>
public sealed class ProjectionCopyOptions
{
    public const long DefaultMaxGap = 1000;
    public static readonly TimeSpan DefaultCatchUpTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultSwitchTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan DefaultCompareDocumentsAge = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultCompareDocumentsTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    ///     Who starts the switch. <see cref="ProjectionSwitchMode.Held" /> by default: the copy waits for a person, and
    ///     every event is processed twice until then.
    /// </summary>
    public ProjectionSwitchMode SwitchMode { get; set; } = ProjectionSwitchMode.Held;

    /// <summary>
    ///     The most events a shard of the copy may be behind its live shard when a switch begins. Default 1,000.
    /// </summary>
    public long MaxGap { get; set; } = DefaultMaxGap;

    /// <summary>
    ///     How long the live shards may be held, from the request on, until every shard of the copy has caught up. After
    ///     that the switch is given up and the live shards go on. Default 30 seconds.
    /// </summary>
    public TimeSpan CatchUpTimeout { get; set; } = DefaultCatchUpTimeout;

    /// <summary>
    ///     How long the store's own part of the switch may take after that, with everything it waits for. Default 45
    ///     seconds.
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

    internal void AssertValid()
    {
        if (CompareDocumentsTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(CompareDocumentsTimeout), CompareDocumentsTimeout,
                "The time has to be positive.");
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
///     How often a daemon looks for copies (jasperfx#1572). Only on a store with
///     <see cref="IEventStore.SupportsProjectionCopies" />.
/// </summary>
public sealed class ProjectionCopyPolling
{
    /// <summary>While the database has no copy that is being built, switched or removed. Default 30 seconds.</summary>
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
