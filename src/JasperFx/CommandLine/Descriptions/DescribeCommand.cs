using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.CommandLine.TextualDisplays;
using JasperFx.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Spectre.Console;
using Spectre.Console.Rendering;
using Table = Spectre.Console.Table;
using TableColumn = Spectre.Console.TableColumn;

namespace JasperFx.CommandLine.Descriptions;

[Description("Writes out a description of your running application to either the console or a file")]
public class DescribeCommand : JasperFxAsyncCommand<DescribeInput>
{
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Dev-time `describe` CLI command. Dispatches part.WriteToConsole() on each ISystemPart, which is annotated [RequiresUnreferencedCode] for diagnostic reflection over arbitrary host components. The describe command is dev-time / Roslyn-path tooling, not part of an AOT-published binary.")]
    public override async Task<bool> Execute(DescribeInput input)
    {
        using var host = input.BuildHost();

        var config = host.Services.GetRequiredService<IConfiguration>();
        var configurationPreview = new ConfigurationPreview(config);
        
        var hosting = host.Services.GetRequiredService<IHostEnvironment>();
        var about = new AboutThisAppPart(hosting);

        var builtInDescribers = new ISystemPart[] { about, configurationPreview, new ReferencedAssemblies() };


        var parts =   builtInDescribers
            .Concat(host.Services.GetServices<ISystemPart>())
            .ToArray();

        foreach (var partWithServices in parts.OfType<IRequiresServices>())
        {
            partWithServices.Resolve(host.Services);
        }

        if (input.ListFlag)
        {
            Console.WriteLine("The registered system parts are");
            foreach (var part in parts) Console.WriteLine("* " + part.Title);

            return true;
        }

        if (input.TitleFlag.IsNotEmpty())
        {
            parts = parts.Where(x => x.Title == input.TitleFlag).ToArray();
        }
        else if (input.InteractiveFlag)
        {
            var prompt = new MultiSelectionPrompt<string>()
                .Title("What part(s) of your application do you wish to view?")
                .PageSize(10)
                .AddChoices(parts.Select(x => x.Title));

            var titles = AnsiConsole.Prompt(prompt);

            parts = parts.Where(x => titles.Contains(x.Title)).ToArray();
        }

        if (input.FileFlag.IsNotEmpty())
        {
            AnsiConsole.Record();
        }

        await WriteToConsole(parts);

        if (input.FileFlag.IsNotEmpty())
        {
            await using var stream = new FileStream(input.FileFlag, FileMode.Create, FileAccess.Write);
            var writer = new StreamWriter(stream);

            if (Path.GetExtension(input.FileFlag).Contains("html", StringComparison.InvariantCulture))
            {
                await writer.WriteLineAsync(AnsiConsole.ExportHtml());
            }
            else
            {
                await writer.WriteLineAsync(AnsiConsole.ExportText());
            }
            
            await writer.FlushAsync();
            
            Console.WriteLine("Wrote system description to file " + input.FileFlag);
        }

        return true;
    }
    
    public static async Task WriteToConsole(ISystemPart[] parts)
    {
        foreach (var part in parts)
        {
            var rule = new Rule($"[blue]{part.Title}[/]")
            {
                Justification = Justify.Left
            };

            AnsiConsole.Write(rule);
            AnsiConsole.WriteLine();

            await writePartToConsole(part);

            Console.WriteLine();
            Console.WriteLine();
        }
    }

    // ISystemPart.WriteToConsole is annotated [RequiresUnreferencedCode] for diagnostic reflection over arbitrary host
    // components. A #pragma at the call site silenced only the analyzer, so ILC still reported it in every native image
    // that reaches describe (jasperfx#1417). A plain, non-async method carries the suppression to ILC as well.
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "describe is a diagnostic command. A system part reflects over the host's own components to describe them; what the trimmer removed is missing from the description, never misreported, and the native-image smoke test (SmokeTestAotCli) runs describe to prove it completes.")]
    private static Task writePartToConsole(ISystemPart part) => part.WriteToConsole();
}

public class AboutThisAppPart : SystemPartBase
{
    private readonly IHostEnvironment _host;

    public AboutThisAppPart(IHostEnvironment host) : base("About " + Assembly.GetEntryAssembly()?.GetName().Name ?? "This Application", new Uri("system://environment"))
    {
        _host = host;
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Override of SystemPartBase.WriteToConsole — see base for trim notes.")]
    public override Task WriteToConsole()
    {
        var table = new Table
        {
            Border = new NoTableBorder(),
            ShowHeaders = false
        };

        table.AddColumn(new TableColumn("Name").RightAligned());
        table.AddColumn(new TableColumn("Value"));

        var entryAssembly = Assembly.GetEntryAssembly()!;
        table.AddRow("Entry Assembly: ", entryAssembly.GetName().Name!);
        table.AddRow("Version: ", entryAssembly.GetName().Version!.ToString());
        table.AddRow("Application Name: ", _host.ApplicationName);
        table.AddRow("Environment: ",_host.EnvironmentName);
        table.AddRow("Content Root Path: ", _host.ContentRootPath);
        table.AddRow("AppContext.BaseDirectory: ", AppContext.BaseDirectory);

        AnsiConsole.Write(table);
        
        return Task.CompletedTask;
    }
}

public class ReferencedAssemblies : SystemPartBase
{
    public ReferencedAssemblies() : base("Referenced Assemblies", new Uri("system://assemblies"))
    {
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Override of SystemPartBase.WriteToConsole — also calls Assembly.GetReferencedAssemblies(). Diagnostic-only describe command; trimmed assemblies drop from the output.")]
    public override Task WriteToConsole()
    {
        var description = new TextualDisplay("Referenced Assemblies");
        var table = description.AddTable();
        table.AddColumn("Assembly Name", textAlign:Justify.Left);
        table.AddColumn("Version");

        foreach (var assemblyName in referencedAssemblies())
        {
            table.AddRow(assemblyName.Name!, assemblyName.Version?.ToString() ?? "");
        }

        description.WriteToConsole();

        return Task.CompletedTask;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "Lists assembly names only. An assembly reference the trimmer removed is simply not listed, and a Native AOT image, which does not implement GetReferencedAssemblies(), falls back to the assemblies compiled into it (jasperfx#1141, jasperfx#1417).")]
    private static AssemblyName[] referencedAssemblies()
    {
        try
        {
            return Assembly.GetEntryAssembly()!.GetReferencedAssemblies();
        }
        catch (PlatformNotSupportedException)
        {
            // jasperfx#1141: a Native AOT image does not implement GetReferencedAssemblies() (see
            // GH-742). List the assemblies compiled into the image instead.
            return AppDomain.CurrentDomain.GetAssemblies()
                .Select(x => x.GetName())
                .OrderBy(x => x.Name)
                .ToArray();
        }
    }
}
