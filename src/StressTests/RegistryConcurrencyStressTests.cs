using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.Events.InMemory;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;

namespace StressTests;

// jasperfx#1413 / jasperfx#1415: registries written after bootstrap, hammered from many threads released together by
// a barrier. The deterministic, gated versions of these races are in EventTests and CoreTests; these are the
// many-round versions, which is why they live here.
public class RegistryConcurrencyStressTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const int Threads = 8;

    // Every thread waits at the barrier, then runs its own work
    private static void together(int threads, Action<int> work)
    {
        using var barrier = new Barrier(threads);
        var failures = new List<Exception>();

        var running = Enumerable.Range(0, threads).Select(i => new Thread(() =>
        {
            try
            {
                barrier.SignalAndWait(Timeout);
                work(i);
            }
            catch (Exception e)
            {
                lock (failures) failures.Add(e);
            }
        })).ToArray();

        foreach (var thread in running) thread.Start();
        foreach (var thread in running) thread.Join(Timeout).ShouldBeTrue();

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    [Fact]
    public void projection_graph_lookups_while_projections_are_added()
    {
        for (var round = 0; round < 20; round++)
        {
            var store = new InMemoryDocumentStore();
            var graph = store.Projections;
            var sources = Enumerable.Range(0, 300).Select(i =>
            {
                var source = Substitute.For<IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>>();
                source.Name.Returns($"P{i}");
                return source;
            }).ToArray();

            var adding = 1;

            together(Threads, i =>
            {
                if (i == 0)
                {
                    foreach (var source in sources) graph.Add(source, ProjectionLifecycle.Async);
                    Volatile.Write(ref adding, 0);
                    return;
                }

                while (Volatile.Read(ref adding) == 1)
                {
                    graph.TryFindAggregate(typeof(Missing), out _).ShouldBeFalse();
                    _ = graph.AllAggregateTypes().ToArray();
                    graph.All.ShouldAllBe(x => x != null);
                }
            });

            graph.All.Count.ShouldBe(sources.Length);
        }
    }

    [Fact]
    public void concurrent_tag_type_registrations_leave_one_entry_per_type()
    {
        for (var round = 0; round < 200; round++)
        {
            var registry = new EventRegistry();
            var seen = new ITagTypeRegistration[Threads][];

            together(Threads, i =>
            {
                seen[i] = (i % 2 == 0
                    ? new[] { registry.RegisterTagType<TagA>(), registry.RegisterTagType<TagB>(), registry.RegisterTagType<TagC>() }
                    : new[] { registry.RegisterTagType<TagC>(), registry.RegisterTagType<TagB>(), registry.RegisterTagType<TagA>() }.Reverse().ToArray());
            });

            registry.TagTypes.Select(x => x.TagType).OrderBy(x => x.Name).ShouldBe([typeof(TagA), typeof(TagB), typeof(TagC)]);

            var expected = new[] { typeof(TagA), typeof(TagB), typeof(TagC) }.Select(x => registry.FindTagType(x)!).ToArray();
            foreach (var registrations in seen) registrations.ShouldBe(expected);
        }
    }

    [Fact]
    public void concurrent_first_mapping_of_an_event_type_yields_one_mapping()
    {
        var eventTypes = new[] { typeof(EventA), typeof(EventB), typeof(EventC) };

        for (var round = 0; round < 500; round++)
        {
            var registry = new EventRegistry();
            var seen = new IEventType[Threads][];

            together(Threads, i => seen[i] = eventTypes.Select(registry.EventMappingFor).ToArray());

            var kept = eventTypes.Select(registry.EventMappingFor).ToArray();
            foreach (var mappings in seen) mappings.ShouldBe(kept);
        }
    }

    [Fact]
    public void concurrent_value_type_registrations_are_never_lost()
    {
        var baseTypes = new[]
        {
            typeof(int), typeof(long), typeof(short), typeof(byte), typeof(string), typeof(Guid), typeof(DateTime),
            typeof(decimal), typeof(double), typeof(float)
        };

        var keys = (from a in baseTypes from b in baseTypes from c in baseTypes
            select typeof(Marker<,,>).MakeGenericType(a, b, c)).ToArray();

        var property = typeof(Wrapped).GetProperty(nameof(Wrapped.Value))!;
        var ctor = typeof(Wrapped).GetConstructor([typeof(Guid)])!;

        for (var round = 0; round < 20; round++)
        {
            var infos = keys.Select(key => new ValueTypeInfo(key, typeof(Guid), property, ctor)).ToArray();

            together(Threads, i =>
            {
                for (var k = i; k < infos.Length; k += Threads) ValueTypeInfo.Register(infos[k]);
            });

            for (var k = 0; k < keys.Length; k++)
            {
                ValueTypeInfo.ForType(keys[k]).ShouldBeSameAs(infos[k]);
            }
        }
    }

    [Fact]
    public void concurrent_first_use_of_the_in_memory_store_builds_one_graph_and_one_database()
    {
        for (var round = 0; round < 300; round++)
        {
            var store = new InMemoryDocumentStore();
            var graphs = new object[Threads];
            var databases = new object[Threads];

            together(Threads, i =>
            {
                var source = Substitute.For<IProjectionSource<IInMemoryDocumentSession, IInMemoryQuerySession>>();
                source.Name.Returns($"P{i}");

                graphs[i] = store.Projections;
                store.Projections.Add(source, ProjectionLifecycle.Async);
                databases[i] = store.Database;
            });

            graphs.ShouldAllBe(x => ReferenceEquals(x, store.Projections));
            databases.ShouldAllBe(x => ReferenceEquals(x, store.Database));

            // A registration made on a graph that lost the race used to vanish with it
            store.Projections.All.Count.ShouldBe(Threads);
        }
    }

    public class Missing;

    public record struct TagA(Guid Value);

    public record struct TagB(Guid Value);

    public record struct TagC(Guid Value);

    public record EventA;

    public record EventB;

    public record EventC;

    public record struct Wrapped(Guid Value);

    // Never read as a value type: only a key no other test will ever look up
    public class Marker<T1, T2, T3>;
}
