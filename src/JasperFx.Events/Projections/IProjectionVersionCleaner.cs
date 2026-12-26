namespace JasperFx.Events.Projections;

/// <summary>
///     What a store implements to have the data of a retired projection version removed by
///     <see cref="ProjectionVersionCleanup" /> (marten#6420).
/// </summary>
public interface IProjectionVersionCleaner
{
    /// <summary>
    ///     What the versions that this application runs side by side consist of: every projection that keeps its prior
    ///     version, with one entry for each of the two. This is recorded, because a later release does not know any more
    ///     which members an earlier version had. Answered from the configuration.
    /// </summary>
    IReadOnlyList<ProjectionVersionContents> DescribeKeptVersions();

    /// <summary>
    ///     What <paramref name="version" /> of a projection has to consist of according to the current registration, for a
    ///     version that nothing was recorded about. Answered from the configuration.
    /// </summary>
    ProjectionVersionContents DescribeVersion(string projectionName, uint version);

    /// <summary>
    ///     What is left of a version in one database. Changes nothing.
    /// </summary>
    Task<ProjectionVersionRemains> FindRemainsAsync(IEventDatabase database, ProjectionVersionContents contents,
        CancellationToken token);

    /// <summary>
    ///     Remove what is left of a version from one database. It can stop halfway and be called again.
    /// </summary>
    /// <remarks>
    ///     Never removes a table that the current configuration uses, whatever <paramref name="contents" /> says. The
    ///     progression goes last, so that a version that was removed for a part is still found.
    /// </remarks>
    Task RemoveAsync(IEventDatabase database, ProjectionVersionContents contents, CancellationToken token);
}

/// <summary>
///     What one version of a projection consists of (marten#6420).
/// </summary>
/// <param name="ProjectionName">The projection, without its version. For a composite, the name of the composite.</param>
/// <param name="Version"></param>
public sealed record ProjectionVersionContents(string ProjectionName, uint Version)
{
    /// <summary>
    ///     The members of a composite, which have progression of their own
    /// </summary>
    public IReadOnlyList<string> MemberNames { get; init; } = [];

    /// <summary>
    ///     The qualified names of the tables that only this version uses
    /// </summary>
    public IReadOnlyList<string> Tables { get; init; } = [];

    /// <summary>
    ///     Every name that this version can have progression, dead letters and parked identities under
    /// </summary>
    public IReadOnlyList<string> AllNames() =>
        MemberNames.Prepend(ProjectionName).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal ProjectionVersionContents Including(ProjectionVersionContents other) => this with
    {
        MemberNames = MemberNames.Union(other.MemberNames, StringComparer.OrdinalIgnoreCase).ToArray(),
        Tables = Tables.Union(other.Tables, StringComparer.OrdinalIgnoreCase).ToArray()
    };
}

/// <summary>
///     Something that is left of a projection version in a database (marten#6420).
/// </summary>
/// <param name="Kind">For an operator: a table, progression, dead letters, or parked identities.</param>
/// <param name="Name">The table, or the projection the rows are of.</param>
/// <param name="Size">For an operator: how much it is.</param>
public sealed record ProjectionVersionRemnant(string Kind, string Name, string Size);

/// <summary>
///     What is left of a projection version in one database (marten#6420).
/// </summary>
/// <param name="Database">The identifier of the database.</param>
/// <param name="Items">What will be removed.</param>
public sealed record ProjectionVersionRemains(string Database, IReadOnlyList<ProjectionVersionRemnant> Items)
{
    /// <summary>
    ///     How far this version is, by shard and tenant
    /// </summary>
    public IReadOnlyList<ProjectionPosition> Positions { get; init; } = [];

    /// <summary>
    ///     How long ago this version last made progress, by the clock of the database. Null when it has no progression.
    /// </summary>
    public TimeSpan? SilentFor { get; init; }

    /// <summary>
    ///     What stays although it looks like it belongs to this version, because nothing says that it does. For an
    ///     operator to look at.
    /// </summary>
    public IReadOnlyList<string> NotRecognized { get; init; } = [];
}
