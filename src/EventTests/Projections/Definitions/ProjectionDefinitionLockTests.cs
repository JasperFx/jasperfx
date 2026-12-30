using System.Text;
using JasperFx.Events;
using JasperFx.Events.Projections.Definitions;
using NSubstitute;
using Shouldly;

namespace EventTests.Projections.Definitions;

// jasperfx#1575: the lock file. Stable, diff-friendly JSON, and the check of a build against it.
public class ProjectionDefinitionLockTests
{
    private const string Main = "marten://main";

    private static ProjectionDefinition orders(Action<Dictionary<string, string>>? change = null, uint version = 2)
    {
        var components = new Dictionary<string, string>
        {
            ["kind"] = "SingleStreamProjection",
            ["document.member:Lines"] = "System.Collections.Generic.List<App.Line>",
            ["document.member:Total"] = "decimal",
            ["event:App.OrderShipped"] = "Apply",
            ["code:App.Order:Apply(OrderShipped)"] = "bbbbbbbbbbbbbbbb"
        };

        change?.Invoke(components);

        return new ProjectionDefinition("orders", version, 1, ProjectionCodeVisibility.Visible, [], components);
    }

    private static ProjectionDefinition legacy() => new("legacy", 1, 0, ProjectionCodeVisibility.NotVisible,
        ["App.LegacyProjection is not an aggregation or event projection the source generator hashes"],
        new Dictionary<string, string> { ["kind"] = "EventProjection", ["lifecycle"] = "Async" });

    private static ProjectionDefinitionLock lockOf(params ProjectionDefinition[] definitions)
    {
        return new ProjectionDefinitionLock(definitions.Select(x => new ProjectionDefinitionLock.Entry(Main, x)));
    }

    [Fact]
    public void the_file_is_pinned()
    {
        // Keys in ordinal order, one component per line, two spaces, line feeds, a line feed at the end. Type
        // names are written as they are: no \u003C for an angle bracket.
        lockOf(orders(), legacy()).ToJson().ShouldBe(
            """
            {
              "format": 1,
              "projections": [
                {
                  "store": "marten://main",
                  "name": "legacy",
                  "version": 1,
                  "scheme": 0,
                  "code": "not visible",
                  "codeNotes": [
                    "App.LegacyProjection is not an aggregation or event projection the source generator hashes"
                  ],
                  "components": {
                    "kind": "EventProjection",
                    "lifecycle": "Async"
                  }
                },
                {
                  "store": "marten://main",
                  "name": "orders",
                  "version": 2,
                  "scheme": 1,
                  "code": "visible",
                  "components": {
                    "code:App.Order:Apply(OrderShipped)": "bbbbbbbbbbbbbbbb",
                    "document.member:Lines": "System.Collections.Generic.List<App.Line>",
                    "document.member:Total": "decimal",
                    "event:App.OrderShipped": "Apply",
                    "kind": "SingleStreamProjection"
                  }
                }
              ]
            }

            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void the_file_does_not_depend_on_the_order_things_were_added_in()
    {
        var reversed = new ProjectionDefinition("orders", 2, 1, ProjectionCodeVisibility.Visible, [],
            orders().Components.Reverse());

        lockOf(reversed, legacy()).ToJson().ShouldBe(lockOf(legacy(), orders()).ToJson());
    }

    [Fact]
    public void round_trip()
    {
        var composite = new ProjectionDefinition("reporting", 4, 1, ProjectionCodeVisibility.Partial,
            ["App.Base was not seen by the source generator (Shared was built without JasperFx.Events.SourceGenerator, or the type is not C#)"],
            new Dictionary<string, string> { ["kind"] = "CompositeProjection", ["composite.stage:1"] = "legacy,orders" },
            [orders(), legacy()]);

        var written = lockOf(orders(), legacy(), composite);
        var read = ProjectionDefinitionLock.Parse(written.ToJson());

        read.Entries.ShouldBe(written.Entries);
        read.ToJson().ShouldBe(written.ToJson());
        read.Entries.Single(x => x.Definition.Name == "reporting").Definition.Members.Count.ShouldBe(2);
    }

    [Fact]
    public void a_definition_round_trips_by_itself_for_a_store_to_keep()
    {
        var json = orders().ToJson();

        json.ShouldNotContain("\r");
        json.ShouldNotEndWith("\n");
        json.ShouldNotContain("\"store\"");
        ProjectionDefinition.FromJson(json).ShouldBe(orders());
        ProjectionDefinition.FromJson(legacy().ToJson()).ShouldBe(legacy());
    }

    [Fact]
    public void written_to_disk_as_utf8_without_a_byte_order_mark()
    {
        var directory = Path.Combine(Path.GetTempPath(), "jfx-lock-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "nested", ProjectionDefinitionLock.DefaultFileName);

        try
        {
            lockOf(orders()).WriteTo(path);

            var bytes = File.ReadAllBytes(path);
            bytes[0].ShouldBe((byte)'{');
            Encoding.UTF8.GetString(bytes).ShouldBe(lockOf(orders()).ToJson());

            ProjectionDefinitionLock.ReadFrom(path).Entries.Single().Definition.ShouldBe(orders());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void a_missing_file_says_how_to_write_one()
    {
        var ex = Should.Throw<FileNotFoundException>(() => ProjectionDefinitionLock.ReadFrom("nowhere/projections.lock.json"));

        ex.Message.ShouldContain("projections definitions --write nowhere/projections.lock.json");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"format\": 1}")]
    [InlineData("{\"format\": 1, \"projections\": [{\"version\": 1}]}")]
    [InlineData("{\"format\": 1, \"projections\": [{\"name\": \"a\"}]}")]
    [InlineData("{\"format\": 1, \"projections\": [{\"name\": \"a\", \"version\": 1, \"code\": \"maybe\"}]}")]
    public void text_that_is_not_a_lock_file(string json)
    {
        Should.Throw<FormatException>(() => ProjectionDefinitionLock.Parse(json));
    }

    [Fact]
    public void a_file_of_a_later_format_is_refused()
    {
        var ex = Should.Throw<FormatException>(() => ProjectionDefinitionLock.Parse("{\"format\": 2, \"projections\": []}"));

        ex.Message.ShouldContain("format 2");
    }

    [Fact]
    public void the_definitions_of_the_stores_of_an_application()
    {
        var main = Substitute.For<IEventStore>();
        main.Subject.Returns(new Uri("marten://main"));
        main.ProjectionDefinitions().Returns([orders(), legacy()]);

        var other = Substitute.For<IEventStore>();
        other.Subject.Returns(new Uri("marten://other"));
        other.ProjectionDefinitions().Returns([orders(version: 1)]);

        var definitions = ProjectionDefinitionLock.For(other, main);

        definitions.Entries.Select(x => $"{x.Store} {x.Definition.Name}").ShouldBe([
            $"{new Uri("marten://main")} legacy", $"{new Uri("marten://main")} orders", $"{new Uri("marten://other")} orders"
        ]);
    }

    // ---- The check ----

    [Fact]
    public void a_build_that_matches_the_lock_file()
    {
        var check = lockOf(orders(), legacy()).CheckAgainst(lockOf(legacy(), orders()));

        check.HasDifferences.ShouldBeFalse();
        check.Fails().ShouldBeFalse();
        check.WorstAnswer.ShouldBe(ProjectionChangeAnswer.Nothing);
        check.Results.Count.ShouldBe(2);
        check.Describe().ShouldBe(
            "2 projection definition(s) match the lock file.\n" + ProjectionDefinitionComparison.BlindSpots + "\n");
    }

    [Fact]
    public void a_changed_handler_fails_the_check_and_says_what_it_needs()
    {
        var check = lockOf(orders(x => x["code:App.Order:Apply(OrderShipped)"] = "1111111111111111"), legacy())
            .CheckAgainst(lockOf(orders(), legacy()));

        check.HasDifferences.ShouldBeTrue();
        check.Fails().ShouldBeTrue();
        check.WorstAnswer.ShouldBe(ProjectionChangeAnswer.Refold);
        check.Differences.Single().Comparison.Name.ShouldBe("orders");

        check.Describe().ShouldBe(
            """
            1 of 2 projection definition(s) differ from the lock file.

            orders (version 2): Re-fold
              changed  code:App.Order:Apply(OrderShipped): bbbbbbbbbbbbbbbb -> 1111111111111111
              Re-fold if behaviour changed: code:App.Order:Apply(OrderShipped) changed and the structure is the same. The check cannot tell a refactor from a change in behaviour, and a rename trips it too.
              Recommendation: A new version or a rebuild, unless the change gives the same documents for the same events.

            Most needed: Re-fold.

            """.ReplaceLineEndings("\n") + ProjectionDefinitionComparison.BlindSpots + "\n");
    }

    [Fact]
    public void what_fails_the_check_can_be_relaxed()
    {
        var nothing = lockOf(orders(x => x["lifecycle"] = "Inline")).CheckAgainst(lockOf(orders()));
        nothing.Fails(ProjectionCheckFailOn.Any).ShouldBeTrue();
        nothing.Fails(ProjectionCheckFailOn.Refold).ShouldBeFalse();
        nothing.Fails(ProjectionCheckFailOn.NewVersion).ShouldBeFalse();

        var backfill = lockOf(orders(x => x["document.member:Carrier"] = "string")).CheckAgainst(lockOf(orders()));
        backfill.Fails(ProjectionCheckFailOn.Refold).ShouldBeFalse();

        var refold = lockOf(orders(x => x.Remove("document.member:Total"))).CheckAgainst(lockOf(orders()));
        refold.Fails(ProjectionCheckFailOn.Refold).ShouldBeTrue();
        refold.Fails(ProjectionCheckFailOn.NewVersion).ShouldBeFalse();

        var newVersion = lockOf(orders(x => x["document.member:Total"] = "int")).CheckAgainst(lockOf(orders()));
        newVersion.Fails(ProjectionCheckFailOn.NewVersion).ShouldBeTrue();
    }

    [Fact]
    public void a_declared_version_bump_is_a_difference_until_the_lock_file_is_written_again()
    {
        var check = lockOf(orders(version: 3)).CheckAgainst(lockOf(orders()));

        check.Fails().ShouldBeTrue();
        check.WorstAnswer.ShouldBe(ProjectionChangeAnswer.NewVersion);
        check.Describe().ShouldContain("New version, already declared: 2 -> 3.");
    }

    [Fact]
    public void a_projection_new_to_the_build_and_one_gone_from_it()
    {
        var check = lockOf(orders()).CheckAgainst(lockOf(legacy()));

        check.Fails().ShouldBeTrue();
        check.Fails(ProjectionCheckFailOn.Refold).ShouldBeFalse();
        check.Results.Select(x => $"{x.Comparison.Name}: {x.Comparison.Status}").ShouldBe(["legacy: Removed", "orders: Added"]);
        check.Describe().ShouldContain("legacy (version 1): removed");
        check.Describe().ShouldContain("orders (version 2): new projection");
    }

    [Fact]
    public void the_same_name_in_two_stores_is_two_projections()
    {
        var build = new ProjectionDefinitionLock([
            new(Main, orders()), new("marten://other", orders(x => x["document.member:Total"] = "int"))
        ]);

        var recorded = new ProjectionDefinitionLock([new(Main, orders()), new("marten://other", orders())]);

        var check = build.CheckAgainst(recorded);

        check.Differences.Single().Store.ShouldBe("marten://other");
        check.Describe().ShouldContain("[marten://other] orders (version 2): New version");
    }

    [Fact]
    public void two_versions_registered_side_by_side_are_checked_by_the_highest()
    {
        // Blue/green: the build registers version 2 and 3 of one projection
        var check = lockOf(orders(), orders(version: 3)).CheckAgainst(lockOf(orders(version: 3), orders()));

        check.HasDifferences.ShouldBeFalse();
        check.Results.Single().Comparison.After!.Version.ShouldBe(3u);
    }

    [Fact]
    public void code_that_is_no_longer_visible_is_a_difference_and_not_a_silent_pass()
    {
        var hidden = new ProjectionDefinition("orders", 2, 0, ProjectionCodeVisibility.NotVisible,
            ["the handlers on App.Order were not seen by the source generator"],
            orders().Components.Where(x => !DefinitionKeys.IsCode(x.Key)));

        var check = lockOf(hidden).CheckAgainst(lockOf(orders()));

        check.Fails().ShouldBeTrue();
        check.Describe().ShouldContain("Note: Code not compared: the definition now has no code hashes.");
    }
}

// marten#6006: the rules for what a store keeps per projection and version, with no storage
public class StoredProjectionDefinitionTests
{
    private static ProjectionDefinition orders(string hash) => new("orders", 1, 1, ProjectionCodeVisibility.Visible, [],
        new Dictionary<string, string>
        {
            ["kind"] = "SingleStreamProjection",
            ["code:App.Order:Apply(OrderShipped)"] = hash
        });

    private static readonly ProjectionDefinition a = orders("aaaaaaaaaaaaaaaa");
    private static readonly ProjectionDefinition b = orders("bbbbbbbbbbbbbbbb");
    private static readonly ProjectionDefinition c = orders("cccccccccccccccc");

    [Fact]
    public void first_seen_records_the_running_definition_as_clean()
    {
        var evaluation = StoredProjectionDefinition.Evaluate(null, a);

        evaluation.Finding.ShouldBe(ProjectionDefinitionFinding.FirstSeen);
        evaluation.AgainstClean.ShouldBeNull();
        evaluation.ToStore!.Clean.ShouldBe(a);
        evaluation.ToStore.Current.ShouldBe(a);
        evaluation.ToStore.IsMixed.ShouldBeFalse();
        evaluation.ToStore.History.ShouldBeEmpty();
    }

    [Fact]
    public void the_same_definition_writes_nothing()
    {
        var evaluation = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(a, a), orders("aaaaaaaaaaaaaaaa"));

        evaluation.Finding.ShouldBe(ProjectionDefinitionFinding.Unchanged);
        evaluation.ToStore.ShouldBeNull();
        evaluation.AgainstClean.ShouldBeNull();
    }

    [Fact]
    public void a_changed_definition_makes_the_documents_mixed()
    {
        var evaluation = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(a, a), b);

        evaluation.Finding.ShouldBe(ProjectionDefinitionFinding.Changed);
        evaluation.AgainstClean!.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        evaluation.ToStore!.Clean.ShouldBe(a);
        evaluation.ToStore.Current.ShouldBe(b);
        evaluation.ToStore.IsMixed.ShouldBeTrue();
        evaluation.ToStore.History.ShouldBe([a]);
    }

    [Fact]
    public void mixed_stays_mixed_at_every_start_until_it_is_accepted()
    {
        var mixed = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(a, a), b).ToStore!;

        var again = StoredProjectionDefinition.Evaluate(mixed, b);
        again.Finding.ShouldBe(ProjectionDefinitionFinding.StillMixed);
        again.ToStore.ShouldBeNull();
        again.AgainstClean!.Answer.ShouldBe(ProjectionChangeAnswer.Refold);

        // A finished rebuild, or an explicit accept
        var accepted = mixed.Accept();
        accepted.IsMixed.ShouldBeFalse();
        accepted.Clean.ShouldBe(b);
        accepted.History.ShouldBe([a]);

        StoredProjectionDefinition.Evaluate(accepted, b).Finding.ShouldBe(ProjectionDefinitionFinding.Unchanged);
    }

    [Fact]
    public void a_second_change_is_compared_with_the_clean_definition_and_not_with_the_last_one()
    {
        var mixed = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(a, a), b).ToStore!;

        var evaluation = StoredProjectionDefinition.Evaluate(mixed, c);

        evaluation.Finding.ShouldBe(ProjectionDefinitionFinding.Changed);
        evaluation.AgainstClean!.Before.ShouldBe(a);
        evaluation.ToStore!.Clean.ShouldBe(a);
        evaluation.ToStore.Current.ShouldBe(c);
        evaluation.ToStore.History.ShouldBe([a, b]);
    }

    [Fact]
    public void a_node_running_a_definition_another_node_has_replaced_is_detected_and_nothing_is_written()
    {
        // The rolling-deployment guard of the first slice: detect and report, refuse nothing
        var afterNewNode = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(a, a), b).ToStore!;

        var oldNode = StoredProjectionDefinition.Evaluate(afterNewNode, a);

        oldNode.Finding.ShouldBe(ProjectionDefinitionFinding.Superseded);
        oldNode.ToStore.ShouldBeNull();
        oldNode.AgainstClean!.IsSame.ShouldBeTrue();
    }

    [Fact]
    public void the_history_keeps_the_last_twenty()
    {
        var stored = new StoredProjectionDefinition(a, a);
        for (var i = 0; i < 30; i++)
        {
            stored = StoredProjectionDefinition.Evaluate(stored, orders(i.ToString("x16"))).ToStore!;
        }

        stored.History.Count.ShouldBe(StoredProjectionDefinition.MaxHistory);
        stored.History[^1].ShouldBe(orders(28.ToString("x16")));
        stored.Clean.ShouldBe(a);
    }

    [Fact]
    public void the_state_round_trips_through_three_columns_of_json()
    {
        var stored = StoredProjectionDefinition.Evaluate(
            StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(a, a), b).ToStore!, c).ToStore!;

        var read = StoredProjectionDefinition.FromJson(stored.Clean.ToJson(), stored.Current.ToJson(), stored.HistoryToJson());

        read.Clean.ShouldBe(a);
        read.Current.ShouldBe(c);
        read.History.ShouldBe([a, b]);
        read.IsMixed.ShouldBeTrue();

        StoredProjectionDefinition.FromJson(a.ToJson(), a.ToJson(), null).History.ShouldBeEmpty();
    }
}
