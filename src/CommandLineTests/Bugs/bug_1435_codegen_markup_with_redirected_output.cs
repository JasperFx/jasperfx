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

        // What a redirected stdout looks like to Spectre: a writer that is not a terminal
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new AnsiConsoleOutput(theOutput)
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

    private static void shouldBePlainText(string output)
    {
        output.ShouldNotContain("[green]");
        output.ShouldNotContain("[red]");
        output.ShouldNotContain("[/]");
        output.ShouldNotContain("\u001b[", Case.Sensitive, "no ANSI escape codes in redirected output");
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

        var output = theOutput.ToString();
        output.ShouldContain("Success!");
        shouldBePlainText(output);
    }

    [Fact]
    public void codegen_without_any_code_file_collection_says_so_as_plain_text()
    {
        using var host = Host.CreateDefaultBuilder().Build();

        new GenerateCodeCommand().Execute(inputFor(host, CodeAction.test)).ShouldBeFalse();

        var output = theOutput.ToString();
        output.ShouldContain($"No registered {nameof(ICodeFileCollection)} services were detected, aborting.");
        shouldBePlainText(output);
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

        var output = theOutput.ToString();
        output.ShouldContain("'codegen test' does not support --language fsharp");
        shouldBePlainText(output);
    }
}
