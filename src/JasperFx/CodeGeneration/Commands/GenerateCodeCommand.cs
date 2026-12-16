using JasperFx;
using JasperFx.CodeGeneration.Model;
using JasperFx.CommandLine;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

[assembly: JasperFxAssembly]

namespace JasperFx.CodeGeneration.Commands;

[Description("Utilities for working with JasperFx.CodeGeneration and JasperFx.RuntimeCompiler", Name = "codegen")]
public class GenerateCodeCommand : JasperFxCommand<GenerateCodeInput>
{
    public GenerateCodeCommand()
    {
        Usage("Preview").Arguments();
        Usage("All actions").Arguments(x => x.Action);
    }

    public override bool Execute(GenerateCodeInput input)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;

        using var host = input.BuildHost();

        // When using the old ASP.NET Core Startup.Configure() pattern,
        // code generation participants (like Wolverine.Http endpoints) are
        // registered during host startup, not during Build(). Starting the
        // host ensures Configure() runs and all participants are discovered.
        if (input.StartFlag)
        {
            host.StartAsync().GetAwaiter().GetResult();
        }

        var collections = host.Services.GetServices<ICodeFileCollection>().ToArray();
        if (!collections.Any())
        {
            // jasperfx#1435: MarkupLine, not Write. Write(string) prints its text as it is, so the markup came out literally;
            // MarkupLine renders it, as colour on a terminal and as plain text when the output is redirected
            AnsiConsole.MarkupLine($"[red]No registered {nameof(ICodeFileCollection)} services were detected, aborting.[/]");
            return false;
        }

        var builder = new DynamicCodeBuilder(host.Services, collections)
        {
            ServiceVariableSource = host.Services.GetService<IServiceVariableSource>(),
            Language = input.LanguageFlag
        };

        if (input.LanguageFlag == CodegenLanguage.fsharp && input.Action == CodeAction.test)
        {
            AnsiConsole.MarkupLine(
                "[red]'codegen test' does not support --language fsharp; the test action uses in-memory C# compilation. Use 'write' or 'preview' for F#.[/]");
            return false;
        }

        switch (input.Action)
        {
            case CodeAction.preview:
                var code = input.TypeFlag.IsEmpty()
                    ? builder.GenerateAllCode()
                    : builder.GenerateCodeFor(input.TypeFlag);
                Console.WriteLine(code);
                break;

            case CodeAction.delete:
                builder.DeleteAllGeneratedCode();
                break;

            case CodeAction.write:
                builder.WriteGeneratedCode(file => Console.WriteLine("Wrote generated code file to " + file));
                break;
            
            case CodeAction.test:
                Console.WriteLine("Trying to generate all code and compile, this might take a bit.");
                builder.TryBuildAndCompileAll((a, s) => host.Services.GetRequiredService<IAssemblyGenerator>().Compile(a, s));
                AnsiConsole.MarkupLine("[green]Success![/]");
                break;

            default:
                throw new ArgumentOutOfRangeException();
        }
        
        // This *is* necessary so that this value is still set
        // and the IHost in Wolverine doesn't try to do a bunch of stuff
        DynamicCodeBuilder.WithinCodegenCommand = true;


        return true;
    }
}