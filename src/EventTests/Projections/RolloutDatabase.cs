using System.Collections.Concurrent;
using JasperFx.Events;
using JasperFx.Events.Projections;
using NSubstitute;

namespace EventTests.Projections;

/// <summary>
/// One database's stored rollouts and progression rows behind a substituted <see cref="IEventDatabase"/>.
/// </summary>
public class RolloutDatabase
{
    public readonly ConcurrentDictionary<(string Name, uint Version), ProjectionRollout> Rollouts = new();
    public readonly List<ShardState> Progress = new();
    public int Reads;
    public int Writes;

    public RolloutDatabase(string identifier) : this(identifier, Substitute.For<IEventDatabase>())
    {
    }

    public RolloutDatabase(string identifier, IEventDatabase database)
    {
        Database = database;
        Database.Identifier.Returns(identifier);

        Database.AllProjectionProgress(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<ShardState>>(Progress.ToArray()));

        Database.FetchProjectionRolloutsAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref Reads);
            throwIfDown();
            return Task.FromResult<IReadOnlyList<ProjectionRollout>>(Rollouts.Values.ToArray());
        });

        Database.TryAddProjectionRolloutAsync(Arg.Any<string>(), Arg.Any<uint>(), Arg.Any<ProjectionRolloutState>(),
            Arg.Any<CancellationToken>()).Returns(call =>
        {
            Interlocked.Increment(ref Writes);
            throwIfDown();
            var (name, version) = (call.ArgAt<string>(0), call.ArgAt<uint>(1));
            return Task.FromResult(Rollouts.TryAdd((name, version),
                new ProjectionRollout(name, version, call.ArgAt<ProjectionRolloutState>(2), DateTimeOffset.UtcNow)));
        });
    }

    public IEventDatabase Database { get; }

    public bool IsDown { get; set; }

    private void throwIfDown()
    {
        if (IsDown) throw new InvalidOperationException($"{Database.Identifier} is down");
    }
}
