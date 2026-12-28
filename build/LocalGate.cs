using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Bobcat.Resilience;
using Bobcat.Supervisor;
using Bobcat.Supervisor.Progress;
using Nuke.Common;
using Nuke.Common.IO;
using Nuke.Common.Tools.DotNet;
using static Nuke.Common.Tools.DotNet.DotNetTasks;

// The local gate (jasperfx#1557), on Bobcat.Supervisor's Gate (bobcat#729,
// https://github.com/JasperFx/bobcat/blob/main/docs/local-gates.md): everything dotnet.yml runs, on this
// machine, as one command, for the days JasperFx is gated locally instead of by GitHub Actions. Modelled
// on Weasel's build/LocalGate.cs (weasel#733) and Wolverine's (GH-5125).
//
//   ./build.sh LocalGate                               every suite on its newest framework, then the extras
//   ./build.sh LocalGate --framework net11.0           every suite on net11.0 (a net10.0-only one on net10.0)
//   ./build.sh LocalGate --framework all               every framework, the CI matrix
//   ./build.sh LocalGate --gate-only EventTests        only the suites and extras whose name contains it
//   ./build.sh LocalGate --gate-workers 6              a smaller worker budget
//
// The order: Compile builds the solution once, exactly as the CI job's compile step does. Then every test
// project Test depends on is one unit per framework, run by its own supervisor with its CI target's
// policy (one attempt per test, as `dotnet test` gives it: no retries), most work first. Then the extras
// dotnet.yml runs beside the suites: the AOT smoke tests, the shipped MSBuild targets, the command-line
// smoke commands and the docs samples. Every one runs even when an earlier one is red, and Nuke's summary
// names each with its verdict and duration.
//
// JasperFx needs no container: no suite talks to a database or a broker, so the gate has no service
// tracks. Its one track keeps StressTests apart from EventTests, for the reason StressTests is its own
// project (#1148): StressTests saturates the machine on purpose, and EventTests holds timing-sensitive
// tests such as HighWaterAgent's 200ms staleness watchdog.
//
// Visibility: every unit's run is published to a Bobcat monitor when one answers at BOBCAT_MONITOR_URL
// (default http://localhost:5525, critterstack), tagged {BOBCAT_RUN_TAG}/{project}.{framework}, so a
// critterstack plan's gate can wait on it. The whole gate is reported there too, as a progress whose
// steps are the Nuke targets and, under LocalGateSuites, the gate's build and every unit. With nothing
// listening (a CI runner) it costs one refused local connection; BOBCAT_MONITOR=0 turns it all off.
partial class Build
{
    [Parameter("LocalGate: worker processes across every unit at once. Default: half the cores")]
    readonly int? GateWorkers;

    [Parameter("LocalGate: run only the suites (by test project name) and extras (by target name) containing one of these, e.g. --gate-only EventTests SmokeTestAot")]
    readonly string[] GateOnly;

    /// <summary>
    /// One test project of the gate: the CI target that runs it today, the lanes its supervisor runs,
    /// the tracks it holds, and whether its CI target pins it to one framework.
    /// </summary>
    sealed record GateSuite(string Project, string CITarget, int Workers = 1, string[] Tracks = null,
        bool OneFramework = false)
    {
        public AbsolutePath Path => RootDirectory / "src" / Project / $"{Project}.csproj";
    }

    /// <summary>
    /// Held by the two suites that must not overlap: StressTests drives many threads on purpose, and
    /// EventTests holds timing-sensitive tests (#1148).
    /// </summary>
    const string StressTrack = "stress";

    /// <summary>
    /// Every test project <see cref="Test"/> depends on, as dotnet.yml runs it, in the order a first run
    /// starts them: longest first. After a run, the gate orders by the durations it recorded
    /// (artifacts/local-gate/gate-durations.json). One worker each, which is what `dotnet test` gives a suite:
    /// one process, xUnit's own parallelism inside it.
    /// </summary>
    static readonly GateSuite[] GateSuites =
    [
        new("EventTests", nameof(TestEvents), Tracks: [StressTrack]),
        new("CoreTests", nameof(TestCore)),
        new("CodegenTests", nameof(TestCodegen)),
        new("StressTests", nameof(TestStress), Tracks: [StressTrack]),
        new("EventStoreTests", nameof(TestEventStore)),
        new("InMemoryEventStoreTests", nameof(TestInMemoryEventStore)),
        new("CommandLineTests", nameof(TestCommandLine)),

        // Regenerates the fixture's Generated.fs and compiles it, so two frameworks would race on one file:
        // its CI target pins it to one framework, and so does the gate.
        new("CodegenTests.FSharp", nameof(TestCodegenFSharp), OneFramework: true),
        new("JasperFx.SourceGenerator.Tests", nameof(TestSourceGenerators)),
        new("JasperFx.Events.SourceGenerator.Tests", nameof(TestSourceGenerators)),
        new("JasperFx.Aspire.Tests", nameof(TestAspire)),
        new("JasperFx.Events.AspNetCore.Tests", nameof(TestAspNetCore)),
        new("JasperFx.Events.MicrosoftExtensionsAI.Tests", nameof(TestMicrosoftExtensionsAI)),
        new("JasperFx.DynamicLinq.Tests", nameof(TestDynamicLinq))
    ];

    /// <summary>
    /// Test projects (anything referencing xunit.v3 in jasperfx.slnx or under src/) that the gate leaves out
    /// on purpose, each with its reason. A test project in neither this list nor <see cref="GateSuites"/>
    /// fails <see cref="Compile"/>, so a new suite can't be silently left out of the gate. Empty today:
    /// every test project runs in CI.
    /// </summary>
    static readonly Dictionary<string, string> NotGated = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// What the gate runs after the suites, each a target dotnet.yml (or the docs workflow) runs today.
    /// SmokeTestAotRoots is not here: an ILC publish of a surface that rarely changes, it runs weekly from
    /// aot-roots.yml rather than on every push.
    /// </summary>
    static readonly string[] GateExtras =
    [
        nameof(SmokeTestAot), nameof(SmokeTestAotCli), nameof(SmokeTestAotEventModel), nameof(SmokeTestBuildTargets),
        nameof(SmokeTestCommands), nameof(CompileDocSamples)
    ];

    static AbsolutePath LocalGateDirectory => RootDirectory / "artifacts" / "local-gate";

    /// <summary>
    /// The framework the targets pinned to one framework run on: the one --framework names when it names
    /// exactly one, else <see cref="SingleFramework"/>. So `--framework net11.0` runs the F# gate and the
    /// smoke commands on net11.0 too, and CI, which passes no --framework to them, is unchanged.
    /// </summary>
    string PinnedFramework =>
        !string.IsNullOrWhiteSpace(Framework) && !Framework.Contains(',') && !Framework.Contains(';') &&
        !Framework.Trim().Equals("all", StringComparison.OrdinalIgnoreCase) &&
        !Framework.Trim().Equals("newest", StringComparison.OrdinalIgnoreCase)
            ? Framework.Trim()
            : SingleFramework;

    Target LocalGate => _ => _
        .Description("jasperfx#1557: everything CI runs, on this machine: the suites through Bobcat's Gate, then the AOT, MSBuild targets, command and docs-sample smoke tests. --framework, --gate-only, --gate-workers")
        .DependsOn(LocalGateSuites)
        .DependsOn(GateExtras.Select(targetNamed).ToArray())
        .Executes(() =>
        {
            Serilog.Log.Information("LocalGate: {Elapsed} wall clock, Compile included; the summary below names every target",
                humanize(DateTimeOffset.UtcNow - _gateStartedAt));
        });

    /// <summary>
    /// The suites alone: every test project <see cref="Test"/> depends on, as units of one Bobcat gate, on
    /// the build <see cref="Compile"/> just made.
    /// </summary>
    Target LocalGateSuites => _ => _
        .Description("jasperfx#1557: every CI test suite as a unit of one Bobcat gate, longest first. --framework, --gate-only, --gate-workers")
        .DependsOn(Compile)
        .Before(GateExtras.Select(targetNamed).ToArray())
        .ProceedAfterFailure()
        .Executes(async () =>
        {
            var suites = selectGateSuites();
            if (suites.Length == 0)
            {
                Serilog.Log.Information("--gate-only {Names} matched no suite; no suite runs", string.Join(" ", GateOnly));
                return;
            }

            LocalGateDirectory.CreateDirectory();

            var gate = new GateDeclaration
            {
                Tracks = { new Track(StressTrack) },
                Frameworks = FrameworkSelection.Parse(Framework),
                Configuration = Configuration,

                // Compile built the solution, every project on its own frameworks, as the CI job does.
                SkipBuild = true,
                DurationsPath = LocalGateDirectory / "gate-durations.json",
                WorkerBudget = GateWorkers ?? Math.Max(1, Environment.ProcessorCount / 2),
                Configure = (_, supervisor) => applyCIPolicy(supervisor),

                // The gate's own steps and one per unit, under this target's step of the whole gate's progress
                Progress = _gateProgress,
                ProgressParent = _gateProgress is null ? null : nameof(LocalGateSuites),
                Log = message => Serilog.Log.Information("{Message:l}", message)
            };

            var repositoryFrameworks = declaredFrameworks();
            foreach (var suite in suites)
            {
                var project = gate.Project(suite.Path, suite.Workers);

                if (suite.OneFramework)
                {
                    project.Targeting(PinnedFramework);
                }
                else if (TargetFrameworks.Declared(suite.Path).Count == 0)
                {
                    // Most test projects inherit Directory.Build.props' TargetFrameworks, which the gate does
                    // not evaluate. The source generator suites declare net10.0 in the project, and keep it.
                    project.Targeting(repositoryFrameworks);
                }

                if (suite.Tracks is { Length: > 0 }) project.On(suite.Tracks);
            }

            var results = await gate.Run();

            try
            {
                File.WriteAllText(LocalGateDirectory / "gate.report.txt", results.ToText());
            }
            catch (Exception e)
            {
                Serilog.Log.Warning(e, "Could not write the gate report");
            }

            _gateProgress?.Message(
                $"LocalGateSuites: {results.Units.Count} unit(s), {results.Clean.Count} clean, {results.Flaky.Count} flaky, " +
                $"{results.Failed.Count} failed, {results.Indeterminate.Count} indeterminate, {results.NotRun.Count} not run; " +
                $"{humanize(results.Duration)} ({humanize(results.SequentialDuration)} one after the other) on {results.WorkerBudget} worker(s)");

            Assert.True(results.ExitCode == 0,
                $"LocalGateSuites is red: exit code {results.ExitCode}. The report above names every unit " +
                $"({RootDirectory.GetRelativePathTo(LocalGateDirectory / "gate.report.txt")}).");
        });

    /// <summary>
    /// The docs' code samples (src/DocSamples, mdsnippets' sources) compile. The docs workflows read them
    /// when the docs are built; the gate builds them with everything else, so a broken sample fails the push
    /// rather than the docs deployment.
    /// </summary>
    Target CompileDocSamples => _ => _
        .Description("Compile src/DocSamples, the docs' code samples")
        .DependsOn(Restore)
        .ProceedAfterFailure()
        .OnlyWhenDynamic(() => gateExtraSelected(nameof(CompileDocSamples)))
        .Executes(() =>
        {
            DotNetBuild(s => s
                .SetProjectFile(RootDirectory / "src" / "DocSamples" / "DocSamples.csproj")
                .SetConfiguration(Configuration)
                .EnableNoRestore());
        });

    Target VerifyLocalGateCoverage => _ => _
        .Description("jasperfx#1557: fails when a test project is neither a LocalGate suite nor in NotGated (build/LocalGate.cs)")
        .Executes(verifyLocalGateCoverage);

    /// <summary>
    /// The policy every CI test target runs a suite under, through `dotnet test`: one attempt per test, so
    /// no retry budget (Supervisor's default is none, and this says so). The stall threshold only names a
    /// test that has been in flight for two minutes, which nothing healthy in JasperFx comes near; it kills
    /// nothing.
    /// </summary>
    static void applyCIPolicy(Supervisor supervisor)
    {
        supervisor.RetryBudget = RetryBudget.None;
        supervisor.StallThreshold = TimeSpan.FromMinutes(2);
        supervisor.StallAction = StallAction.Report;
        supervisor.HeartbeatInterval = TimeSpan.FromSeconds(30);
        supervisor.ReleaseIdleLanes = true;

        // The gate publishes every unit already (GateDeclaration.PublishToMonitor); said here as well so a
        // unit's supervisor never depends on that default.
        supervisor.PublishToMonitor = true;
    }

    GateSuite[] selectGateSuites() => GateOnly is { Length: > 0 }
        ? GateSuites.Where(s => named(s.Project, GateOnly)).ToArray()
        : GateSuites;

    /// <summary>An extra runs unless --gate-only names something and not it. Always true outside the gate.</summary>
    bool gateExtraSelected(string target) => GateOnly is not { Length: > 0 } || named(target, GateOnly);

    static bool named(string name, string[] names) =>
        names.Any(x => name.Contains(x, StringComparison.OrdinalIgnoreCase));

    Target targetNamed(string name) => name switch
    {
        nameof(SmokeTestAot) => SmokeTestAot,
        nameof(SmokeTestAotCli) => SmokeTestAotCli,
        nameof(SmokeTestAotEventModel) => SmokeTestAotEventModel,
        nameof(SmokeTestBuildTargets) => SmokeTestBuildTargets,
        nameof(SmokeTestCommands) => SmokeTestCommands,
        nameof(CompileDocSamples) => CompileDocSamples,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Not a LocalGate extra")
    };

    /// <summary>The repository's TargetFrameworks, from Directory.Build.props.</summary>
    static string[] declaredFrameworks()
    {
        var frameworks = XDocument.Load(RootDirectory / "Directory.Build.props")
            .Descendants("TargetFrameworks")
            .Select(x => x.Value.Trim())
            .FirstOrDefault(x => x.Length > 0);

        Assert.True(frameworks is not null, "Could not read TargetFrameworks from Directory.Build.props");
        return frameworks!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    void verifyLocalGateCoverage()
    {
        // Every project jasperfx.slnx builds, and every project under src/, so one left out of the solution
        // is caught too. A test host references xunit.v3 itself; the compliance libraries reference only its
        // extensibility and assert packages, which is how they stay libraries.
        var fromSolution = Regex.Matches(File.ReadAllText(RootDirectory / "jasperfx.slnx"), @"Path=""([^""]+\.csproj)""")
            .Select(m => (RootDirectory / m.Groups[1].Value.Replace('\\', '/')).ToString());
        var underSrc = Directory.EnumerateFiles(RootDirectory / "src", "*.csproj", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") &&
                        !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));

        var testProjects = fromSolution.Concat(underSrc)
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p => File.Exists(p) && Regex.IsMatch(File.ReadAllText(p), @"Include=""xunit\.v3""", RegexOptions.IgnoreCase))
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        Assert.True(testProjects.Length > 0,
            "Found no xUnit v3 test project in jasperfx.slnx or src/. That is a broken guard, not a clean one.");

        var gated = GateSuites.Select(s => s.Project).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = testProjects.Where(p => !gated.Contains(p) && !NotGated.ContainsKey(p)).ToArray();
        var stale = GateSuites.Where(s => !File.Exists(s.Path)).Select(s => s.Project).ToArray();

        Assert.True(missing.Length == 0 && stale.Length == 0,
            (missing.Length > 0
                ? $"Test project(s) neither in LocalGate's GateSuites nor in NotGated (build/LocalGate.cs): {string.Join(", ", missing)}. " +
                  "Give each a CI test target that Test depends on and add it to GateSuites, or add it to NotGated with the reason it runs in no workflow. "
                : "") +
            (stale.Length > 0 ? $"GateSuites names project(s) with no project file: {string.Join(", ", stale)}." : ""));

        Serilog.Log.Information("LocalGate covers {Gated} of {Total} test project(s); {NotGated} in NotGated",
            testProjects.Count(gated.Contains), testProjects.Length, NotGated.Count);
    }

    static string humanize(TimeSpan span) => span.TotalHours >= 1
        ? $"{(int)span.TotalHours}h{span.Minutes:00}m{span.Seconds:00}s"
        : $"{(int)span.TotalMinutes}m{span.Seconds:00}s";

    // ─── The whole gate's progress, on the monitor ─────────────────────────────────────────────────────

    ProgressReporter _gateProgress;
    DateTimeOffset _gateStartedAt = DateTimeOffset.UtcNow;

    bool localGateScheduled => ScheduledTargets?.Any(t => t.Name == nameof(LocalGate)) == true;

    /// <summary>
    /// Started as the first target of a LocalGate run starts, when the execution plan is known: one step per
    /// target the run will execute, in order, with the gate's build and units added under LocalGateSuites as
    /// it runs. Bobcat's reporter never fails a build: with no console answering it reports nothing.
    /// </summary>
    void startGateProgress()
    {
        if (_gateProgress is not null || !localGateScheduled) return;

        _gateStartedAt = DateTimeOffset.UtcNow;
        var options = new ProgressOptions
        {
            By = "build/LocalGate",
            Repository = "JasperFx/jasperfx",
            Log = message => Serilog.Log.Information("LocalGate progress: {Message}", message)
        };

        foreach (var target in ScheduledTargets.Where(t => t.Name != nameof(LocalGate)))
            options.Steps.Add(new ProgressStep(target.Name, target.Name));

        var framework = string.IsNullOrWhiteSpace(Framework) ? "newest framework" : $"--framework {Framework}";
        _gateProgress = ProgressReporter.Start($"JasperFx LocalGate ({framework})", options);
        Serilog.Log.Information("LocalGate: reporting progress {Id} to the Bobcat monitor, when one answers", _gateProgress.Id);
    }

    protected override void OnTargetRunning(string target)
    {
        base.OnTargetRunning(target);
        startGateProgress();
        if (target != nameof(LocalGate)) _gateProgress?.Running(target);
    }

    protected override void OnTargetSucceeded(string target)
    {
        base.OnTargetSucceeded(target);
        if (target != nameof(LocalGate)) _gateProgress?.Done(target);
    }

    protected override void OnTargetFailed(string target)
    {
        base.OnTargetFailed(target);
        if (target != nameof(LocalGate)) _gateProgress?.Failed(target);
    }

    protected override void OnTargetSkipped(string target)
    {
        base.OnTargetSkipped(target);
        if (target != nameof(LocalGate)) _gateProgress?.Skipped(target);
    }

    protected override void OnBuildFinished()
    {
        base.OnBuildFinished();
        if (_gateProgress is null) return;

        var elapsed = humanize(DateTimeOffset.UtcNow - _gateStartedAt);
        _gateProgress.Finish(IsSucceeding ? ProgressFinish.Done : ProgressFinish.Failed,
                IsSucceeding ? $"LocalGate is green in {elapsed}" : $"LocalGate is red after {elapsed}",
                IsSucceeding ? 0 : 1)
            .GetAwaiter().GetResult();
    }
}
