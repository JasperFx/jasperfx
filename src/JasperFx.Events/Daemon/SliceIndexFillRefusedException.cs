namespace JasperFx.Events.Daemon;

/// <summary>
/// jasperfx#1571: <see cref="IProjectionDaemon.FillSliceIndexAsync" /> would have written rows that can't be trusted, or
/// has written some and can't vouch for them any more. The index is still used for what it was good for before.
/// </summary>
public class SliceIndexFillRefusedException(string projectionName, string reason)
    : InvalidOperationException($"The slice index of projection '{projectionName}' can't be filled for old events: {reason}")
{
    public string ProjectionName { get; } = projectionName;
    public string Reason { get; } = reason;
}
