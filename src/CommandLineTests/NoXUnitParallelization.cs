using Xunit;

[assembly: CollectionBehavior(CollectionBehavior.CollectionPerAssembly)]

/// <summary>
/// The tests that swap the process-wide AnsiConsole.Console, Console.Out or Console.Error. Every other test class shares the one
/// per-assembly collection, which used to run beside this one, so a swap could land between `describe --file`'s
/// AnsiConsole.Record() and its export (exit 1), and other tests' output leaked into a swapped-in writer (jasperfx#1435).
/// This collection now runs with nothing beside it.
/// </summary>
[CollectionDefinition("SetConsoleOutput", DisableParallelization = true)]
public class SetConsoleOutputCollection;
