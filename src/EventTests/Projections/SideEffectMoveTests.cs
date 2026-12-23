using JasperFx.Events.Projections;
using Shouldly;

namespace EventTests.Projections;

// marten#6420: of two versions of a projection, exactly one performs the side effects of every event
public class SideEffectMoveTests
{
    private static readonly ShardName Prior = ShardName.Compose("claims", version: 52);
    private static readonly ShardName Next = ShardName.Compose("claims", version: 53);
    private static readonly ProjectionVersionPair Both = new("claims", 52, 53, true, true);

    private static ProjectionPosition at(ShardName name, long sequence, long? epoch = null, long? after = null)
        => new(name, sequence) { SideEffects = epoch == null ? null : new SideEffectRight(epoch.Value, after) };

    [Fact]
    public void the_right_moves_at_the_position_of_the_one_that_had_it()
    {
        var (from, to) = new SideEffectMove(Prior, Next, null, null).Apply(at(Prior, 1000), at(Next, 990)).ShouldNotBeNull();

        from.ShouldBe(at(Prior, 1000, 1));
        to.ShouldBe(at(Next, 990, 1, 1000));
    }

    [Fact]
    public void it_moves_back_the_same_way()
    {
        var (from, to) = new SideEffectMove(Next, Prior, 1, 1).Apply(at(Next, 1200, 1, 1000), at(Prior, 1150, 1))
            .ShouldNotBeNull();

        from.ShouldBe(at(Next, 1200, 2));
        to.ShouldBe(at(Prior, 1150, 2, 1200));
    }

    [Fact]
    public void what_was_done_before_a_rebuild_is_not_done_again()
    {
        // The new version performed everything up to 5000, and is being built again from 0
        var (_, to) = new SideEffectMove(Next, Prior, 3, 3).Apply(at(Next, 10, 3, 5000), at(Prior, 4990, 3))
            .ShouldNotBeNull();

        to.SideEffects!.After.ShouldBe(5000);
    }

    [Fact]
    public void a_move_that_somebody_else_made_already_is_refused()
    {
        var move = new SideEffectMove(Prior, Next, null, null);

        move.Apply(at(Prior, 1000, 1), at(Next, 1000, 1, 1000)).ShouldBeNull();
        (move with { FromEpoch = 1, ToEpoch = 1 }).Apply(at(Prior, 1000, 1), at(Next, 1000, 1, 1000)).ShouldBeNull();
    }

    [Fact]
    public void a_version_that_got_ahead_can_wait()
    {
        var move = new SideEffectMove(Prior, Next, null, null) { OnlyWhenNotAhead = true };

        move.Apply(at(Prior, 1000), at(Next, 1001)).ShouldBeNull();
        move.Apply(at(Prior, 1001), at(Next, 1001)).ShouldNotBeNull();
    }

    [Fact]
    public void without_a_move_the_prior_version_performs_the_side_effects()
    {
        Both.StandingOf(Prior, at(Prior, 1000), at(Next, 10)).ShouldBe(new SideEffectStanding(null, false, 0, 0));
        Both.StandingOf(Next, at(Prior, 1000), at(Next, 10)).ShouldBe(new SideEffectStanding(null, true, 0, 1000));
        Both.StandingOf(Next, null, null).ShouldBe(new SideEffectStanding(null, true, 0, 0));
    }

    [Fact]
    public void after_a_move_the_new_version_does()
    {
        Both.StandingOf(Prior, at(Prior, 1000, 1), at(Next, 1200, 1, 1000)).ShouldBe(new SideEffectStanding(1, true, 0, 1200));
        Both.StandingOf(Next, at(Prior, 1000, 1), at(Next, 1200, 1, 1000)).ShouldBe(new SideEffectStanding(1, false, 1000, 0));
    }

    private static ProjectionVersionSituation situation(ProjectionRolloutState state, ProjectionPosition prior,
        ProjectionPosition next, bool runsPrior = true, bool runsNext = true)
        => new(new ProjectionVersionPair("claims", 52, 53, runsPrior, runsNext), state, prior, next)
        {
            PriorIsLocal = runsPrior, NextIsLocal = runsNext, NextHasCaughtUp = true, PriorIsAlive = true, NextIsAlive = true
        };

    private static readonly ProjectionPosition PriorOwns = at(Prior, 1000);
    private static readonly ProjectionPosition PriorSilent = at(Prior, 1000, 1);
    private static readonly ProjectionPosition NextSilent = at(Next, 1000);
    private static readonly ProjectionPosition NextOwns = at(Next, 1000, 1, 900);

    [Fact]
    public void the_new_version_takes_over_once_every_database_caught_up()
    {
        situation(ProjectionRolloutState.Building, PriorOwns, NextSilent).Decide().ShouldBeNull();
        situation(ProjectionRolloutState.CaughtUp, PriorOwns, NextSilent).Decide().ShouldNotBeNull().To.ShouldBe(Next);
        (situation(ProjectionRolloutState.CaughtUp, PriorOwns, NextSilent) with { NextHasCaughtUp = false }).Decide().ShouldBeNull();

        // A node of an older version of the event store may write the prior version, and knows nothing of a right
        (situation(ProjectionRolloutState.CaughtUp, PriorOwns, NextSilent) with { PriorIsLocal = false }).Decide().ShouldBeNull();
        situation(ProjectionRolloutState.CaughtUp, PriorSilent, NextOwns).Decide().ShouldBeNull();
    }

    [Fact]
    public void a_new_tenant_starts_with_the_version_that_has_all_the_others()
    {
        situation(ProjectionRolloutState.Promoted, at(Prior, 0), at(Next, 0)).Decide().ShouldNotBeNull().To.ShouldBe(Next);
        situation(ProjectionRolloutState.Building, at(Prior, 0), at(Next, 0)).Decide().ShouldBeNull();
    }

    [Fact]
    public void the_prior_version_takes_over_when_the_new_one_fails_or_is_given_up()
    {
        var promoted = situation(ProjectionRolloutState.Promoted, PriorSilent, NextOwns);
        promoted.Decide().ShouldBeNull();
        (promoted with { OwnerIsStuck = true }).Decide().ShouldNotBeNull().To.ShouldBe(Prior);
        (promoted with { State = ProjectionRolloutState.Held }).Decide().ShouldNotBeNull().To.ShouldBe(Prior);

        // It takes over where the prior version was a moment ago, so being a bit behind is no reason to go back
        (promoted with { Next = at(Next, 990, 1, 1000) }).Decide().ShouldBeNull();
        situation(ProjectionRolloutState.Held, PriorOwns, NextSilent).Decide().ShouldBeNull();
    }

    [Fact]
    public void a_release_that_dropped_the_prior_version_takes_what_nobody_does()
    {
        var alone = situation(ProjectionRolloutState.Building, PriorOwns, NextSilent, runsPrior: false);
        alone.Decide().ShouldBeNull();
        (alone with { PriorIsAlive = false }).Decide().ShouldNotBeNull().To.ShouldBe(Next);
        (alone with { OwnerIsStuck = true }).Decide().ShouldNotBeNull().To.ShouldBe(Next);
    }

    [Fact]
    public void so_does_the_previous_release_when_it_comes_back()
    {
        var back = situation(ProjectionRolloutState.Promoted, PriorSilent, NextOwns, runsNext: false);
        back.Decide().ShouldBeNull();
        (back with { NextIsAlive = false }).Decide().ShouldNotBeNull().To.ShouldBe(Prior);
        (back with { OwnerIsStuck = true }).Decide().ShouldNotBeNull().To.ShouldBe(Prior);
    }

    // Nodes that come and go at any moment, that remember an old epoch or an old position of the other version, and
    // moves at the worst times. Every event has to get its side effects once, whatever the order.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void every_event_gets_its_side_effects_exactly_once_whatever_happens(int seed)
    {
        for (var run = 0; run < 2000; run++) simulate(new Random(seed * 100_000 + run));
    }

    private static void simulate(Random random)
    {
        var rows = new Dictionary<ShardName, ProjectionPosition> { [Prior] = at(Prior, 0), [Next] = at(Next, 0) };
        var done = new List<long>();
        var agents = new List<(ShardName Name, SideEffectStanding Standing, long Floor, long Owner)>();
        long highWater = 0;

        void commit(int index)
        {
            var (name, standing, floor, owner) = agents[index];
            var ceiling = Math.Min(highWater, floor + random.Next(1, 8));
            if (standing.Silent) ceiling = Math.Min(ceiling, owner);
            else if (floor < standing.After) ceiling = Math.Min(ceiling, standing.After);
            if (ceiling <= floor) return;

            // The progress update of the event store
            var row = rows[name];
            if (row.Sequence != floor || row.SideEffects?.Epoch != standing.Epoch)
            {
                agents.RemoveAt(index);
                return;
            }

            rows[name] = row with { Sequence = ceiling };
            agents[index] = (name, standing, ceiling, owner);
            if (!standing.Silent && floor >= standing.After)
            {
                for (var sequence = floor + 1; sequence <= ceiling; sequence++) done.Add(sequence);
            }
        }

        void start(ShardName name)
        {
            var standing = Both.StandingOf(name, rows[Prior], rows[Next]);
            agents.Add((name, standing, rows[name].Sequence, standing.OwnerPosition));
        }

        void move(bool onlyWhenNotAhead)
        {
            var (from, to) = ProjectionVersionPair.NextOwns(rows[Next]) ? (Next, Prior) : (Prior, Next);
            var result = new SideEffectMove(from, to, rows[from].SideEffects?.Epoch, rows[to].SideEffects?.Epoch)
                { OnlyWhenNotAhead = onlyWhenNotAhead }.Apply(rows[from], rows[to]);
            if (result == null) return;
            rows[from] = result.Value.From;
            rows[to] = result.Value.To;
        }

        for (var step = 0; step < 150; step++)
        {
            switch (random.Next(10))
            {
                case 0 or 1: highWater += random.Next(1, 10); break;
                case 2: start(random.Next(2) == 0 ? Prior : Next); break;
                case 3 when agents.Count > 0: agents.RemoveAt(random.Next(agents.Count)); break;
                case 4: move(random.Next(2) == 0); break;
                case 5 when agents.Count > 0:
                    // It hears how far the other version is, if that is still true for it
                    var index = random.Next(agents.Count);
                    var agent = agents[index];
                    if (!agent.Standing.Silent || rows[agent.Name].SideEffects?.Epoch != agent.Standing.Epoch) break;
                    var other = rows[agent.Name == Prior ? Next : Prior].Sequence;
                    agents[index] = agent with { Owner = Math.Max(agent.Owner, other) };
                    break;
                default:
                    if (agents.Count > 0) commit(random.Next(agents.Count));
                    break;
            }

            var owner = ProjectionVersionPair.NextOwns(rows[Next]) ? rows[Next] : rows[Prior];
            var silent = ProjectionVersionPair.NextOwns(rows[Next]) ? rows[Prior] : rows[Next];
            silent.Sequence.ShouldBeLessThanOrEqualTo(Math.Max(owner.Sequence, owner.SideEffects?.After ?? 0));
        }

        agents.Clear();
        start(ProjectionVersionPair.NextOwns(rows[Next]) ? Next : Prior);
        while (agents.Count > 0 && rows[agents[0].Name].Sequence < highWater) commit(0);

        done.ShouldBe(Enumerable.Range(1, (int)highWater).Select(x => (long)x));
    }
}
