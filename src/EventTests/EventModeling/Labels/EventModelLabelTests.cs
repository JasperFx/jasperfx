using System.ComponentModel;
using System.Reflection;
using JasperFx;
using TypeDescriptor = JasperFx.Descriptors.TypeDescriptor;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling.Labels;

/// <summary>
/// Event Model labels: the text a canvas shows for a type or a field, in the domain's own language, while the code
/// uses another one. <see cref="EventModelLabelAttribute"/> declares it, <see cref="EventModelLabels"/> reads it.
/// </summary>
public class EventModelLabelTests
{
    #region sample_labelling_types_and_fields

    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported(
        [EventModelLabel("Schadennummer")] Guid ClaimId,
        [property: EventModelLabel("Versicherungsscheinnummer")] string PolicyNumber,
        DateOnly OccurredOn);

    #endregion

    [EventModelLabel("Schadenfall")]
    public class Claim
    {
        [EventModelLabel("Schadenhöhe")] public decimal Amount { get; init; }

        [EventModelLabel("Bearbeiter")] public string? Handler;

        public string? Note { get; init; }
    }

    // Not labelled: a label names its own type only
    public class ReopenedClaim : Claim;

    [EventModelLabel("Schadenart")]
    public enum ClaimKind { Liability, Property }

    public enum ClaimStatus
    {
        [EventModelLabel("Offen")] Open,
        [EventModelLabel("  In Prüfung  ")] InReview,
        [EventModelLabel("   ")] Settled,
        Closed,
    }

    [EventModelLabel("Schadenbetrag")]
    public readonly record struct ClaimAmount(decimal Value);

    [EventModelLabel("Schadenereignis")]
    public interface IClaimEvent;

    [EventModelLabel("Vorgang")]
    public class Envelope<T>;

    [EventModelLabel("  Schaden reguliert  ")]
    public record ClaimSettled;

    // An attribute of another name says nothing about the label
    [Description("Schaden abgelehnt")]
    public record ClaimRejected;

    [OwnKernel.EventModelLabel("Schaden geschlossen")]
    public record ClaimClosed;

    [OwnKernelWithProperty.EventModelLabel(Label = "Schaden wiedereröffnet")]
    public record ClaimReopened;

    [OwnKernel.EventModelLabel("   ")]
    public record ClaimArchived;

    [OwnKernelWithCulture.EventModelLabel("de-DE", "Schaden übertragen")]
    public record ClaimTransferred([OwnKernelWithCulture.EventModelLabel("de-DE", "Empfänger")] string Recipient);

    [OwnKernelWithTwoTexts.EventModelLabel("de-DE", "Schaden geteilt")]
    public record ClaimSplit;

    [OwnKernelWithOrder.EventModelLabel(2, "Schaden zusammengeführt")]
    public record ClaimMerged;

    // JasperFx's own attribute given blank text: no label, and nothing throws reading it
    [EventModelLabel("  ")]
    public record ClaimLeftBlank([property: EventModelLabel("")] string Reference, [EventModelLabel(" ")] string Handler);

    public class AttributeTests
    {
        [Fact]
        public void the_attribute_keeps_its_label_trimmed()
        {
            new EventModelLabelAttribute("  Schaden gemeldet ").Label.ShouldBe("Schaden gemeldet");
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("\t\n")]
        public void the_attribute_takes_blank_text_as_no_label(string? label)
        {
            new EventModelLabelAttribute(label!).Label.ShouldBeNull();
        }

        [Fact]
        public void reading_every_attribute_of_a_type_labelled_with_blank_text_does_not_throw()
        {
            // An unfiltered GetCustomAttributes() constructs every attribute, as Wolverine's field shapes do
            var attributes = typeof(ClaimLeftBlank).GetCustomAttributes(false);

            attributes.OfType<EventModelLabelAttribute>().Single().Label.ShouldBeNull();
            typeof(ClaimLeftBlank).GetProperty(nameof(ClaimLeftBlank.Reference))!.GetCustomAttributes(false)
                .OfType<EventModelLabelAttribute>().Single().Label.ShouldBeNull();
        }

        [Fact]
        public void a_type_labelled_with_blank_text_has_no_label()
        {
            EventModelLabels.Of(typeof(ClaimLeftBlank)).ShouldBeNull();
            EventModelLabels.Of(typeof(ClaimLeftBlank).GetProperty(nameof(ClaimLeftBlank.Reference))!).ShouldBeNull();
            EventModelLabels.Of(typeof(ClaimLeftBlank).GetConstructors().Single().GetParameters()
                .Single(x => x.Name == nameof(ClaimLeftBlank.Handler))).ShouldBeNull();
        }

        [Fact]
        public void the_attribute_names_types_and_members_once_each_and_is_not_inherited()
        {
            var usage = typeof(EventModelLabelAttribute).GetCustomAttribute<AttributeUsageAttribute>()!;

            usage.ValidOn.ShouldBe(AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Enum |
                                   AttributeTargets.Interface | AttributeTargets.Property | AttributeTargets.Field |
                                   AttributeTargets.Parameter);
            usage.AllowMultiple.ShouldBeFalse();
            usage.Inherited.ShouldBeFalse();
        }
    }

    public class ReadingTypes
    {
        [Fact]
        public void a_labelled_type_has_its_label()
        {
            EventModelLabels.Of(typeof(ClaimReported)).ShouldBe("Schaden gemeldet");
        }

        [Fact]
        public void an_unlabelled_type_has_none()
        {
            EventModelLabels.Of(typeof(ClaimRejected)).ShouldBeNull();
            EventModelLabels.Of(typeof(string)).ShouldBeNull();
        }

        [Fact]
        public void a_class_a_struct_an_enum_and_an_interface_can_each_be_labelled()
        {
            EventModelLabels.Of(typeof(Claim)).ShouldBe("Schadenfall");
            EventModelLabels.Of(typeof(ClaimAmount)).ShouldBe("Schadenbetrag");
            EventModelLabels.Of(typeof(ClaimKind)).ShouldBe("Schadenart");
            EventModelLabels.Of(typeof(IClaimEvent)).ShouldBe("Schadenereignis");
        }

        [Fact]
        public void a_label_names_its_own_type_and_not_the_types_derived_from_it()
        {
            EventModelLabels.Of(typeof(ReopenedClaim)).ShouldBeNull();
        }

        [Fact]
        public void a_closed_generic_type_shares_the_label_of_its_definition()
        {
            EventModelLabels.Of(typeof(Envelope<>)).ShouldBe("Vorgang");
            EventModelLabels.Of(typeof(Envelope<ClaimReported>)).ShouldBe("Vorgang");
        }

        [Fact]
        public void the_label_is_read_trimmed()
        {
            EventModelLabels.Of(typeof(ClaimSettled)).ShouldBe("Schaden reguliert");
        }

        [Fact]
        public void reading_a_type_twice_gives_the_same_label()
        {
            EventModelLabels.Of(typeof(ClaimReported)).ShouldBe(EventModelLabels.Of(typeof(ClaimReported)));
        }

        [Fact]
        public void a_type_with_no_label_of_its_own_has_none_and_never_throws()
        {
            EventModelLabels.Of(typeof(ClaimReported[])).ShouldBeNull();
            EventModelLabels.Of(typeof(ClaimAmount?)).ShouldBeNull();
            EventModelLabels.Of(typeof(int).MakePointerType()).ShouldBeNull();
            EventModelLabels.Of(typeof(ClaimReported).MakeByRefType()).ShouldBeNull();
            EventModelLabels.Of(typeof(Envelope<>).GetGenericArguments()[0]).ShouldBeNull();
        }
    }

    public class ReadingMembers
    {
        [Fact]
        public void a_property_and_a_field_can_each_be_labelled()
        {
            EventModelLabels.Of(typeof(Claim).GetProperty(nameof(Claim.Amount))!).ShouldBe("Schadenhöhe");
            EventModelLabels.Of(typeof(Claim).GetField(nameof(Claim.Handler))!).ShouldBe("Bearbeiter");
            EventModelLabels.Of(typeof(Claim).GetProperty(nameof(Claim.Note))!).ShouldBeNull();
        }

        [Fact]
        public void a_label_on_a_positional_parameter_stays_on_the_parameter()
        {
            var parameter = typeof(ClaimReported).GetConstructors().Single().GetParameters()
                .Single(x => x.Name == nameof(ClaimReported.ClaimId));

            EventModelLabels.Of(parameter).ShouldBe("Schadennummer");
            EventModelLabels.Of(typeof(ClaimReported).GetProperty(nameof(ClaimReported.ClaimId))!).ShouldBeNull();
        }

        [Fact]
        public void a_label_targeted_at_the_property_of_a_positional_parameter_is_on_the_property()
        {
            EventModelLabels.Of(typeof(ClaimReported).GetProperty(nameof(ClaimReported.PolicyNumber))!)
                .ShouldBe("Versicherungsscheinnummer");
        }

        [Fact]
        public void a_member_that_is_a_type_reads_as_the_type()
        {
            MemberInfo member = typeof(ClaimReported);
            EventModelLabels.Of(member).ShouldBe("Schaden gemeldet");
        }
    }

    public class ReadingEnumMembers
    {
        [Fact]
        public void an_enums_members_have_their_labels_by_member_name_trimmed()
        {
            EventModelLabels.OfMembers(typeof(ClaimStatus))!
                .ShouldBe(new Dictionary<string, string> { ["Open"] = "Offen", ["InReview"] = "In Prüfung" }, ignoreOrder: true);
        }

        [Fact]
        public void an_enum_without_labelled_members_and_a_type_that_is_no_enum_have_none()
        {
            // ClaimKind is labelled itself; its members are not
            EventModelLabels.OfMembers(typeof(ClaimKind)).ShouldBeNull();
            EventModelLabels.OfMembers(typeof(ClaimReported)).ShouldBeNull();
            EventModelLabels.OfMembers(typeof(ClaimStatus?)).ShouldBeNull();
        }

        [Fact]
        public void a_type_descriptor_carries_the_member_labels_of_an_enum()
        {
            var status = TypeDescriptor.For(typeof(ClaimStatus));

            status.MemberLabels!["Open"].ShouldBe("Offen");
            status.MemberLabels.ContainsKey(nameof(ClaimStatus.Closed)).ShouldBeFalse();
            TypeDescriptor.For(typeof(ClaimKind)).MemberLabels.ShouldBeNull();
            TypeDescriptor.For(typeof(ClaimReported)).MemberLabels.ShouldBeNull();
        }

        [Fact]
        public void member_labels_take_no_part_in_equality()
        {
            var status = TypeDescriptor.For(typeof(ClaimStatus));

            (status with { MemberLabels = null }).ShouldBe(status);
        }
    }

    public class ReadingAnAttributeDeclaredElsewhere
    {
        // A domain project that references no framework declares its own attribute of the same name.
        [Fact]
        public void an_attribute_of_the_same_name_with_the_label_as_its_argument_counts()
        {
            EventModelLabels.Of(typeof(ClaimClosed)).ShouldBe("Schaden geschlossen");
        }

        [Fact]
        public void an_attribute_of_the_same_name_with_a_label_property_counts()
        {
            EventModelLabels.Of(typeof(ClaimReopened)).ShouldBe("Schaden wiedereröffnet");
        }

        [Fact]
        public void an_attribute_of_the_same_name_without_text_is_no_label()
        {
            EventModelLabels.Of(typeof(ClaimArchived)).ShouldBeNull();
        }

        [Fact]
        public void the_constructor_parameter_named_label_is_the_label_wherever_it_sits()
        {
            EventModelLabels.Of(typeof(ClaimTransferred)).ShouldBe("Schaden übertragen");
            EventModelLabels.Of(typeof(ClaimTransferred).GetConstructors().Single().GetParameters().Single())
                .ShouldBe("Empfänger");
        }

        [Fact]
        public void a_constructor_with_two_strings_and_no_label_parameter_gives_no_label()
        {
            // Taking the first string would show the culture as the label
            EventModelLabels.Of(typeof(ClaimSplit)).ShouldBeNull();
        }

        [Fact]
        public void the_only_string_argument_is_the_label_whatever_else_the_constructor_takes()
        {
            EventModelLabels.Of(typeof(ClaimMerged)).ShouldBe("Schaden zusammengeführt");
        }

        [Fact]
        public void the_attribute_data_alone_is_enough()
        {
            EventModelLabels.Of(typeof(ClaimClosed).GetCustomAttributesData()).ShouldBe("Schaden geschlossen");
            EventModelLabels.Of(typeof(ClaimRejected).GetCustomAttributesData()).ShouldBeNull();
        }
    }
}
