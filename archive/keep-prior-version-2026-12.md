# KeepPriorVersion(): running two projection versions side by side (marten#6420), archived

**Status:** closed as `wontfix` on 2026-12-28, by decision of the maintainers. It is not rejected outright: this file
exists so the work can be brought back. Everything here was written by Anne Erdtsieck-Wijnen
([@erdtsieck](https://github.com/erdtsieck)) between 2026-12-22 and 2026-12-28. The review notes are ours.

## Summary

### The problem

[marten#6420](https://github.com/JasperFx/marten/issues/6420) asked for one application to run **two versions of the
same async projection side by side**: the version it is moving to, and the version it still serves. A projection
change could then be an ordinary pull request that merges to `main` and flows to production like any other.

Blue/green for projections works today: raise `Version`, start the new release next to the serving one, let it catch
up, cut over. `NodeRole.Warmup` and the side-effect gate made that safer. But the two versions live in **two builds**:

- a bump of a projection that takes two days to rebuild blocks `main`, and every hotfix behind it, for two days;
- so teams work around `main`, with pre-merge warm-ups, long-lived branches or hand-scheduled bumps;
- and the warm-up fleet is one more deployment to size, alert on and clean up.

erdtsieck's team runs about 2,173 tenants with per-tenant partitioned events. Its largest projection is a composite
of 13 members in four stages that takes about two days to rebuild.

### The design that was built

| Piece | What it does | PRs |
|---|---|---|
| `StartWhenReleased()` | Deploy a projection version without starting it; `projections release` starts it everywhere without a restart; `projections rollouts` lists what is held | jasperfx#1504 (**merged, shipped**), marten#6421, wolverine#6912 |
| `KeepPriorVersion(n)` | One registration runs `Trip:V3` and `Trip:V2`. Readers get the prior version until a later release drops the line | jasperfx#1505, marten#6423 |
| Exact side-effect handover | The right to perform side effects is stored with each shard's progress as an epoch plus a position. A handover is one transaction that locks both rows. The silent version never passes the owner. A node that missed a handover can't commit | jasperfx#1505, marten#6423 |
| Store-wide state | One state per version for the whole store: `Held`, `Building`, `CaughtUp`, `Promoted`, `Retired` (table `mt_event_projection_rollouts` in a "home" database) | jasperfx#1504/#1505, marten#6421/#6423 |
| Startup refusal | A process whose code doesn't fit what is served stops with `ProjectionVersionNotServedException`, naming the version to keep | jasperfx#1505 |
| Pipeline checks | `projections rollouts --json --assert-promoted --assert-deployable --assert-not-waiting`, `projections abandon` | jasperfx#1505, #1510 |
| Build limits | Per database (the existing warm-up limit, now changeable at runtime) and per database server across nodes (`DatabaseDescriptor.ServerKey`, a slot table); `projections limits`; build metrics | jasperfx#1507, marten#6428 |
| Composites | A whole composite keeps its prior version; `Without`/`Replace`/`Add` describe member differences; `projections cleanup` removes a retired version | jasperfx#1508, marten#6429 |
| Without a number | `KeepPriorVersion()` with no number: the store knows what is served; processes of one release (`ReleaseName`) serve the same version | jasperfx#1509, marten#6431 |
| Next version while building | A release with v4 starts while v3 still builds: it serves v2, holds v4 and leaves v3 paused | jasperfx#1510, marten#6432 |
| Going back | `projections abandon --accept-behind` returns to a prior version that was already replaced, with exact side effects | jasperfx#1511, marten#6433 |
| Exemptions | `projections exempt --tenant/--database [--undo]` lets a version take over without one tenant | jasperfx#1512, marten#6434 |
| Numberless composites | `UpToVersion(n, prior => …)`, so one release fits environments that serve different versions | jasperfx#1514, marten#6435 |
| Connection pool share | A build uses at most half of a database's pool (`IEventDatabase.MaxConnections`) | jasperfx#1515, marten#6430 |
| Stopping builds | A stopped build drops its page instead of finishing it | jasperfx#1516 |
| Wolverine placement | Builds get a fair share per node during a rolling deploy (`AwaitingRollout`); served agents stay, start first and are handed over first | wolverine#6918 |
| Rig | `src/Testing/ProjectionRolloutRig`: real processes, per-tenant partitions over several databases, `kill -9`, ledgers of side effects | wolverine#6918, #6923 |

In all: 23 open pull requests (10 JasperFx, 10 Marten, 3 Wolverine) plus the merged #1504. JasperFx's own changes
alone add over 10,000 lines, and the top of the Marten stack is +11,302 against master. The Marten PRs needed the matching JasperFx releases, so they did not compile in CI.

### Evidence collected

- **Unit and integration suites,** run locally on net10.0 on each head: JasperFx EventTests 5,788–5,873 passed, and
  Marten DaemonTests and EventSourcingTests (8,973 passed) with no failures. They are listed in each PR's
  description.
- **Marten, a twelve-member composite through three bumps** (60 tenants, 6,000 orders): each new version was up to
  date in 11–15 s with the side effects over in 14–16 s. 0 incomplete reads in 42,000. Every row was identical to a
  clean rebuild. Memory went from 18 MB to 30 MB and connections stayed at or below about 100.
- **The rig** (wolverine#6918 and #6923): across every scenario, including runs with 48 to 62 random `kill -9`s, **no
  side effect was ever missing or done twice and no document was wrong**. A served shard stood still for 3–13 s
  without kills and up to 77 s with them. The 77 s case is a known limit, below.
- **Start cost is flat in the number of databases:** the same queries and transactions for 1, 16 and 512 databases.

### Known limits at the time

- A killed process counts as running for 100 s, so going back to a release that keeps the prior version within that
  window waits for `VersionTakeoverTime` (30 s), restarted by every further kill.
- A handover waits for every tenant in every database. `exempt` is the way out.
- During a rolling deploy the **old** leader usually places the builds. Wolverine's placement only works once the
  Wolverine version with it has shipped one application release earlier.
- The rollout direction is guessed from node numbers, and a restarted old pod flips it. It cost 3–13% extra moves of
  served agents in simulation, and nothing else.
- Upgrade Marten in a release of its own first: an older Marten that migrates the schema drops the fence columns.

### Why it was parked

The work is careful and extensively tested. On 2026-12-28 the maintainers decided not to take it into the 7.x/10.x
line for now. At that point:
- no PR had the human-readable Bobcat specifications required for review before release;
- most of the 12/26 review decisions (below) had not been applied;
- Polecat and Fisher parity, which ships in the same release by rule, had not started;
- the CritterWatch UI, MCP, RBAC and license work for every new command had not started.

## What stays

**jasperfx#1504 (`StartWhenReleased()`) is merged and shipped**, in JasperFx 3.40.0 and 3.41.0, plus the follow-up
commit 0509ee02c: every database is checked, and `StartWhenReleased()` is refused at startup on a store that can't
store rollouts. It is **dormant**:
- no released store overrides `ProjectionGraph.CanStoreRollouts`, so every store refuses `StartWhenReleased()` at
  startup;
- `projections release` and `projections rollouts` exist on the command line but have nothing to act on.

It stays as-is, which keeps the public API unbroken. The smallest way to switch it on later is marten#6421 plus
wolverine#6912.

## What is salvaged into separate PRs

Each is ours to write, with erdtsieck as `Co-authored-by`, and none depends on the feature:

1. **JasperFx, from #1516:**
   - a hard stop reaches a composite's members (today they run on through every stage);
   - a stopped composite doesn't start its next stage;
   - `ProjectionExecution` passes a real cancellation token to `ApplyAsync` instead of `CancellationToken.None`;
   - a stopped page is not logged as an error.

   It comes with erdtsieck's `StoppingABuildTests`, without the build-only line.
2. **Marten, from #6429 (inside commit ad38eb732):** the tables of flat-table and event-projection members of a
   composite are created by schema management. Before, a composite never asked its members for them. It comes with
   migration tests (upgrade, idempotent, zero diff otherwise) and a release note. Check Polecat and Fisher for the
   same bug.
3. **Marten.PgVector, from #6431:** `VectorIndex<T>()` no longer builds the document mapping during configuration, so
   the order of `VectorIndex()` and `Projections.Add()` stops mattering. It comes with the two tests
   `a_vector_index_goes_with_every_version_in_any_order` and `a_vector_index_on_a_mapping_that_was_built_before`.
4. **Wolverine, from #6918:** a `wolverine.agents.unplaced` gauge in Balanced mode, tagged only by `UnplacedReason`,
   with docs and the KEDA scaling example.

## The pull requests

Every PR came from erdtsieck's forks. GitHub keeps each head at `refs/pull/<number>/head`, even if the fork branch is
deleted. To restore one: `git fetch origin pull/<number>/head:<branch>` in that repository, or check out the SHA below.
Each Marten and Wolverine PR targets the base branch directly and contains the commits of the PRs it stacks on, as
does each JasperFx PR above #1505. The "only this change" compare links are in each PR description.

### JasperFx ([JasperFx/jasperfx](https://github.com/JasperFx/jasperfx))

| PR | Title | Stacks on | Size | Head SHA |
|---|---|---|---|---|
| [#1504](https://github.com/JasperFx/jasperfx/pull/1504) | `AsyncOptions.StartWhenReleased()` | — | +2,230 −24 | merged as 2811df45 |
| [#1505](https://github.com/JasperFx/jasperfx/pull/1505) | `KeepPriorVersion()`: two versions of an async projection from one registration | #1504 | +4,288 −150 | ede2360de034 |
| [#1507](https://github.com/JasperFx/jasperfx/pull/1507) | Limit how many new versions build at once, per database and per database server | #1505 | +1,759 −46 own | 7ffdc9217811 |
| [#1508](https://github.com/JasperFx/jasperfx/pull/1508) | `KeepPriorVersion()` on a composite, and `projections cleanup` | #1505 | +1,936 −18 own | f9dd65e96970 |
| [#1509](https://github.com/JasperFx/jasperfx/pull/1509) | `KeepPriorVersion()` without a number | #1505 | +889 −36 own | 6f7e90f94569 |
| [#1510](https://github.com/JasperFx/jasperfx/pull/1510) | A release with another version starts while one is being built | #1509 | +383 −49 own | ce55e28de9db |
| [#1511](https://github.com/JasperFx/jasperfx/pull/1511) | `projections abandon --accept-behind` | #1510 | +417 −43 own | 3ce722d0a7b8 |
| [#1512](https://github.com/JasperFx/jasperfx/pull/1512) | `projections exempt` | #1511 | +440 −23 own | 1aa25032ada5 |
| [#1513](https://github.com/JasperFx/jasperfx/pull/1513) | The daemon no longer loses a running agent (`ImHashMap.Remove`) | — | closed 12/27, superseded by #1520 and #1543 (co-authored) | — |
| [#1514](https://github.com/JasperFx/jasperfx/pull/1514) | Numberless `KeepPriorVersion()` on a composite, and `UpToVersion()` | #1508 + #1509 | 3 commits | 3ee4d97b08cb |
| [#1515](https://github.com/JasperFx/jasperfx/pull/1515) | A build uses at most half of the connection pool | #1507 | +287 −58 own | 486aaafc1889 |
| [#1516](https://github.com/JasperFx/jasperfx/pull/1516) | A stopped build drops its page instead of finishing it | #1507 | +268 −14 own | 8d30b755c5b9 |

### Marten ([JasperFx/marten](https://github.com/JasperFx/marten))

| PR | Title | Needs | Head SHA |
|---|---|---|---|
| [#6421](https://github.com/JasperFx/marten/pull/6421) | `store.Advanced.ProjectionRollouts`: release a version that waits (compiles on JasperFx 3.41.0) | jasperfx#1504 (shipped) | 0a0651f30d30 |
| [#6423](https://github.com/JasperFx/marten/pull/6423) | `KeepPriorVersion()`: serve one version while the next is built | #6421, jasperfx#1505 | be1419335590 |
| [#6428](https://github.com/JasperFx/marten/pull/6428) | Divide the building of new versions over the nodes, per database server | #6423, jasperfx#1507 | c95de1d94701 |
| [#6429](https://github.com/JasperFx/marten/pull/6429) | `KeepPriorVersion()` on a composite, and removing what a retired version left | #6423, jasperfx#1508 | f48b01195360 |
| [#6430](https://github.com/JasperFx/marten/pull/6430) | A build uses at most half of the connection pool | #6428, jasperfx#1515 | f90f3bde7473 |
| [#6431](https://github.com/JasperFx/marten/pull/6431) | `KeepPriorVersion()` without a number | #6423, jasperfx#1509 | e91efcdbc9b3 |
| [#6432](https://github.com/JasperFx/marten/pull/6432) | Another version starts while one is being built | #6431, jasperfx#1510 | d341d8ed0684 |
| [#6433](https://github.com/JasperFx/marten/pull/6433) | Going back to a prior version that was replaced already (tests and docs) | #6432, jasperfx#1511 | 9e9acc8847d1 |
| [#6434](https://github.com/JasperFx/marten/pull/6434) | Take over without waiting for one tenant or database (test and docs) | #6433, jasperfx#1512 | d296a287a38a |
| [#6435](https://github.com/JasperFx/marten/pull/6435) | Numberless composite and `UpToVersion()` | #6429 + #6431, jasperfx#1514 | b3350c72ab7a |

### Wolverine ([JasperFx/wolverine](https://github.com/JasperFx/wolverine))

| PR | Title | Needs | Head SHA |
|---|---|---|---|
| [#6912](https://github.com/JasperFx/wolverine/pull/6912) | Advertise a projection version once it is released (compiles today) | marten#6421 to do anything | 51bc060f77c4 |
| [#6918](https://github.com/JasperFx/wolverine/pull/6918) | Build a new projection version on the nodes that serve the current one | #6912, jasperfx#1507, marten#6428 | 0576abeb5aec |
| [#6923](https://github.com/JasperFx/wolverine/pull/6923) | Rollout rig: a composite, a small connection pool, other releases during a build | #6918 and the whole chain | 8fc7f81bf135 |

### Notes per PR (from erdtsieck's descriptions)

- **jasperfx#1505.**
  - One projection lists a second set of shards, rather than two registrations under one name, because the current
    code runs both versions.
  - The state is stored once per store, not per database.
  - Giving a version up makes it `Held`, so a later release continues from what was built.
  - The prior version stays served until the code drops it, so what is read changes with a deployment and not in the
    middle of one.
  - A process reports once what it saw of a database, with a read time, and a store never lets an older report
    replace a newer one. Before, a repeated heartbeat report flipped `Promoted`/`Building` back and forth.
  - erdtsieck deliberately kept an 8-database sample for the very first lookup in a store, to keep start cost flat.
  - The newest commits (12/28) keep following the side-effect owner when it runs on another node, polling its
    progress row every second instead of every 30 s.
- **jasperfx#1507.**
  - It reuses `MaxConcurrentSideEffectGateWarmupsPerDatabase` instead of a second setting, and adds
    `MaxConcurrentBuildsPerDatabaseServer`.
  - Served work goes first.
  - The metrics `marten.projection.build.events_behind` and `marten.projection.build.shards` are tagged only by
    projection and version.
  - In the rig the build count followed limits of 2, 5, 1 and off. What was served never fell more than 2 s behind.
- **jasperfx#1508 / marten#6429.**
  - `Add()` in the prior-version callback covers a member the new version dropped. `Without("name")` covers a member
    neither version has.
  - A release that keeps a version records what that version consisted of, so cleanup knows.
  - Cleanup has no `CASCADE`, drops partitions one by one, removes progression last, and can be re-run.
  - Index names that contain the version number are rewritten for the prior table.
  - The large-composite test found a pre-existing composite rebuild fault, fixed in jasperfx#1506.
  - marten#6429 also contains a written analysis of "building only the members that changed" (alternative 18 in the
    issue): little saving unless a changed member reads events only, with a proposed first step of a per-member
    "last changed in version".
- **jasperfx#1509 / marten#6431.**
  - The number is looked up once, when the store is built. After that it is the numbered form.
  - Processes of one release go together: they are recognised by the build of the application and the projection
    assemblies, or by `DaemonSettings.ReleaseName`. That way one restarted process can't make the prior version
    stand still.
  - It refuses rather than guesses.
  - `SkipPriorVersions()` lets tools run without a database, codegen for example.
- **jasperfx#1510 / marten#6432.**
  - Nothing is stored for the waiting: it is derived from the other version's state.
  - `KeepPriorVersion(3)` can resolve to 2.
  - A version nothing runs goes back to `Building`.
  - A soak of 180 random node-chaos cases passed.
- **jasperfx#1511 / marten#6433.**
  - The side effects go back exactly.
  - A process keeps the version it serves up to date even after it is given up.
  - `--assert-deployable` reports a go-back to a stale version as a conflict.
  - erdtsieck found that a tenant arriving after the prior version was dropped had no explicit side-effect owner, and
    fixed it by recording that the new version once ran alone.
- **jasperfx#1512 / marten#6434.**
  - An exemption is a row in the rollout table, with no storage-contract change, and it ends by itself once the
    tenant catches up.
  - The exempted tenant reads the prior version while it is served, and then what was built so far.
- **jasperfx#1514 / marten#6435.**
  - `UpToVersion(n, …)` differences apply from newest to oldest, so one release fits environments that serve 52 or
    53.
  - Configuration is checked everywhere, even without a version to keep, so mistakes don't surface only in one
    environment.
- **jasperfx#1515 / marten#6430.**
  - With a pool of 3, served reads went from 86–96 ms to 2–3 ms, and reads per second roughly doubled.
  - Builds took about 2.3 times as long.
  - A pool of 1 is shared.
  - It also closed a gap in #1507, where composites and event projections took every write slot.
- **jasperfx#1516.** A node being replaced while it builds stopped in 0.1 s instead of 1.3–3.0 s. During the build the
  longest stall of a served shard went from 9–15 s to 5–6 s.
- **marten#6423.**
  - A session is bound to one version when it opens. `ProjectionVersionSelector.New`/`NewestReady` and
    `IQuerySession.Schema` cover hand-written SQL.
  - A node with an older Marten (tested with 10.6.0) is stopped by a CHECK constraint after a handover instead of
    repeating side effects.
  - The prior version's table is compared with its real columns, so a newly duplicated field is read from the JSON.
  - EF Core custom storage and TimescaleDB hypertables are refused.
- **wolverine#6918.**
  - Without it, the first new node got the whole build: 144 agents instead of 48 in a 24-database simulation.
  - Served work waited behind builds: 16 s without new data with 400 agents per version.
  - It recommends `HandOverAgentsOnShutdown` and `LeaderSuccession.NewestFirst` in the release being replaced.

## erdtsieck's comments outside the PRs

- **On [CritterWatch#1830](https://github.com/JasperFx/CritterWatch/issues/1830) (2026-12-28), about the rollout
  direction:**
  - erdtsieck confirmed in #6918's simulation that an old pod restarting mid-rollout flips the leader's guess.
  - It costs only extra moves of served agents: 1,026 against 993 for one restart, 1,242 against 1,095 when every old
    pod restarts (24 databases, 432 served agents, with database affinity).
  - There are no extra moves when a new pod starts first, or without affinity.
  - Node numbers alone can't tell a restart from the first pod of a rollback.
  - erdtsieck agreed that a **declared direction stored in the rollout record** is the right fix, with node numbers as
    the fallback, which also keeps a rollout working without CritterWatch.
- **On [jasperfx#1513](https://github.com/JasperFx/jasperfx/pull/1513):** the `ImHashMap.Remove()` detective work
  landed in #1520 and #1543, with erdtsieck as co-author.

## The review (2026-12-26), never applied or posted

If this comes back, these are the maintainers' decisions a revival must apply.

**Standing rules:**
- **Schema objects only when the feature is used:** the fence columns, the CHECK constraint, the rollout table and
  the slot table. The PRs create them always.
  - Migrations are tested for upgrade, zero diff without the feature, idempotence, and never dropping the fence while
    rollout state exists.
  - The fence columns stay in Marten's progression table definition once present.
- **Home database:** refuse a custom tenancy without a default database, and `StaticMultiTenancy` without a default.
  Refuse `MultiTenantedWithSingleServer()` unless a home is named. One shared home helper.
- **Node identity:** a JasperFx `IJasperFxNode`, a `ProjectionRollouts.For(…, nodeId)` overload, and Wolverine
  registering its `UniqueNodeId`.
- **Server identity:** a shared `DatabaseDescriptor.ServerKey` (host plus port), used by the daemon's slots and by
  Wolverine's leader. *(Applied in #1507.)*
- **Build slots:** count only `KeepPriorVersion()` builds. When the slot store is unreachable, fall back to the
  per-database limit. Add `DaemonSettings.BuildSlotsAreDividedByHost` plus a limits read API for Wolverine's leader.
- **Sampling:** sample until conclusive wherever databases are checked, with no hard stop at 8.
- **Startup:** the served-version lookup moves out of `DocumentStore`'s constructor into an async startup step with a
  lazy retry.
- **Bobcat specifications** for every change, reviewed before release. A new Marten spec project specifies the
  JasperFx behaviour.
- **Polecat and Fisher parity in the same release.** Fisher refuses per-tenant SQLite files.
- **CritterWatch parity:** every new projection command gets a UI action and an MCP endpoint, documented, behind RBAC
  and a license guard.
  - release, abandon and limits go under Rebuild;
  - cleanup, `abandon --accept-behind` and `exempt` go under an admin capability with confirmation;
  - in MCP, `version` is required when two are registered.

**Per PR:**
- **#1505:** fold in the late-arriving-tenant fix, and add a change marker for the home-database poll.
- **#1507:** use the host node id as slot owner, and mark `SideEffectGateWarmupThrottle` `[Obsolete]`.
- **#1508:**
  - cleanup is a dry run by default and drops only with `--apply` (the PR uses `--yes`);
  - it re-validates before dropping, records removed versions, and refuses while any live node row is on the version;
  - it never assumes yes;
  - index names need an explicit `{version}` placeholder, with the digit swap only as a warned fallback;
  - stateful shared members are refused or cloned.
- **#1509:** Wolverine supplies `ReleaseName` from the host app version. The assembly-identity default logs a warning.
- **#1510:**
  - a demoted, promoted version hands the side effects back immediately;
  - log at startup when `KeepPriorVersion(n)` resolves lower;
  - show it in CritterWatch.
- **#1511:**
  - the go-back check covers every database and reports the worst lag;
  - abandon refuses with certainty after a cleanup;
  - `--accept-behind` is admin-only.
- **#1512:**
  - an active exemption makes health Degraded, with a recurring warning for long-lived ones;
  - an "exempted, incomplete" badge in CritterWatch;
  - unknown tenants and databases are refused.
- **#1515:** the pool share is configurable (a fraction or a cap, default half). Npgsql multiplexing counts as an
  unknown pool size.
- **#6423:**
  - refuse a handover when the fence is missing;
  - an epoch-aware `HighWaterDetector` correction;
  - versioned dead letters;
  - eager `AddMartenStore<T>()` construction only for stores that keep a prior version.
- **wolverine#6912 and #6918:**
  - add the Solo-mode release refresh;
  - add `CapBuildsPerServer` with `UnplacedReason.AwaitingBuildSlot`, active only while the leader advertises
    `wolverine://features/build-slot-placement`;
  - the dispatcher's priority queue only during a rollout;
  - no rebalancing of served agents during a rollout, resuming after a configurable no-progress period (default 10
    minutes);
  - a chaos soak with rollout scenarios before any release;
  - document that the new Wolverine must be deployed one release before the first `KeepPriorVersion()` release;
  - a version-wide `Paused` agent restriction (`event-subscriptions-version://` URIs).

**Never settled:**
- whether Wolverine reports node departures so the rollout heartbeat can drop a killed node at once (a read-only
  `IClusterMembership.IsGone`);
- whether the CritterWatch `projections.view` capability, declared but enforced nowhere, gates rollout reads;
- which version the console's and MCP's pause, restart and rebuild act on while two are registered. The recommendation
  was none by default: every action is scoped to a row, and MCP requires `version`.

The full review is in the maintainers' notes of 2026-12-26 (`PROJECTION-ROLLOUTS-*-2026-12-26.md`).

## Issues closed with it

- [marten#6420](https://github.com/JasperFx/marten/issues/6420): erdtsieck's design proposal, the umbrella issue. It
  is a full design document: alternatives considered, failure modes, delivery plan and open questions.
- [polecat#1285](https://github.com/JasperFx/polecat/issues/1285) and [fisher#816](https://github.com/JasperFx/fisher/issues/816):
  the parity plans.
  - Polecat: fenced progress with `UPDLOCK`/`ROWLOCK`/`HOLDLOCK`, a CHECK added `WITH NOCHECK`, `sp_getapplock`
    slots.
  - Fisher: a single writer (`BEGIN IMMEDIATE`), and per-tenant files refused.
- CritterWatch [#1827](https://github.com/JasperFx/CritterWatch/issues/1827) (show held and building versions),
  [#1828](https://github.com/JasperFx/CritterWatch/issues/1828) (release action),
  [#1829](https://github.com/JasperFx/CritterWatch/issues/1829) (MCP),
  [#1830](https://github.com/JasperFx/CritterWatch/issues/1830) (blue/green rollout console),
  [#1832](https://github.com/JasperFx/CritterWatch/issues/1832) (command parity) and
  [#1833](https://github.com/JasperFx/CritterWatch/issues/1833) (agent-side release message).

## How to bring it back

1. Start from marten#6420 and this file, and re-decide the three open questions above.
2. Restore the heads from `refs/pull/<n>/head`, or the SHAs above. Rebase in stack order:
   1. JasperFx #1505;
   2. then #1507, #1515 and #1516;
   3. then #1508, #1509, #1510, #1511, #1512 and #1514;
   4. release JasperFx.
   5. Marten #6421, then #6423, #6428, #6430, #6429, #6431, #6432, #6433, #6434 and #6435;
   6. Polecat and Fisher parity, against the same JasperFx;
   7. Wolverine #6912, then #6918, with #6923 as evidence;
   8. CritterWatch last, against the released packages.
3. Apply the 12/26 decisions above, and write the Bobcat specs before anything ships. The scenario list per feature is
   in the 12/26 review notes.
4. Switching on only `StartWhenReleased()` is much smaller: marten#6421 plus wolverine#6912, with the schema and
   home-database rules, the specs, and Polecat and Fisher storage.
