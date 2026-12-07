using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// jasperfx#1375: an import of a board written in the domain's language resolves an enum value ("Status: Abgeschlossen")
/// against the labels of the enum's members, the way it resolves card and field titles (jasperfx#1370).
/// </summary>
public class EnumMemberResolutionTests
{
    public enum ClaimStatus
    {
        [EventModelLabel("Offen")] Open,
        [EventModelLabel("Abgeschlossen")] Closed,
        Pending,
    }

    public enum ClaimKind
    {
        Water,
        Fire,
    }

    [Flags]
    public enum Permissions
    {
        None = 0,
        [EventModelLabel("Lesen")] Read = 1,
        [EventModelLabel("Schreiben")] Write = 2,
        ReadWrite = Read | Write,
    }

    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    [Theory]
    [InlineData("Abgeschlossen")]
    [InlineData("abgeschlossen")]
    [InlineData("  Abgeschlossen ")]
    public void a_value_resolves_to_the_labelled_member(string title)
    {
        var match = new EventModelLabelLookup().AddType(typeof(ClaimStatus)).ResolveMember(T<ClaimStatus>(), title);

        match.Resolution.ShouldBe(EventModelTitleResolution.Label);
        match.Member.ShouldBe(nameof(ClaimStatus.Closed));
        match.IsResolved.ShouldBeTrue();
        match.CalloutCode.ShouldBeNull();
        match.Callout.ShouldBeNull();
    }

    [Fact]
    public void a_value_spelled_like_the_code_resolves_by_name_without_a_callout()
    {
        var lookup = new EventModelLabelLookup().AddType(typeof(ClaimStatus));

        // An unlabelled member, and a labelled one by its code name
        var pending = lookup.ResolveMember(nameof(ClaimStatus), "pending");
        pending.Resolution.ShouldBe(EventModelTitleResolution.Name);
        pending.Member.ShouldBe(nameof(ClaimStatus.Pending));
        pending.Callout.ShouldBeNull();

        lookup.ResolveMember(T<ClaimStatus>(), "Closed").Member.ShouldBe(nameof(ClaimStatus.Closed));
    }

    [Fact]
    public void two_members_with_one_label_are_ambiguous_and_never_guessed()
    {
        var lookup = new EventModelLabelLookup()
            .AddMember("Priority", "High", "Hoch")
            .AddMember("Priority", "Urgent", "Hoch");

        var match = lookup.ResolveMember("Priority", "Hoch");

        match.Resolution.ShouldBe(EventModelTitleResolution.Ambiguous);
        match.Member.ShouldBeNull();
        match.Candidates.ShouldBe(["High", "Urgent"]);
        match.CalloutCode.ShouldBe(EventModelTitleCallouts.Ambiguous);
        match.Callout.ShouldBe(
            "\"Hoch\" is the label of Priority.High and Priority.Urgent, so the import does not choose one and the value " +
            "comes from the title. Give each member its own label.");
    }

    [Fact]
    public void a_value_matching_no_label_falls_through_with_a_callout_naming_it()
    {
        var match = new EventModelLabelLookup().AddType(typeof(ClaimStatus)).ResolveMember(T<ClaimStatus>(), "Storniert");

        match.Resolution.ShouldBe(EventModelTitleResolution.Unmatched);
        match.Member.ShouldBeNull();
        match.Candidates.ShouldBeEmpty();
        match.CalloutCode.ShouldBe(EventModelTitleCallouts.NoLabel);
        match.Callout.ShouldBe(
            "No member of ClaimStatus is labelled \"Storniert\", so the value comes from the title. If the member exists " +
            "under another name, give it [EventModelLabel(\"Storniert\")] and import again.");
    }

    [Fact]
    public void a_model_without_labels_resolves_as_before_and_says_nothing()
    {
        var lookup = new EventModelLabelLookup().AddType(typeof(ClaimKind));

        lookup.HasLabels.ShouldBeFalse();
        lookup.ResolveMember(T<ClaimKind>(), "Fire").Resolution.ShouldBe(EventModelTitleResolution.Name);

        var unknown = lookup.ResolveMember(T<ClaimKind>(), "Hagel");
        unknown.Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
        unknown.CalloutCode.ShouldBeNull();
        unknown.Callout.ShouldBeNull();

        new EventModelLabelLookup().ResolveMember("Anything", "Else").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);

        // An enum without member labels adds nothing to a model's lookup: no card, nothing to resolve
        var model = new EventModelDescriptor("Plain", [])
        {
            Shapes = [new TypeShapeDescriptor(new TypeDescriptor("ClaimFiled", "Plain.ClaimFiled", "Plain"), [new FieldDescriptor("Kind", T<ClaimKind>())])],
        };
        var fromModel = EventModelLabelLookup.For(model);
        fromModel.HasLabels.ShouldBeFalse();
        fromModel.Types.Select(x => x.Name).ShouldBe(["ClaimFiled"]);
        fromModel.ResolveMember(T<ClaimKind>(), "Fire").Resolution.ShouldBe(EventModelTitleResolution.NotLabelled);
    }

    [Fact]
    public void a_lookup_of_an_assembled_model_knows_the_labelled_members_of_its_shapes_enums()
    {
        var claimFiled = new TypeDescriptor("ClaimFiled", "Claims.ClaimFiled", "Claims") { Label = "Schaden erfasst" };
        var model = new EventModelDescriptor("Claims", [])
        {
            Shapes = [new TypeShapeDescriptor(claimFiled, [new FieldDescriptor("Status", T<ClaimStatus>())])],
        };

        var lookup = EventModelLabelLookup.For(model);

        lookup.ResolveMember(T<ClaimStatus>(), "Abgeschlossen").Member.ShouldBe(nameof(ClaimStatus.Closed));
        lookup.ResolveMember(nameof(ClaimStatus), "Offen").Member.ShouldBe(nameof(ClaimStatus.Open));

        // A descriptor carries the labelled members only: an unlabelled member's name is unknown to it
        lookup.ResolveMember(T<ClaimStatus>(), "Pending").Resolution.ShouldBe(EventModelTitleResolution.Unmatched);

        // The field's enum is no card
        lookup.Types.ShouldNotContain(T<ClaimStatus>());
        lookup.ResolveType("Claim status").Resolution.ShouldBe(EventModelTitleResolution.Unmatched);
    }

    [Fact]
    public void a_member_declared_in_source_counts_for_the_real_enum_of_its_name()
    {
        var lookup = new EventModelLabelLookup()
            .AddType(typeof(ClaimStatus))
            .AddMember(nameof(ClaimStatus), "Reopened", "Wiedereröffnet");

        var match = lookup.ResolveMember(T<ClaimStatus>(), "Wiedereröffnet");

        match.Resolution.ShouldBe(EventModelTitleResolution.Label);
        match.Member.ShouldBe("Reopened");
        lookup.ResolveMember(T<ClaimStatus>(), "Offen").Member.ShouldBe(nameof(ClaimStatus.Open));
    }

    [Fact]
    public void a_flags_value_resolves_one_member_at_a_time()
    {
        var lookup = new EventModelLabelLookup().AddType(typeof(Permissions));

        lookup.ResolveMember(T<Permissions>(), "Schreiben").Member.ShouldBe(nameof(Permissions.Write));
        lookup.ResolveMember(T<Permissions>(), "ReadWrite").Member.ShouldBe(nameof(Permissions.ReadWrite));

        // The lookup never splits a combination: the importer knows its format's separator and resolves each part
        lookup.ResolveMember(T<Permissions>(), "Lesen, Schreiben").Resolution.ShouldBe(EventModelTitleResolution.Unmatched);
        "Lesen, Schreiben".Split(',')
            .Select(x => lookup.ResolveMember(T<Permissions>(), x).Member)
            .ShouldBe([nameof(Permissions.Read), nameof(Permissions.Write)]);
    }
}
