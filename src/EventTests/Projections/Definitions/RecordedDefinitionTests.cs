using EventTests.Projections.Definitions.Recorded;
using JasperFx.Events.Projections;
using JasperFx.Events.Projections.Definitions;
using JasperFx.Events.Subscriptions;
using Shouldly;

namespace EventTests.Projections.Definitions;

/// <summary>
/// jasperfx#1575: 3.44 computes a definition differently than the versions before it. The class of the document is
/// hashed, options that only decide how a projection runs are apart from the class, and a composite holds its event types.
/// The files were written by the released versions, from the projections in RecordedProjections.cs.
/// </summary>
public class RecordedDefinitionTests
{
    public static TheoryData<string> Files => ["jasperfx-3.44.0-alpha.2.projections.lock.json", "jasperfx-3.44.0-alpha.3.projections.lock.json"];

    private static ProjectionDefinitionLock recorded(string file)
        => ProjectionDefinitionLock.ReadFrom(Path.Combine(AppContext.BaseDirectory, "Projections", "Definitions", "Recorded", file));

    private static ProjectionDefinitionLock running(params ProjectionBase[] projections)
        => new((projections.Length == 0 ? RecordedProjections.All() : projections)
            .Select(x => new ProjectionDefinitionLock.Entry("main", ProjectionDefinition.For((ISubscriptionSource)x))));

    [Theory]
    [MemberData(nameof(Files))]
    public void a_lock_file_differs_once_and_says_that_it_is_the_format(string file)
    {
        var check = running().CheckAgainst(recorded(file));

        check.Results.Count.ShouldBe(3);
        check.Results.ShouldAllBe(x => x.Comparison.OnlyTheFormatDiffers);
        check.WorstAnswer.ShouldBe(ProjectionChangeAnswer.Unknown);

        // It has to be written again, and it is no change to a projection
        check.Fails().ShouldBeTrue();
        check.Fails(ProjectionCheckFailOn.Refold).ShouldBeFalse();

        var text = check.Describe();
        text.ShouldContain("3 projection definition(s) were recorded by another version of JasperFx.Events, which hashes code differently: Parcel, Ticket, Tracking.");
        text.ShouldNotContain("Recommendation");
        text.ShouldNotContain("code:");

        // Written again, it is the same from then on
        running().CheckAgainst(ProjectionDefinitionLock.Parse(running().ToJson())).HasDifferences.ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void a_change_to_the_structure_is_still_seen(string file)
    {
        var projection = new RecParcelProjection { IncludeArchivedEvents = true };
        projection.AssembleAndAssertValidity();

        var result = running(projection).CheckAgainst(recorded(file)).Results.Single(x => x.Comparison.Name == "Parcel").Comparison;

        result.OnlyTheFormatDiffers.ShouldBeFalse();
        result.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        result.Changes.Single().Key.ShouldBe(DefinitionKeys.IncludeArchived);
        result.Notes.ShouldContain(x => x.StartsWith("Code not compared"));
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void a_stored_definition_is_recorded_anew_and_the_documents_are_no_mix(string file)
    {
        foreach (var definition in running().Entries.Select(x => x.Definition))
        {
            var old = recorded(file).Entries.Single(x => x.Definition.Name == definition.Name).Definition;

            var first = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(old, old), definition);

            first.Finding.ShouldBe(ProjectionDefinitionFinding.Changed);
            first.AgainstClean!.Answer.ShouldBe(ProjectionChangeAnswer.Unknown);
            first.AgainstClean.OnlyTheFormatDiffers.ShouldBeTrue();
            first.ToStore!.IsMixed.ShouldBeFalse();

            // Once
            StoredProjectionDefinition.Evaluate(first.ToStore, definition).ToStore.ShouldBeNull();
            StoredProjectionDefinition.Evaluate(first.ToStore, definition).Finding.ShouldBe(ProjectionDefinitionFinding.Unchanged);

            // A node of the earlier version that still runs isn't a change either
            StoredProjectionDefinition.Evaluate(first.ToStore, old).Finding.ShouldBe(ProjectionDefinitionFinding.Superseded);

            // And the next change is seen
            var changed = new ProjectionDefinition(definition.Name, definition.Version, definition.Scheme, definition.Code,
                definition.CodeNotes, definition.Components.Append(new("filter.includeArchived", "true")), definition.Members);
            StoredProjectionDefinition.Evaluate(first.ToStore, changed).ToStore!.IsMixed.ShouldBeTrue();
        }
    }

    [Theory]
    [MemberData(nameof(Files))]
    public void documents_that_were_a_mix_before_the_upgrade_still_are(string file)
    {
        var old = recorded(file).Entries.Single(x => x.Definition.Name == "Parcel").Definition;
        var key = old.Components.Keys.First(x => x.StartsWith("code:") && x.Contains(":Apply("));
        var clean = new ProjectionDefinition(old.Name, old.Version, old.Scheme, old.Code, old.CodeNotes,
            old.Components.Select(x => x.Key == key ? new(key, "1111111111111111") : x));

        var evaluation = StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(clean, old),
            running().Entries.Single(x => x.Definition.Name == "Parcel").Definition);

        evaluation.Finding.ShouldBe(ProjectionDefinitionFinding.StillMixed);
        evaluation.ToStore.ShouldBeNull();
        evaluation.AgainstClean!.Answer.ShouldBe(ProjectionChangeAnswer.Refold);
        evaluation.AgainstClean.Changes.Single().Key.ShouldBe(key);
    }

    [Fact]
    public void a_rename_does_not_clear_a_mix()
    {
        var parcel = running().Entries.Single(x => x.Definition.Name == "Parcel").Definition;
        var renamed = new ProjectionDefinition(parcel.Name, parcel.Version, parcel.Scheme, parcel.Code, parcel.CodeNotes,
            parcel.Components.Select(x => new KeyValuePair<string, string>(x.Key.Replace("RecParcelProjection:", "ParcelsProjection:"), x.Value)));
        var clean = new ProjectionDefinition(parcel.Name, parcel.Version, parcel.Scheme, parcel.Code, parcel.CodeNotes,
            parcel.Components.Select(x => x.Key.Contains("RecParcelProjection:Apply(") ? new(x.Key, "1111111111111111") : x));

        // Not a mix: the new name is recorded as the clean one
        StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(parcel, parcel), renamed).ToStore!.IsMixed.ShouldBeFalse();

        // A mix already: it stays one
        StoredProjectionDefinition.Evaluate(new StoredProjectionDefinition(clean, parcel), renamed).ToStore!.IsMixed.ShouldBeTrue();
    }

    [Fact]
    public void the_definition_of_a_document_with_code_and_a_projection_with_options()
    {
        var parcel = running().Entries.Single(x => x.Definition.Name == "Parcel").Definition;

        parcel.Scheme.ShouldBe(ProjectionCodeHashAttribute.CurrentScheme);
        parcel.Code.ShouldBe(ProjectionCodeVisibility.Visible);
        parcel.Components.Keys.Where(DefinitionKeys.IsCode).Select(DefinitionKeys.CodeOwner).Distinct().Count().ShouldBe(2);
        parcel.Components.Keys.ShouldContain("code:EventTests.Projections.Definitions.Recorded.RecParcel:class");
        parcel.Components.Keys.ShouldContain("code:EventTests.Projections.Definitions.Recorded.RecParcelProjection:options");
    }

    [Fact]
    public void an_attribute_without_a_scheme_is_from_the_first_one()
    {
        new ProjectionCodeHashAttribute("App.Order", "class", "aaaaaaaaaaaaaaaa").Scheme.ShouldBe(1);
    }

    public class SeenDocument
    {
        public Guid Id { get; set; }
    }

    [Fact]
    public void a_document_of_another_project_is_said_to_be_unseen_only_when_it_has_code()
    {
        // Both from an assembly without hashes: one with methods, one with nothing but properties
        ProjectionDefinitionBuilder forDocument(Type document) => new ProjectionDefinitionBuilder("x", 1)
            .CodeOfProjection(typeof(RecParcelProjection)).CodeOfAggregate(document);

        forDocument(typeof(Shouldly.ShouldlyConfiguration)).Build().CodeNotes.Single()
            .ShouldContain("ShouldlyConfiguration was not seen by the source generator, which finds a document in the project of its projection");
        forDocument(typeof(SeenDocument)).Build().CodeNotes.ShouldBeEmpty();
    }
}
