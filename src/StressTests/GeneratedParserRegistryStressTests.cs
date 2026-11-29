using JasperFx.CommandLine;
using JasperFx.CommandLine.Parsing;
using Shouldly;

namespace StressTests;

// jasperfx#1303. JasperFx.SourceGenerator emits a [ModuleInitializer] into every assembly with command
// inputs, and each one calls GeneratedParserRegistry.Register. Two such assemblies loading on different
// threads register concurrently, and an exception thrown out of a module initializer is cached by the
// runtime for the life of the process: every later touch of that assembly rethrows it as a
// TypeInitializationException for '<Module>'. So Register has to be safe from any thread.
public class GeneratedParserRegistryStressTests : IDisposable
{
    private const int Threads = 16;
    private const int ParsersPerThread = 32;
    private const int Rounds = 200;

    // 24 x 24 closed generics: more distinct input types than the 512 a round registers.
    private static readonly Type[] Arguments =
    [
        typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort), typeof(int),
        typeof(uint), typeof(long), typeof(ulong), typeof(float), typeof(double), typeof(decimal),
        typeof(char), typeof(string), typeof(object), typeof(Guid), typeof(DateTime), typeof(DateTimeOffset),
        typeof(TimeSpan), typeof(DateOnly), typeof(TimeOnly), typeof(Uri), typeof(Version), typeof(Type)
    ];

    private static readonly Type[] InputTypes = Arguments
        .SelectMany(first => Arguments.Select(second => typeof(FakeInput<,>).MakeGenericType(first, second)))
        .Take(Threads * ParsersPerThread)
        .ToArray();

    public GeneratedParserRegistryStressTests()
    {
        GeneratedParserRegistry.Clear();
    }

    public void Dispose()
    {
        GeneratedParserRegistry.Clear();
    }

    [Fact]
    public void concurrent_registration_neither_throws_nor_loses_a_parser()
    {
        InputTypes.Distinct().Count().ShouldBe(Threads * ParsersPerThread);

        // Every round runs before anything is asserted, and the failure names each way a round went
        // wrong with how often: an unsynchronised registry mostly just loses parsers, and only some
        // rounds throw the exception that poisons a module initializer.
        var problems = new Dictionary<string, int>();

        void record(string problem)
        {
            problems[problem] = problems.GetValueOrDefault(problem) + 1;
        }

        for (var round = 0; round < Rounds; round++)
        {
            GeneratedParserRegistry.Clear();

            var parsers = InputTypes.Select(type => new FakeParser(type)).ToArray();

            var failures = inParallel(Threads, thread =>
            {
                for (var i = 0; i < ParsersPerThread; i++)
                {
                    GeneratedParserRegistry.Register(parsers[thread * ParsersPerThread + i]);
                }
            });

            foreach (var failure in failures)
            {
                record($"Register threw {failure.GetType().Name}: {failure.Message}");
            }

            foreach (var parser in parsers)
            {
                if (!GeneratedParserRegistry.HasParser(parser.InputType))
                {
                    record("HasParser was false for a registered parser");
                }

                if (!ReferenceEquals(GeneratedParserRegistry.TryGetHandlers(parser.InputType), parser.Handlers))
                {
                    record("TryGetHandlers did not return the registered parser's handlers");
                }
            }
        }

        problems.Select(pair => $"{pair.Value} x {pair.Key}").ShouldBeEmpty();
    }

    [Fact]
    public void readers_are_safe_beside_concurrent_registration()
    {
        for (var round = 0; round < Rounds; round++)
        {
            GeneratedParserRegistry.Clear();

            var parsers = InputTypes.Select(type => new FakeParser(type)).ToArray();

            // Even threads register a slice each, odd threads read every type while they do. A read
            // either misses or sees a whole parser; it never throws.
            var failures = inParallel(Threads, thread =>
            {
                if (thread % 2 == 0)
                {
                    for (var i = 0; i < ParsersPerThread; i++)
                    {
                        GeneratedParserRegistry.Register(parsers[thread * ParsersPerThread + i]);
                    }

                    return;
                }

                foreach (var parser in parsers)
                {
                    var handlers = GeneratedParserRegistry.TryGetHandlers(parser.InputType);
                    if (handlers != null && !ReferenceEquals(handlers, parser.Handlers))
                    {
                        throw new InvalidOperationException($"Wrong parser for {parser.InputType}");
                    }

                    GeneratedParserRegistry.HasParser(parser.InputType);
                }
            });

            failures.ShouldBeEmpty($"round {round}");

            for (var thread = 0; thread < Threads; thread += 2)
            {
                for (var i = 0; i < ParsersPerThread; i++)
                {
                    var parser = parsers[thread * ParsersPerThread + i];
                    GeneratedParserRegistry.TryGetHandlers(parser.InputType)
                        .ShouldBeSameAs(parser.Handlers, $"round {round}: wrong parser for {parser.InputType}");
                }
            }
        }
    }

    [Fact]
    public void the_last_registration_for_a_type_wins()
    {
        var type = InputTypes[0];
        var first = new FakeParser(type);
        var second = new FakeParser(type);

        GeneratedParserRegistry.Register(first);
        GeneratedParserRegistry.Register(second);

        GeneratedParserRegistry.TryGetHandlers(type).ShouldBeSameAs(second.Handlers);
    }

    [Fact]
    public void concurrent_registrations_of_one_type_leave_one_of_them()
    {
        var type = InputTypes[0];

        for (var round = 0; round < Rounds; round++)
        {
            GeneratedParserRegistry.Clear();

            var parsers = Enumerable.Range(0, Threads).Select(_ => new FakeParser(type)).ToArray();

            inParallel(Threads, thread => GeneratedParserRegistry.Register(parsers[thread]))
                .ShouldBeEmpty($"round {round}");

            var handlers = GeneratedParserRegistry.TryGetHandlers(type);
            parsers.ShouldContain(parser => ReferenceEquals(parser.Handlers, handlers), $"round {round}");
        }
    }

    [Fact]
    public void clear_is_safe_beside_concurrent_registration()
    {
        for (var round = 0; round < Rounds; round++)
        {
            var parsers = InputTypes.Select(type => new FakeParser(type)).ToArray();

            // The last thread clears over and over while the others register. Which parsers survive is
            // down to the interleaving; that nothing throws, and that the registry still works, is not.
            var failures = inParallel(Threads, thread =>
            {
                for (var i = 0; i < ParsersPerThread; i++)
                {
                    if (thread == Threads - 1)
                    {
                        GeneratedParserRegistry.Clear();
                    }
                    else
                    {
                        GeneratedParserRegistry.Register(parsers[thread * ParsersPerThread + i]);
                    }
                }
            });

            failures.ShouldBeEmpty($"round {round}");

            foreach (var parser in parsers)
            {
                var handlers = GeneratedParserRegistry.TryGetHandlers(parser.InputType);
                if (handlers != null)
                {
                    handlers.ShouldBeSameAs(parser.Handlers);
                }
            }

            GeneratedParserRegistry.Clear();
            foreach (var parser in parsers)
            {
                GeneratedParserRegistry.HasParser(parser.InputType).ShouldBeFalse($"round {round}");
            }

            GeneratedParserRegistry.Register(parsers[0]);
            GeneratedParserRegistry.HasParser(parsers[0].InputType).ShouldBeTrue($"round {round}");
        }
    }

    // Dedicated threads, all released by one barrier, so every round really is a race rather than
    // whatever the thread pool gets round to. Returns what each thread threw.
    private static IReadOnlyList<Exception> inParallel(int threads, Action<int> action)
    {
        var failures = new List<Exception>();
        using var barrier = new Barrier(threads);

        var running = Enumerable.Range(0, threads).Select(thread => new Thread(() =>
        {
            try
            {
                barrier.SignalAndWait();
                action(thread);
            }
            catch (Exception e)
            {
                lock (failures)
                {
                    failures.Add(e);
                }
            }
        }) { IsBackground = true }).ToArray();

        foreach (var thread in running)
        {
            thread.Start();
        }

        foreach (var thread in running)
        {
            thread.Join();
        }

        return failures;
    }

    private sealed class FakeInput<TFirst, TSecond>;

    private sealed class FakeParser(Type inputType) : IGeneratedInputParser
    {
        // One list per parser, handed back as is, so a lookup can be checked by reference.
        public List<ITokenHandler> Handlers { get; } = new();

        public Type InputType { get; } = inputType;

        public List<ITokenHandler> BuildHandlers()
        {
            return Handlers;
        }
    }
}
