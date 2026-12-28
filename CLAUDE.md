# JasperFx - Claude Code Reference

## Project Overview

JasperFx is the foundational framework for the "Critter Stack" (.NET tools including Marten and Wolverine). It provides core utilities, a CLI framework (formerly Oakton), Roslyn-based runtime code generation, event sourcing abstractions with an async daemon, and multi-tenancy support.

## Tech Stack

- **Language:** C# 14, targeting .NET 10.0
- **Build:** Nuke (C# build automation)
- **Testing:** xUnit + Shouldly + NSubstitute
- **Key Dependencies:** Microsoft.CodeAnalysis (Roslyn), Spectre.Console, Polly.Core, FastExpressionCompiler

## Directory Structure

```
src/
├── JasperFx/                    # Core library (v1.17.2)
│   ├── Core/                    # Utilities, extensions, reflection, type scanning, filters, IoC
│   ├── CodeGeneration/          # Runtime code gen: Model/, Frames/, Services/
│   ├── CommandLine/             # CLI framework: Commands/, Descriptions/
│   ├── MultiTenancy/            # Tenant isolation patterns
│   └── Descriptors/             # Configuration metadata
│
├── JasperFx.Events/             # Event sourcing abstractions (v1.19.1)
│   ├── Projections/             # Projection definitions and lifecycle
│   ├── Daemon/                  # Async projection daemon
│   ├── Aggregation/             # Event aggregation patterns
│   ├── Grouping/                # Event grouping/slicing
│   └── Subscriptions/           # Event subscriptions
│
├── JasperFx.RuntimeCompiler/    # Roslyn compilation wrapper (v4.3.2)
├── JasperFx.Events.SourceGenerator/ # Source generator for aggregate projections (v1.19.1)
│
├── CoreTests/                   # Tests for JasperFx/Core
├── CodegenTests/                # Tests for JasperFx/CodeGeneration
├── CommandLineTests/            # Tests for JasperFx/CommandLine
├── EventTests/                  # Tests for JasperFx.Events
├── EventStoreTests/             # Additional event store tests
└── StressTests/                 # Concurrency stress tests, run one at a time
```

## Build Commands

```bash
./build.sh                  # Full build and test
./build.sh test-core        # Core tests only
./build.sh test-codegen     # Code generation tests only
./build.sh test-command-line # CLI tests only
./build.sh test-events      # Event tests only
./build.sh test-stress      # Concurrency stress tests only
./build.sh test             # All tests
./build.sh nuget-pack       # Package for NuGet
./build.sh Pack --version 3.0.0-local.1 --feed ~/code/local-nuget  # Local pack into a flat feed
./build.sh TestEvents --framework net10.0  # Test targets take one framework
./build.sh clean            # Clean outputs
```

Build configuration: `build/Build.cs`

### The local gate (jasperfx#1557)

`./build.sh LocalGate` runs everything `dotnet.yml` runs, on this machine, as one command: it builds the solution
once (`Compile`, as CI does), runs every test project `Test` depends on as a unit of one Bobcat gate
(`build/LocalGate.cs`, on Bobcat.Supervisor), longest first, then the extras: `SmokeTestAot`, `SmokeTestAotCli`,
`SmokeTestAotEventModel`, `SmokeTestBuildTargets`, `SmokeTestCommands` and `CompileDocSamples`. Every one runs
even when an earlier one is red, and Nuke's summary names each with its verdict and duration.

```bash
./build.sh LocalGate --framework net11.0          # every suite on net11.0 (the net10.0-only ones on net10.0)
./build.sh LocalGate --framework all              # every framework, the CI matrix
./build.sh LocalGate                              # each suite on its newest framework
./build.sh LocalGate --gate-only EventTests       # only the suites and extras whose name contains it
./build.sh LocalGate --gate-workers 6             # a smaller worker budget (default: half the cores)
./build.sh LocalGateSuites --framework net11.0    # the suites alone, no extras
```

- **No containers.** No JasperFx suite talks to a database or a broker, so nothing needs to be running. The
  AOT extras need the native toolchain (Xcode's command line tools on macOS, `clang` on Linux).
- Each unit runs under its CI target's policy: one attempt per test, no retries, one process with xUnit's own
  parallelism. StressTests and EventTests never overlap (the `stress` track), for the reason StressTests is its
  own project (#1148).
- `--framework <one>` also moves what CI pins to one framework (the CodegenTests.FSharp unit, `SmokeTestCommands`,
  `SmokeTestAot`'s run) onto that framework; without it they stay on `--single-framework` (net10.0), as in CI.
  The source generator suites, `SmokeTestAotCli`, `SmokeTestAotEventModel` and DocSamples target net10.0 alone in
  their project files, so they run on net10.0 whatever `--framework` says.
- **Visibility.** Every unit's run is published to a Bobcat monitor when one answers at `BOBCAT_MONITOR_URL`
  (default `http://localhost:5525`, critterstack), tagged `{BOBCAT_RUN_TAG}/{project}.{framework}`, so a
  critterstack plan's gate can wait on it: set `BOBCAT_RUN_TAG={plan}/{node}` exactly as the plan gives it. The
  whole gate is reported there as one progress ("JasperFx LocalGate"), a step per target with the gate's units
  under `LocalGateSuites`. `BOBCAT_MONITOR=0` turns it off; on a CI runner nothing listens and nothing is sent.
- The gate's report and unit durations go to `artifacts/local-gate/` (`gate.report.txt`, `gate-durations.json`,
  which orders the next run).
- **Every test project is in the gate.** `Compile` depends on `VerifyLocalGateCoverage`, which fails when a project
  referencing `xunit.v3` (in `jasperfx.slnx` or under `src/`) is neither in `GateSuites` nor in `NotGated`
  (`build/LocalGate.cs`). A new suite gets a CI test target that `Test` depends on and a `GateSuites` row.
- **The rule:** on a day CI is off, a push to `main` is gated by a green `./build.sh LocalGate --framework all`
  (or `--framework net11.0` when net11.0 is the only framework being gated locally) on the commit being pushed.

## Key Entry Points

| Concern | Start Here |
|---------|------------|
| CLI commands | `src/JasperFx/CommandLine/IJasperFxCommand.cs:5` |
| Code generation | `src/JasperFx/CodeGeneration/Model/GeneratedType.cs:15` |
| Frame abstraction | `src/JasperFx/CodeGeneration/Frames/Frame.cs:11` |
| Projections | `src/JasperFx.Events/Projections/ProjectionBase.cs:10` |
| Async daemon | `src/JasperFx.Events/Daemon/` |
| Type scanning | `src/JasperFx/Core/TypeScanning/TypeRepository.cs` |
| IoC conventions | `src/JasperFx/Core/IoC/AssemblyScanner.cs:27` |
| Service container | `src/JasperFx/ServiceContainer.cs` |
| Options | `src/JasperFx/JasperFxOptions.cs:17` |

## Testing Conventions

- Test projects mirror source: `CoreTests/` tests `JasperFx/Core/`, etc.
- Test classes named `{ClassName}Tests`
- NSubstitute for mocking, Shouldly for assertions
- Custom `SpecificationExtensions` in each test project for `ShouldHaveTheSameElementsAs()` etc.
- CI runs with `DISABLE_TEST_PARALLELIZATION=true`
- Tests that drive many threads or many rounds of a race go in `StressTests/`, not beside the code they cover. That project runs its tests one at a time, so they can't starve the timing-sensitive tests in the other suites of thread-pool threads.

## ImHashMap: never call `Remove()`

`Cache<TKey, TValue>`, `LightweightCache<TKey, TValue>`, the async daemon and much of JasperFx.Events keep state in
ImTools' `ImHashMap`. ImTools 4.0.0 (and 5.0.0-preview-01) `ImHashMap.Remove()` can lose OTHER keys once a map has
absorbed an earlier `Remove()`: they are still counted, but `TryFind()` no longer finds them (dadhi/ImTools#66,
jasperfx#1517). Use `map.Without(key)` from `JasperFx.Core.ImHashMapExtensions` instead. It rebuilds the map from the
survivors (O(n)) and works for every key type, `int` included. `AddOrUpdate()` is safe.
`src/BannedSymbols.txt` bans every `ImHashMap.Remove` overload through Microsoft.CodeAnalysis.BannedApiAnalyzers, and
`src/BannedSymbols.globalconfig` makes RS0030 an error, so a call in JasperFx or JasperFx.Events fails the build.
ImTools' own source, which is compiled into JasperFx from the NuGet cache, is exempted by a target in `JasperFx.csproj`.

## Additional Documentation

When working on specific areas, consult these specialized guides:

| Topic | File |
|-------|------|
| Architectural patterns | `.claude/docs/architectural_patterns.md` |

## Quick Reference

- **Solution:** `jasperfx.sln`
- **Global props:** `Directory.Build.props`
- **CI:** `.github/workflows/dotnet.yml`
- **License:** MIT
