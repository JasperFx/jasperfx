using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Commands;
using JasperFx.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Spectre.Console;

namespace CommandLineTests.Bugs;

/// <summary>
/// jasperfx#1435: `codegen test > file` wrote "[green]Success![/]" literally, because the command wrote its markup with
/// AnsiConsole.Write(string), which prints text as it is. Written to a redirected (non-terminal) output, the markup is now
/// rendered as plain text.
/// </summary>
[Collection("SetConsoleOutput")]
public class bug_1435_codegen_markup_with_redirected_output : IDisposable
{
    private readonly StringWriter theOutput = new();
    private readonly IAnsiConsole theOriginalAnsiConsole;
    private readonly bool theOriginalWithinCodegenCommand;

    public bug_1435_codegen_markup_with_redirected_output()
    {
        theOriginalAnsiConsole = AnsiConsole.Console;
        theOriginalWithinCodegenCommand = DynamicCodeBuilder.WithinCodegenCommand;

        useConsole(AnsiSupport.No);
    }

    /// <summary>
    /// What Spectre decides for a redirected stdout on a plain machine is no ANSI (AnsiSupport.No). Said outright rather than
    /// detected: Spectre's detection turns ANSI on under CI (GITHUB_ACTIONS and friends) even for a StringWriter.
    /// </summary>
    private void useConsole(AnsiSupport ansi)
    {
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(theOutput),
            Ansi = ansi,
            ColorSystem = ansi == AnsiSupport.No ? ColorSystemSupport.NoColors : ColorSystemSupport.Standard
        });
    }

    public void Dispose()
    {
        AnsiConsole.Console = theOriginalAnsiConsole;
        DynamicCodeBuilder.WithinCodegenCommand = theOriginalWithinCodegenCommand;
    }

    private static GenerateCodeInput inputFor(IHost host, CodeAction action)
    {
        return new GenerateCodeInput
        {
            Action = action,
            HostBuilder = new PreBuiltHostBuilder(host)
        };
    }

    /// <summary>
    /// The one line of output that carries <paramref name="text"/>. AnsiConsole.Console is static and tests outside this collection
    /// may write to it while these run, so each test looks at its own line rather than at everything written.
    /// </summary>
    private string lineWith(string text)
    {
        var lines = theOutput.ToString().Split('\n').Where(x => x.Contains(text)).ToArray();
        lines.Length.ShouldBe(1, $"one line saying '{text}' in:\n{theOutput}");
        return lines[0].TrimEnd('\r');
    }

    /// <summary>The line is exactly the message: no markup tags, no ANSI escape codes.</summary>
    private void shouldBePlainText(string message)
    {
        lineWith(message).ShouldBe(message);
    }

    [Fact]
    public void codegen_test_writes_success_as_plain_text()
    {
        var collection = Substitute.For<ICodeFileCollection>();
        collection.Rules.Returns(new GenerationRules("Internal.Generated"));
        collection.BuildFiles().Returns(Array.Empty<ICodeFile>());

        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                services.AddSingleton(collection);
                services.AddSingleton(Substitute.For<IAssemblyGenerator>());
            })
            .Build();

        new GenerateCodeCommand().Execute(inputFor(host, CodeAction.test)).ShouldBeTrue();

        shouldBePlainText("Success!");
    }

    [Fact]
    public void codegen_test_on_a_terminal_renders_the_markup_as_colour()
    {
        useConsole(AnsiSupport.Yes);
        using var host = Host.CreateDefaultBuilder().Build();

        new GenerateCodeCommand().Execute(inputFor(host, CodeAction.test)).ShouldBeFalse();

        var line = lineWith($"No registered {nameof(ICodeFileCollection)} services were detected, aborting.");
        line.ShouldContain("\u001b[", Case.Sensitive, "rendered as colour, not printed as markup");
        line.ShouldNotContain("[red]");
        line.ShouldNotContain("[/]");
    }

    [Fact]
    public void codegen_without_any_code_file_collection_says_so_as_plain_text()
    {
        using var host = Host.CreateDefaultBuilder().Build();

        new GenerateCodeCommand().Execute(inputFor(host, CodeAction.test)).ShouldBeFalse();

        shouldBePlainText($"No registered {nameof(ICodeFileCollection)} services were detected, aborting.");
    }

    [Fact]
    public void codegen_test_with_fsharp_refuses_in_plain_text()
    {
        var collection = Substitute.For<ICodeFileCollection>();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddSingleton(collection))
            .Build();

        var input = inputFor(host, CodeAction.test);
        input.LanguageFlag = CodegenLanguage.fsharp;
        new GenerateCodeCommand().Execute(input).ShouldBeFalse();

        // Long enough that Spectre wraps it at the console's width, so only its start is one line
        var line = lineWith("'codegen test' does not support --language fsharp");
        line.ShouldStartWith("'codegen test' does not support --language fsharp");
        line.ShouldNotContain("[red]");
        line.ShouldNotContain("\u001b[");
    }
}
