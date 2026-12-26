using JasperFx.Events;
using JasperFx.Events.Projections;
using NSubstitute;

namespace EventTests.Projections;

/// <summary>
/// One database's progression rows behind a substituted <see cref="IEventDatabase"/>.
/// </summary>
public class RolloutDatabase
{
    public readonly List<ShardState> Progress = new();
    public int Reads;

    public RolloutDatabase(string identifier) : this(identifier, Substitute.For<IEventDatabase>())
    {
    }

    public RolloutDatabase(string identifier, IEventDatabase database)
    {
        Database = database;
        Database.Identifier.Returns(identifier);

        Database.FetchProjectionPositionsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            Interlocked.Increment(ref Reads);
            if (IsDown) throw new InvalidOperationException($"{Database.Identifier} is down");

            return Task.FromResult<IReadOnlyList<ProjectionPosition>>(Progress
                .Select(x => ShardName.TryParse(x.ShardName, out var name) ? new ProjectionPosition(name!, x.Sequence) : null)
                .OfType<ProjectionPosition>()
                .Where(x => x.Name.Name == call.ArgAt<string>(0))
                .ToArray());
        });
    }

    public IEventDatabase Database { get; }

    public bool IsDown { get; set; }
}

/// <summary>
/// The one place of a store, with the number of round trips to it.
/// </summary>
public class RolloutStorage(TimeProvider? time = null) : IProjectionRolloutStorage
{
    private readonly InMemoryProjectionRolloutStorage _inner = new(time);
    public int Reads;
    public int Writes;

    public bool IsDown { get; set; }

    public IReadOnlyList<ProjectionRolloutRecord> Records => _inner.FetchAsync(default).Result.Records;

    public Task<ProjectionRolloutSnapshot> FetchAsync(CancellationToken token)
    {
        count(ref Reads);
        return _inner.FetchAsync(token);
    }

    public Task<bool> TryChangeStateAsync(ProjectionRolloutRecord record, string? expectedState, CancellationToken token)
    {
        count(ref Writes);
        return _inner.TryChangeStateAsync(record, expectedState, token);
    }

    public Task WriteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token)
    {
        count(ref Writes);
        return _inner.WriteAsync(records, token);
    }

    public Task DeleteAsync(IReadOnlyList<ProjectionRolloutRecord> records, CancellationToken token)
    {
        count(ref Writes);
        return _inner.DeleteAsync(records, token);
    }

    private void count(ref int calls)
    {
        Interlocked.Increment(ref calls);
        if (IsDown) throw new InvalidOperationException("the rollout storage is down");
    }
}
