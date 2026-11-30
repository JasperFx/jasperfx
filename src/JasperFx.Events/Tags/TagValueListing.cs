namespace JasperFx.Events.Tags;

/// <summary>
/// What <see cref="IEventDatabase.FetchTagValuesAsync" /> lists: one tag type's values, one page at a time, ordered
/// by value (jasperfx#1317). <c>new TagValueQuery("StudentId")</c> lists the first page of every value.
/// </summary>
/// <param name="TagName">
/// The tag type, by name: its CLR simple name (<c>"StudentId"</c>) or its registered table suffix
/// (<c>"student"</c>), case-insensitively, resolved by <see cref="TagTypeRegistrationExtensions.RequireByTagName" />
/// as <see cref="EventQuery.TagValues" /> resolves it. A name that matches no registered tag type is an
/// <see cref="ArgumentException" />, never an empty page.
/// </param>
public sealed record TagValueQuery(string TagName)
{
    /// <summary>The page size <see cref="PageSize" /> starts at.</summary>
    public const int DefaultPageSize = 100;

    /// <summary>
    /// Null lists the values of every tenant's events in the database, counted together. A tenant lists only the
    /// values that tenant's events carry, counted over that tenant's events, where events carry a tenant (conjoined
    /// tenancy or per-tenant partitioning). The same rule as <see cref="IEventDatabase.CountEventsInRangesAsync" />.
    /// </summary>
    public string? TenantId { get; init; }

    /// <summary>
    /// The keyset: list the values that come after this one, exclusively, in the store's value order. Pass the
    /// previous page's <see cref="TagValuePage.NextAfter" />. Null starts at the first value. A value that no event
    /// carries (any more) is still a valid position.
    /// </summary>
    public string? After { get; init; }

    /// <summary>The most values a page holds. At least 1.</summary>
    public int PageSize { get; init; } = DefaultPageSize;

    /// <summary>
    /// Optional: list only the values whose string form starts with this text, compared ordinal
    /// case-insensitively as <see cref="EventQuery.TagValues" /> compares values, so an operator's pasted Guid
    /// matches whatever casing the engine renders. Null or empty lists every value. Combines with
    /// <see cref="After" /> to page through the matching values.
    /// </summary>
    public string? Prefix { get; init; }

    /// <summary>
    /// The checks every store makes before reading anything: a tag name is given, and the page holds at least one
    /// value. Call it first thing in an implementation.
    /// </summary>
    /// <exception cref="ArgumentException"><see cref="TagName" /> is null, empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="PageSize" /> is less than 1.</exception>
    public void AssertIsWellFormed()
    {
        if (string.IsNullOrWhiteSpace(TagName))
        {
            throw new ArgumentException("A tag value listing needs the name of a registered tag type.",
                nameof(TagName));
        }

        if (PageSize < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(PageSize), PageSize,
                "A tag value listing page holds at least one value.");
        }
    }
}

/// <summary>
/// One value of a tag type, in a <see cref="TagValuePage" /> (jasperfx#1317).
/// </summary>
/// <param name="Value">
/// The value's canonical string form (<see cref="TagValueStringifier.Stringify" />): a Guid as <c>"d"</c>, a number
/// in the invariant culture. The form <see cref="EventQuery.TagValues" /> and <see cref="TagValueQuery.After" />
/// take back.
/// </param>
/// <param name="EventCount">How many non-archived events carry the value, within the query's tenant.</param>
/// <param name="FirstSequence">The lowest sequence of those events.</param>
/// <param name="LastSequence">The highest sequence of those events: when the value was last touched.</param>
public sealed record TagValueSummary(string Value, long EventCount, long FirstSequence, long LastSequence);

/// <summary>
/// One page of <see cref="IEventDatabase.FetchTagValuesAsync" /> (jasperfx#1317).
/// </summary>
/// <param name="Values">The page's values, in the store's value order, each once.</param>
/// <param name="NextAfter">
/// What to pass as <see cref="TagValueQuery.After" /> for the next page: the last value of this one. Null exactly
/// when no value follows this page, so a full last page is not followed by an empty one.
/// </param>
public sealed record TagValuePage(IReadOnlyList<TagValueSummary> Values, string? NextAfter)
{
    /// <summary>A page with no values and nothing after it.</summary>
    public static TagValuePage Empty { get; } = new([], null);
}
