namespace JasperFx.Events.Projections;

/// <summary>
///     This application can't start next to what is stored about the versions of one of its projections (marten#6420): it
///     would serve a version that is incomplete here, or stop the one that is being served.
/// </summary>
public class ProjectionVersionNotServedException : Exception
{
    public ProjectionVersionNotServedException(string projectionName, uint version, uint? priorVersion,
        uint servedVersion, string advice) : base(
        $"Version {servedVersion} of projection '{projectionName}' is the one that is served here, and this application registers version {version}{(priorVersion == null ? " without a prior version" : $" with prior version {priorVersion}")}. {advice}")
    {
        ProjectionName = projectionName;
        Version = version;
        PriorVersion = priorVersion;
        ServedVersion = servedVersion;
    }

    public string ProjectionName { get; }

    /// <summary>
    ///     The version this application registers.
    /// </summary>
    public uint Version { get; }

    /// <summary>
    ///     The version this application keeps next to it, if any.
    /// </summary>
    public uint? PriorVersion { get; }

    /// <summary>
    ///     The version that is complete and served in this environment.
    /// </summary>
    public uint ServedVersion { get; }
}
