namespace JasperFx.Events.Projections;

/// <summary>
///     A version that this application would serve, although a newer one replaced it here and nothing has kept it up to
///     date since then (marten#6420). That is what putting an older release back does, so the application starts, but
///     whoever reads the version gets old documents until it has caught up.
/// </summary>
/// <param name="ProjectionName">The projection name, without its version.</param>
/// <param name="Version">The version this application would serve.</param>
/// <param name="ReplacedBy">The version that replaced it, and that is served here now.</param>
/// <param name="IsGone">Nothing of the version is left, so it would be built from the first event.</param>
/// <param name="Message">What is wrong and what to do about it, for the operator.</param>
public record ProjectionVersionBehind(string ProjectionName, uint Version, uint ReplacedBy, bool IsGone, string Message);
