using System.Reflection;
using Microsoft.CodeAnalysis;
using Shouldly;

namespace JasperFx.Events.SourceGenerator.Tests;

/// <summary>
///     jasperfx#1341: every JFXEVT diagnostic's help link is its row on the Build Diagnostics page, which ends with
///     the callout naming the AI skill that covers it. A new descriptor needs a helpLinkUri and an anchor on that
///     page, or this fails.
/// </summary>
public class DiagnosticHelpLinkTests
{
    private const string Page = "https://shared-libs.jasperfx.net/codegen/diagnostics";

    public static TheoryData<string, string> Descriptors()
    {
        var data = new TheoryData<string, string>();
        var type = typeof(AggregateEvolverGenerator).Assembly
            .GetType("JasperFx.Events.SourceGenerator.DiagnosticDescriptors", throwOnError: true)!;

        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                     .Where(x => x.FieldType == typeof(DiagnosticDescriptor)))
        {
            var descriptor = (DiagnosticDescriptor)field.GetValue(null)!;
            data.Add(descriptor.Id, descriptor.HelpLinkUri);
        }

        return data;
    }

    [Fact]
    public void found_the_descriptors()
    {
        Descriptors().Count().ShouldBeGreaterThan(10);
    }

    [Theory]
    [MemberData(nameof(Descriptors))]
    public void the_help_link_is_the_diagnostic_row_on_the_build_diagnostics_page(string id, string helpLinkUri)
    {
        helpLinkUri.ShouldBe($"{Page}#{id.ToLowerInvariant()}");
    }

    [Theory]
    [MemberData(nameof(Descriptors))]
    public void the_build_diagnostics_page_has_the_anchor(string id, string helpLinkUri)
    {
        var anchor = id.ToLowerInvariant();
        var markdown = File.ReadAllText(Path.Combine(findRepositoryRoot(), "docs", "codegen", "diagnostics.md"));

        (markdown.Contains($"id=\"{anchor}\"") || markdown.Contains($"{{#{anchor}}}"))
            .ShouldBeTrue($"{id} links to {helpLinkUri}, but docs/codegen/diagnostics.md has no '{anchor}' anchor");
    }

    private static string findRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "jasperfx.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException(
            $"Could not find jasperfx.slnx above {AppContext.BaseDirectory}");
    }
}
