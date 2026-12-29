using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;
using ImTools;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Daemon.HighWater;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spectre.Console;

namespace JasperFx.Events.CommandLine;

[UnconditionalSuppressMessage("AOT", "IL3050:RequiresDynamicCode",
    Justification = "Class-level: CLI projection host uses Type.MakeGenericType for IEventStore<TOperations, TQuerySession> shape discovery — runtime code generation. CLI tooling is a development-time surface, not part of AOT-published runtime.")]
internal class ProjectionHost: IProjectionHost
{
    private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cancellation = new();
    private readonly IHost _host;
    private readonly Lazy<DaemonStatusGrid> _statusGrid;
    private ImHashMap<Uri, IEventStore> _stores = ImHashMap<Uri, IEventStore>.Empty;

    public ProjectionHost(IHost host)
    {
        _host = host;

        _statusGrid = new Lazy<DaemonStatusGrid>(() =>
        {
            return new DaemonStatusGrid();
        });
    }

    public async Task<IReadOnlyList<EventStoreUsage>> AllStoresAsync()
    {
        var stores = _host.Services.GetServices<IEventStore>();
        var list = new List<EventStoreUsage>();

        foreach (var store in stores)
        {
            _stores = _stores.AddOrUpdate(store.Subject, store);
            var usage = await store.TryCreateUsage(CancellationToken.None);
            if (usage != null)
            {
                list.Add(usage);
            }
        }

        return list;
    }

    public void ListenForUserTriggeredExit()
    {
        var assembly = Assembly.GetEntryAssembly()!;
        AssemblyLoadContext.GetLoadContext(assembly)!.Unloading += context => Shutdown();

        Console.CancelKeyPress += (sender, eventArgs) =>
        {
            Shutdown();
            eventArgs.Cancel = true;
        };

        var shutdownMessage = "Press CTRL + C to quit";
        Console.WriteLine(shutdownMessage);
    }

    public void Shutdown()
    {
        _cancellation.Cancel();
        _completion.TrySetResult(true);
    }

    /// <summary>
    /// marten#6420: the daemon refuses to run or rebuild a version that waits for its release, so leave those out and
    /// say so rather than failing the whole action on them.
    /// </summary>
    internal static async Task<string[]> WithoutHeldAsync(IEventStore store, string[] projectionNames,
        IAnsiConsole console, CancellationToken token)
    {
        if (store.ProjectionRollouts is not { } rollouts) return projectionNames;

        await rollouts.RefreshAsync(token).ConfigureAwait(false);

        var held = store.RegisteredShardNames(includeCompositeMembers: true).Where(rollouts.IsHeld)
            .DistinctBy(x => x.Name).ToArray();

        foreach (var name in held.Where(x => projectionNames.Contains(x.Name, StringComparer.OrdinalIgnoreCase)))
        {
            console.WriteLine($"Skipped {name.Name}. {ProjectionRollouts.DescribeHeld(name)}",
                new Style(Color.Yellow));
        }

        return projectionNames.Where(x => !held.Any(h => h.Name.EqualsIgnoreCase(x))).ToArray();
    }

    public async Task<RebuildStatus> TryRebuildShardsAsync(EventStoreDatabaseIdentifier databaseIdentifier,
        ProjectionInput input,
        string[] projectionNames, TimeSpan? shardTimeout = null)
    {
        if (!_stores.TryFind(databaseIdentifier.SubjectUri, out var store))
        {
            throw new ArgumentOutOfRangeException(nameof(databaseIdentifier));
        }

        projectionNames = await WithoutHeldAsync(store, projectionNames, AnsiConsole.Console, _cancellation.Token)
            .ConfigureAwait(false);

        using var daemon = await store.BuildProjectionDaemonAsync(databaseIdentifier.DatabaseIdentifier);
        await daemon.PrepareForRebuildsAsync().ConfigureAwait(false);

        var highWater = daemon.Tracker.HighWaterMark;
        if (highWater == 0)
        {
            return RebuildStatus.NoData;
        }

        var watcher = new RebuildWatcher(highWater);
        using var unsubscribe = daemon.Tracker.Subscribe(watcher);

        var watcherTask = watcher.Start();

        // jasperfx#420: cap the per-database rebuild fan-out so a wide store
        // (many projections, especially under per-tenant partitioning) cannot
        // blow the connection pool / thrash the buffer cache. The --max-concurrent
        // CLI flag wins; otherwise the store's configured default applies; otherwise
        // the previous unbounded behavior. A non-positive value stays unbounded.
        var maxConcurrent = input.ResolveMaxDegreeOfParallelism(store.MaxConcurrentRebuildsPerDatabase);

        // jasperfx#497: thread the SAME resolved cap into the daemon so the intra-projection
        // per-(tenant, shard) rebuild cells draw from one shared per-database budget. The
        // projection-level fan-out below and each projection's tenant cross-product therefore
        // never multiply — total concurrent rebuild cells per database stay <= maxConcurrent.
        daemon.MaxConcurrentRebuildsPerDatabase = maxConcurrent;

        AnsiConsole.MarkupLine(maxConcurrent > 0
            ? $"[grey]Rebuilding with a maximum of {maxConcurrent} concurrent projection(s) per database[/]"
            : "[grey]Rebuilding with unbounded concurrency per database[/]");

        // Concurrent collection: with maxConcurrent > 1 the rebuild lambda runs on
        // multiple threads, so a plain List<Exception>.Add would race/corrupt.
        var errors = new ConcurrentBag<Exception>();

        await RebuildProjectionsWithCapAsync(projectionNames, maxConcurrent, _cancellation.Token,
                async (projectionName, token) =>
                {
                    shardTimeout ??= 5.Minutes();

                    try
                    {
                        var stopwatch = new Stopwatch();
                        stopwatch.Start();
                        await daemon.RebuildProjectionAsync(projectionName, shardTimeout.Value, token).ConfigureAwait(false);
                        AnsiConsole.MarkupLine($"[green]Finished rebuilding {projectionName} in {stopwatch.ElapsedMilliseconds} ms[/]");
                    }
                    catch (Exception e)
                    {
                        AnsiConsole.MarkupLine($"[bold red]Error while rebuilding projection {projectionName} on database '{databaseIdentifier.DatabaseIdentifier}'[/]");
                        AnsiConsole.WriteException(e);
                        AnsiConsole.WriteLine();

                        errors.Add(e);
                    }
                })
            .ConfigureAwait(false);

        await daemon.StopAllAsync().ConfigureAwait(false);

        watcher.Stop();
        await watcherTask.ConfigureAwait(false);

        if (!errors.IsEmpty)
        {
            throw new AggregateException(errors);
        }

        return RebuildStatus.Complete;
    }

    /// <summary>
    /// jasperfx#420 — the per-database rebuild fan-out, capped at <paramref name="maxDegreeOfParallelism"/>
    /// concurrent cells. Extracted so the cap is independently regression-testable: a non-positive value
    /// means unbounded (<see cref="ParallelOptions.MaxDegreeOfParallelism"/> = -1; 0 would throw), and a
    /// positive value guarantees no more than that many invocations of <paramref name="rebuildOne"/> run
    /// at once.
    /// </summary>
    internal static Task RebuildProjectionsWithCapAsync(
        IReadOnlyList<string> projectionNames,
        int maxDegreeOfParallelism,
        CancellationToken token,
        Func<string, CancellationToken, Task> rebuildOne)
    {
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = token,
            MaxDegreeOfParallelism = maxDegreeOfParallelism > 0 ? maxDegreeOfParallelism : -1
        };

        return Parallel.ForEachAsync(projectionNames, parallelOptions,
            async (projectionName, ct) => await rebuildOne(projectionName, ct).ConfigureAwait(false));
    }

    public async Task StartShardsAsync(EventStoreDatabaseIdentifier databaseIdentifier, string[] projectionNames)
    {
        if (!_stores.TryFind(databaseIdentifier.SubjectUri, out var store))
        {
            throw new ArgumentOutOfRangeException(nameof(databaseIdentifier));
        }

        projectionNames = await WithoutHeldAsync(store, projectionNames, AnsiConsole.Console, _cancellation.Token)
            .ConfigureAwait(false);

        using var daemon = await store.BuildProjectionDaemonAsync(databaseIdentifier.DatabaseIdentifier);
        var watcher = new DaemonWatcher(databaseIdentifier.SubjectUri, databaseIdentifier.DatabaseIdentifier, _statusGrid.Value);

        daemon.Tracker.Subscribe(watcher);

        foreach (var projectionName in projectionNames)
        {
            try
            {
                await daemon.StartAgentAsync(projectionName, _cancellation.Token).ConfigureAwait(false);
            }
            catch (ShardStartException e) when (e.WasReportedByDaemon)
            {
                // jasperfx#1321: stopped on purpose, which says nothing about the other projections
                AnsiConsole.MarkupLine($"[yellow]{e.Message.EscapeMarkup()}[/]");
            }
        }
    }

    public Task WaitForExitAsync()
    {
        return _completion.Task;
    }

    public async Task AdvanceHighWaterMarkToLatestAsync(ProjectionSelection selection, CancellationToken none)
    {
        if (!_stores.TryFind(selection.Storage.SubjectUri, out var store))
        {
            store = _host.Services.GetServices<IEventStore>()
                .FirstOrDefault(x => x.Subject == selection.Storage.SubjectUri);
        }

        if (store == null)
        {
            throw new ArgumentOutOfRangeException(nameof(selection),
                $"No IEventStore in this application has the subject '{selection.Storage.SubjectUri}'");
        }

        var results = await AdvanceHighWaterMarksAsync(store, selection, none).ConfigureAwait(false);
        foreach (var result in results)
        {
            AnsiConsole.MarkupLine(DescribeAdvance(result).EscapeMarkup());
        }
    }

    /// <summary>
    ///     jasperfx#1210: what the <c>--advance</c> flag reports for one high water mark
    /// </summary>
    internal static string DescribeAdvance(HighWaterMarkAdvance advance)
    {
        var mark = advance.TenantId == null
            ? $"High water mark of database '{advance.DatabaseIdentifier}'"
            : $"High water mark of tenant '{advance.TenantId}' in database '{advance.DatabaseIdentifier}'";

        return advance.Outcome switch
        {
            HighWaterAdvanceOutcome.Advanced =>
                $"{mark} advanced from {advance.PreviousMark} to {advance.NewMark}, skipping {advance.SkippedSequenceCount} sequence number(s) with no committed event",
            HighWaterAdvanceOutcome.AlreadyAtCeiling =>
                $"{mark} is already at the latest committed sequence ({advance.PreviousMark})",
            _ => $"{mark} was not advanced: it moved to {advance.PreviousMark} while being advanced"
        };
    }

    /// <summary>
    ///     jasperfx#1031: advance every mark of every database the selection names, through the store-agnostic
    ///     <see cref="IEventStore.AdvanceHighWaterMarkToLatestAsync" />. A null tenant, so a database that keeps
    ///     one mark per tenant has every tenant's advanced — which is what selecting a whole database asks for.
    /// </summary>
    internal static async Task<IReadOnlyList<HighWaterMarkAdvance>> AdvanceHighWaterMarksAsync(IEventStore store,
        ProjectionSelection selection, CancellationToken token)
    {
        var databases = await store.AllDatabases().ConfigureAwait(false);
        var selected = databases
            .Where(db => selection.DatabaseIdentifiers.Any(id => id.Equals(db.Identifier, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        // A selection that resolves to nothing must not read as done: AllDatabases() defaults to an empty list
        // for a store that has not implemented it, and an operator action that silently did nothing is worse
        // than one that refuses.
        var missing = selection.DatabaseIdentifiers
            .Where(id => !selected.Any(db => db.Identifier.Equals(id, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"Cannot advance the high water mark for database(s) {string.Join(", ", missing.Select(x => $"'{x}'"))}: " +
                $"the event store '{store.Subject}' does not list them in IEventStore.AllDatabases()");
        }

        var results = new List<HighWaterMarkAdvance>();
        foreach (var database in selected)
        {
            results.AddRange(await store.AdvanceHighWaterMarkToLatestAsync(database, null, null, token)
                .ConfigureAwait(false));
        }

        return results;
    }
}
