namespace JasperFx.Events.Projections;

/// <summary>
///     An <see cref="IProjectionRolloutStorage" /> that lives in this process, for an event store that does too.
/// </summary>
public sealed class InMemoryProjectionRolloutStorage : IProjectionRolloutStorage
{
    private readonly Dictionary<(string Name, uint Version, string Scope), ProjectionRolloutRecord> _records = new();
    private readonly TimeProvider _time;

    public InMemoryProjectionRolloutStorage(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<ProjectionRolloutSnapshot> FetchAsync(CancellationToken token)
    {
        lock (_records)
        {
            return Task.FromResult(new ProjectionRolloutSnapshot(_time.GetUtcNow(), _records.Values.ToArray()));
        }
    }

    /// <inheritdoc />
    public Task<bool> TryChangeStateAsync(ProjectionRolloutRecord record, string? expectedState,
        CancellationToken token)
    {
        lock (_records)
        {
            if (_records.GetValueOrDefault(keyOf(record))?.State != expectedState) return Task.FromResult(false);

            write(record);
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task WriteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token)
    {
        lock (_records)
        {
            foreach (var record in records) write(record);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task DeleteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token)
    {
        lock (_records)
        {
            foreach (var record in records) _records.Remove(keyOf(record));
        }

        return Task.CompletedTask;
    }

    private void write(ProjectionRolloutRecord record)
    {
        var now = _time.GetUtcNow();
        if (record.ObservedAt < now) now = record.ObservedAt.Value;

        var current = _records.GetValueOrDefault(keyOf(record));
        if (record.ObservedAt != null && current?.LastUpdated > now) return;

        _records[keyOf(record)] = record with
        {
            StateSince = current?.State == record.State ? current.StateSince : now,
            LastUpdated = now,
            ObservedAt = null
        };
    }

    private static (string, uint, string) keyOf(ProjectionRolloutRecord record)
        => (record.ProjectionName, record.Version, record.Scope);
}
