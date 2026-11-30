using JasperFx.Events.Projections;
using Shouldly;

namespace StressTests;

// ProjectionExceptions is process-wide static state. A store registers its transient exception types
// while it is being configured, and the async daemon of any store already running in the process asks
// IsExceptionTransient about every failure from its own threads. So a registration can land in the
// middle of a classification, and two stores can register at once.
public class ProjectionExceptionsStressTests
{
    private const int Writers = 8;
    private const int Readers = 8;
    private const int TypesPerWriter = 12;
    private const int Rounds = 18;

    // 12 x 12 x 12 closed generics: a registration cannot be taken back, so every round of the race
    // needs exception types nobody has registered yet.
    private static readonly Type[] Arguments =
    [
        typeof(bool), typeof(byte), typeof(short), typeof(int), typeof(long), typeof(double),
        typeof(decimal), typeof(char), typeof(string), typeof(object), typeof(Guid), typeof(DateTime)
    ];

    private static readonly Type[] ExceptionTypes = (
        from first in Arguments
        from second in Arguments
        from third in Arguments
        select typeof(RacedException<,,>).MakeGenericType(first, second, third)).ToArray();

    [Fact]
    public void registering_beside_classification_neither_throws_nor_loses_a_type()
    {
        ExceptionTypes.Length.ShouldBe(Writers * TypesPerWriter * Rounds);

        var raced = ExceptionTypes.Select(type => new Registration(type)).ToArray();
        foreach (var registration in raced)
        {
            ProjectionExceptions.IsExceptionTransient(registration.Exception)
                .ShouldBeFalse($"{registration.Exception.GetType()} is transient before it was registered");
        }

        ProjectionExceptions.RegisterTransientExceptionType<KnownException>();
        var known = new KnownException();
        var unknown = new UnknownException();

        // Every round runs before anything is asserted, and the failure names each way a round went
        // wrong with how often.
        var problems = new Dictionary<string, int>();

        void record(string problem)
        {
            lock (problems)
            {
                problems[problem] = problems.GetValueOrDefault(problem) + 1;
            }
        }

        for (var round = 0; round < Rounds; round++)
        {
            var batch = raced.Skip(round * Writers * TypesPerWriter).Take(Writers * TypesPerWriter).ToArray();
            var registering = Writers;

            var failures = inParallel(Writers + Readers, thread =>
            {
                if (thread < Writers)
                {
                    try
                    {
                        for (var i = 0; i < TypesPerWriter; i++)
                        {
                            batch[thread * TypesPerWriter + i].Register();
                        }
                    }
                    catch (Exception e)
                    {
                        record($"RegisterTransientExceptionType threw {e.GetType().Name}: {e.Message}");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref registering);
                    }

                    return;
                }

                // Classify for as long as anything is being registered. The unknown exception makes
                // every call walk all the registered types.
                do
                {
                    try
                    {
                        if (ProjectionExceptions.IsExceptionTransient(unknown))
                        {
                            record("An unregistered exception type was classified as transient");
                        }

                        if (!ProjectionExceptions.IsExceptionTransient(known))
                        {
                            record("A type registered before the race was not classified as transient");
                        }
                    }
                    catch (Exception e)
                    {
                        record($"IsExceptionTransient threw {e.GetType().Name}: {e.Message}");
                    }
                } while (Volatile.Read(ref registering) > 0);
            });

            foreach (var failure in failures)
            {
                record($"A thread failed with {failure.GetType().Name}: {failure.Message}");
            }

            foreach (var registration in batch)
            {
                if (!ProjectionExceptions.IsExceptionTransient(registration.Exception))
                {
                    record("A registered type was not classified as transient afterwards");
                }
            }
        }

        // Nothing registered in an earlier round was dropped by a later one
        foreach (var registration in raced)
        {
            if (!ProjectionExceptions.IsExceptionTransient(registration.Exception))
            {
                record("A registered type was no longer transient at the end");
            }
        }

        problems.Select(pair => $"{pair.Value} x {pair.Key}").ShouldBeEmpty();
    }

    [Fact]
    public void registering_one_type_from_many_threads_is_safe()
    {
        var exception = new RepeatedException();
        ProjectionExceptions.IsExceptionTransient(exception).ShouldBeFalse();

        inParallel(Writers + Readers, _ =>
        {
            for (var i = 0; i < 100; i++)
            {
                ProjectionExceptions.RegisterTransientExceptionType<RepeatedException>();
            }
        }).ShouldBeEmpty();

        ProjectionExceptions.IsExceptionTransient(exception).ShouldBeTrue();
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

    // RegisterTransientExceptionType<T> is generic and these types only exist at runtime, so each one
    // gets a delegate over its closed method up front: the race itself is then a plain call.
    private sealed class Registration(Type exceptionType)
    {
        public Exception Exception { get; } = (Exception)Activator.CreateInstance(exceptionType)!;

        public Action Register { get; } = typeof(ProjectionExceptions)
            .GetMethod(nameof(ProjectionExceptions.RegisterTransientExceptionType))!
            .MakeGenericMethod(exceptionType)
            .CreateDelegate<Action>();
    }

    private sealed class RacedException<TFirst, TSecond, TThird> : Exception;

    private sealed class KnownException : Exception;

    private sealed class UnknownException : Exception;

    private sealed class RepeatedException : Exception;
}
