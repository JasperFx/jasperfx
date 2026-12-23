using JasperFx.Events.Projections;
using Shouldly;

namespace EventTests.Projections;

// marten#6420: of two versions of a projection, exactly one performs the side effects of every event
public class SideEffectMoveTests
{
    private static readonly ShardName Prior = ShardName.Compose("claims", version: 52);
    private static readonly ShardName Next = ShardName.Compose("claims", version: 53);
    private static readonly ShardName Later = ShardName.Compose("claims", version: 54);

    private static readonly (ProjectionVersionPair Pair, ProjectionRolloutState? State)[] Chain =
    [
        (new ProjectionVersionPair("claims", 52, 53, true, true), ProjectionRolloutState.Promoted),
        (new ProjectionVersionPair("claims", 53, 54, true, true), ProjectionRolloutState.Building)
    ];

    private static SideEffectStanding standingOf(ShardName name, params ProjectionPosition[] versions)
        => ProjectionVersionPair.StandingOf(name, ProjectionVersionPair.OwnerOf(name, Chain, versions), versions);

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
        standingOf(Prior, at(Prior, 1000), at(Next, 10)).ShouldBe(new SideEffectStanding(null, false, 0, 0));
        standingOf(Next, at(Prior, 1000), at(Next, 10)).ShouldBe(new SideEffectStanding(null, true, 0, 1000));
        standingOf(Next).ShouldBe(new SideEffectStanding(null, true, 0, 0));
    }

    [Fact]
    public void after_a_move_the_new_version_does()
    {
        standingOf(Prior, at(Prior, 1000, 1), at(Next, 1200, 1, 1000)).ShouldBe(new SideEffectStanding(1, true, 0, 1200));
        standingOf(Next, at(Prior, 1000, 1), at(Next, 1200, 1, 1000)).ShouldBe(new SideEffectStanding(1, false, 1000, 0));
    }

    [Fact]
    public void only_one_of_a_whole_chain_of_versions_does()
    {
        // 53 replaced 52 and 54 replaced 53. A release with 52 and 53 comes back, and neither of those has them
        ProjectionPosition[] versions = [at(Prior, 1000, 1), at(Next, 1200, 2), at(Later, 1300, 2, 1200)];
        standingOf(Prior, versions).ShouldBe(new SideEffectStanding(1, true, 0, 1300));
        standingOf(Next, versions).ShouldBe(new SideEffectStanding(2, true, 0, 1300));
        standingOf(Later, versions).ShouldBe(new SideEffectStanding(2, false, 1200, 0));
    }

    [Theory]
    [InlineData(ProjectionRolloutState.Promoted, 52u)]
    [InlineData(ProjectionRolloutState.Held, 52u)]
    [InlineData(ProjectionRolloutState.Retired, 53u)]
    public void every_version_agrees_on_who_starts_with_a_new_tenant(ProjectionRolloutState first, uint owner)
    {
        (ProjectionVersionPair Pair, ProjectionRolloutState? State)[] chain =
            [(Chain[0].Pair, first), (Chain[1].Pair, ProjectionRolloutState.Building)];
        foreach (var name in new[] { Prior, Next, Later })
        {
            ProjectionVersionPair.OwnerOf(name, chain, []).ShouldBe(owner);
        }
    }

    [Fact]
    public void a_version_that_was_given_up_does_not_confuse_the_next_one()
    {
        (ProjectionVersionPair Pair, ProjectionRolloutState? State)[] pairs =
        [
            (new ProjectionVersionPair("claims", 52, 53, true, false), ProjectionRolloutState.Held),
            (new ProjectionVersionPair("claims", 52, 54, true, true), ProjectionRolloutState.Retired)
        ];
        foreach (var name in new[] { Prior, Next, Later })
        {
            ProjectionVersionPair.OwnerOf(name, pairs, []).ShouldBe(54u);
        }
    }

    // Nothing ran the prior version when this tenant came. Two versions that both think that they start with it would do
    // everything twice, so that doesn't change when the state goes back
    [Theory]
    [InlineData(ProjectionRolloutState.Retired)]
    [InlineData(ProjectionRolloutState.Building)]
    [InlineData(ProjectionRolloutState.Held)]
    public void a_tenant_that_started_without_the_prior_version(ProjectionRolloutState state)
    {
        (ProjectionVersionPair Pair, ProjectionRolloutState? State)[] pairs =
            [(Chain[0].Pair with { NextRanAlone = true }, state)];
        foreach (var name in new[] { Prior, Next })
        {
            ProjectionVersionPair.OwnerOf(name, pairs, []).ShouldBe(53u);
            ProjectionVersionPair.OwnerOf(name, pairs, [at(Next, 100)]).ShouldBe(53u);
            ProjectionVersionPair.OwnerOf(name, pairs, [at(Prior, 0, 1, 100), at(Next, 100, 1)]).ShouldBe(52u);
        }

        // The prior version took them back and has forgotten about it
        ProjectionVersionPair.OwnerOf(Prior, [(pairs[0].Pair, ProjectionRolloutState.Held)], [at(Prior, 120), at(Next, 100, 2)]).ShouldBe(52u);
    }

    private static ProjectionVersionSituation situation(ProjectionRolloutState state, ProjectionPosition prior,
        ProjectionPosition next, bool runsPrior = true, bool runsNext = true)
        => new(new ProjectionVersionPair("claims", 52, 53, runsPrior, runsNext), state, prior, next,
            ProjectionVersionPair.OwnerOf(prior.Name, [Chain[0]], [prior, next]) == next.Name.Version ? next : prior)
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

    [Fact]
    public void once_a_version_is_given_up_the_prior_one_forgets_about_it()
    {
        // It is still behind what the other one has done
        var back = situation(ProjectionRolloutState.Held, at(Prior, 900, 2, 1000), at(Next, 1000, 2)) with { PriorIsFirst = true };
        back.Decide().ShouldBeNull();

        var done = back with { Prior = at(Prior, 1000, 2, 1000), Owner = at(Prior, 1000, 2, 1000) };
        var move = done.Decide().ShouldNotBeNull();
        move.Settle.ShouldBeTrue();
        var (from, to) = move.Apply(done.Next, done.Prior).ShouldNotBeNull();
        from.SideEffects.ShouldBe(new SideEffectRight(3, null));
        to.ShouldBe(at(Prior, 1000));

        // It is still the one that has them, and may lose them again later
        standingOf(Prior, from, to).ShouldBe(new SideEffectStanding(null, false, 0, 0));
        standingOf(Next, from, to).Silent.ShouldBeTrue();
        new SideEffectMove(Prior, Next, null, 3).Apply(to, from).ShouldNotBeNull().To.SideEffects.ShouldBe(new SideEffectRight(4, 1000));

        // Once is enough, and not while the version before it could be mistaken for the one that has them
        (done with { Prior = to, Owner = to, Next = from }).Decide().ShouldBeNull();
        (done with { PriorIsFirst = false }).Decide().ShouldBeNull();
        move.Apply(done.Next, at(Prior, 999, 2, 1000)).ShouldBeNull();
        move.Apply(at(Next, 1000, 2, 900), done.Prior).ShouldBeNull();
        situation(ProjectionRolloutState.Building, done.Prior, done.Next).Decide().ShouldBeNull();
    }

    [Fact]
    public void a_later_version_hands_them_back_to_the_one_before_it_first()
    {
        // The release with 52 and 53 comes back after the one with 53 and 54
        var promoted = situation(ProjectionRolloutState.Promoted, PriorSilent, at(Next, 1000, 2)) with
        {
            Owner = at(Later, 1000, 2, 900), OwnerIsAlive = true
        };
        promoted.Decide().ShouldBeNull();
        (promoted with { OwnerIsStuck = true }).Decide().ShouldNotBeNull().To.ShouldBe(Next);
    }

    [Fact]
    public void a_version_that_nothing_runs_any_more_loses_them_to_the_nearest_one_that_does_run()
    {
        // Back over two releases at once
        var back = situation(ProjectionRolloutState.Promoted, PriorSilent, at(Next, 1000, 2)) with
        {
            Owner = at(Later, 1000, 2, 900)
        };
        var move = back.Decide().ShouldNotBeNull();
        (move.From, move.To).ShouldBe((Later, Next));
        (move.FromEpoch, move.ToEpoch).ShouldBe((2L, 2L));
        (back with { NextIsLocal = false }).Decide().ShouldNotBeNull().To.ShouldBe(Prior);
        (back with { State = ProjectionRolloutState.Held }).Decide().ShouldNotBeNull().To.ShouldBe(Prior);

        // And forward again
        var first = ShardName.Compose(Prior.Name, Prior.ShardKey, Prior.TenantId, 51);
        var forward = back with { Owner = at(first, 1000, 2, 900) };
        forward.Decide().ShouldNotBeNull().To.ShouldBe(Prior);

        // The last release has only the new version left
        var alone = situation(ProjectionRolloutState.Promoted, PriorSilent, at(Next, 1000, 2), runsPrior: false) with
        {
            Owner = at(first, 1000, 2, 900)
        };
        alone.Decide().ShouldNotBeNull().To.ShouldBe(Next);
        (alone with { OwnerIsAlive = true }).Decide().ShouldBeNull();
        (alone with { NextIsLocal = false }).Decide().ShouldBeNull();
    }

    // Nodes that come and go at any moment, that remember an old epoch or an old position of the other version, and
    // moves at the worst times. Every event has to get its side effects once, whatever the order.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void every_event_gets_its_side_effects_exactly_once_whatever_happens(int seed)
    {
        for (var run = 0; run < 2000; run++) simulate(new Random(seed * 100_000 + run), Chain);
    }

    // The same, for a shard that started when nothing ran the first version, which was put back after that
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void also_after_going_back_to_a_version_that_was_not_run(int seed)
    {
        for (var run = 0; run < 2000; run++)
        {
            simulate(new Random(seed * 100_000 + run),
                [(Chain[0].Pair with { NextRanAlone = true }, ProjectionRolloutState.Held), Chain[1]]);
        }
    }

    private static void simulate(Random random, (ProjectionVersionPair Pair, ProjectionRolloutState? State)[] chain)
    {
        ShardName[] names = [Prior, Next, Later];
        var rows = names.ToDictionary(x => x, x => at(x, 0));
        var done = new List<long>();
        var agents = new List<(ShardName Name, SideEffectStanding Standing, long Floor, long Owner)>();
        long highWater = 0;

        ShardName owner() => names[ProjectionVersionPair.OwnerOf(Prior, chain, rows.Values.ToArray()) - 52];

        void commit(int index)
        {
            var (name, standing, floor, ownerPosition) = agents[index];
            var ceiling = Math.Min(highWater, floor + random.Next(1, 8));
            if (standing.Silent) ceiling = Math.Min(ceiling, ownerPosition);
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
            agents[index] = (name, standing, ceiling, ownerPosition);
            if (!standing.Silent && floor >= standing.After)
            {
                for (var sequence = floor + 1; sequence <= ceiling; sequence++) done.Add(sequence);
            }
        }

        void start(ShardName name)
        {
            var versions = rows.Values.ToArray();
            var standing = ProjectionVersionPair.StandingOf(name, ProjectionVersionPair.OwnerOf(name, chain, versions), versions);
            agents.Add((name, standing, rows[name].Sequence, standing.OwnerPosition));
        }

        void move()
        {
            var from = owner();
            var to = from == Next ? random.Next(2) == 0 ? Prior : Later : Next;

            // The first version may forget that it ever lost them
            var settle = from == Prior && random.Next(3) == 0;
            if (settle) (from, to) = (to, from);
            var result = new SideEffectMove(from, to, rows[from].SideEffects?.Epoch, rows[to].SideEffects?.Epoch)
                { OnlyWhenNotAhead = random.Next(2) == 0, Settle = settle }.Apply(rows[from], rows[to]);
            if (result == null) return;
            rows[from] = result.Value.From;
            rows[to] = result.Value.To;
        }

        for (var step = 0; step < 200; step++)
        {
            switch (random.Next(10))
            {
                case 0 or 1: highWater += random.Next(1, 10); break;
                case 2 or 3: start(names[random.Next(3)]); break;
                case 4 when agents.Count > 0: agents.RemoveAt(random.Next(agents.Count)); break;
                case 5: move(); break;
                case 6 when agents.Count > 0:
                    // It hears how far the version with the side effects is, as long as that is true for it
                    var index = random.Next(agents.Count);
                    var agent = agents[index];
                    if (!agent.Standing.Silent || rows[agent.Name].SideEffects?.Epoch != agent.Standing.Epoch) break;
                    agents[index] = agent with { Owner = Math.Max(agent.Owner, rows[owner()].Sequence) };
                    break;
                default:
                    if (agents.Count > 0) commit(random.Next(agents.Count));
                    break;
            }

            var ahead = Math.Max(rows[owner()].Sequence, rows[owner()].SideEffects?.After ?? 0);
            rows.Values.Max(x => x.Sequence).ShouldBeLessThanOrEqualTo(ahead);
        }

        agents.Clear();
        start(owner());
        while (agents.Count > 0 && rows[agents[0].Name].Sequence < highWater) commit(0);

        done.ShouldBe(Enumerable.Range(1, (int)highWater).Select(x => (long)x));
    }
}
