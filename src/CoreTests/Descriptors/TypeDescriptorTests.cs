using JasperFx;
using JasperFx.Descriptors;
using Shouldly;

namespace CoreTests.Descriptors;

public class TypeDescriptorTests
{
    [EventModelLabel("Schaden gemeldet")]
    public record ClaimReported;

    public record ClaimRejected;

    [Fact]
    public void for_describes_a_type_by_its_names()
    {
        var descriptor = TypeDescriptor.For(typeof(ClaimRejected));

        descriptor.Name.ShouldBe(nameof(ClaimRejected));
        descriptor.FullName.ShouldBe(typeof(ClaimRejected).FullName);
        descriptor.AssemblyName.ShouldBe("CoreTests");
    }

    // Event Model labels: the text a canvas shows for the type, in the domain's own language
    [Fact]
    public void for_reads_the_label_of_a_labelled_type()
    {
        TypeDescriptor.For(typeof(ClaimReported)).Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void an_unlabelled_type_has_no_label()
    {
        TypeDescriptor.For(typeof(ClaimRejected)).Label.ShouldBeNull();
        new TypeDescriptor("ClaimRejected", "Claims.ClaimRejected", "Claims").Label.ShouldBeNull();
    }

    [Fact]
    public void a_label_is_display_only_so_two_descriptors_of_one_type_are_equal_whatever_their_labels()
    {
        var labelled = TypeDescriptor.For(typeof(ClaimReported));
        var unlabelled = labelled with { Label = null };
        var relabelled = labelled with { Label = "Schadenmeldung" };

        unlabelled.ShouldBe(labelled);
        relabelled.ShouldBe(labelled);
        unlabelled.GetHashCode().ShouldBe(labelled.GetHashCode());
        relabelled.GetHashCode().ShouldBe(labelled.GetHashCode());
        (unlabelled == labelled).ShouldBeTrue();
    }

    [Fact]
    public void descriptors_of_two_types_stay_unequal_even_with_one_label()
    {
        var reported = TypeDescriptor.For(typeof(ClaimReported));
        var rejected = TypeDescriptor.For(typeof(ClaimRejected)) with { Label = reported.Label };

        rejected.ShouldNotBe(reported);
        (rejected != reported).ShouldBeTrue();
    }

    [Fact]
    public void every_name_still_takes_part_in_equality()
    {
        var descriptor = new TypeDescriptor("ClaimReported", "Claims.ClaimReported", "Claims");

        (descriptor with { Name = "Other" }).ShouldNotBe(descriptor);
        (descriptor with { FullName = "Claims.Other" }).ShouldNotBe(descriptor);
        (descriptor with { AssemblyName = "Other" }).ShouldNotBe(descriptor);
        descriptor.Equals(null).ShouldBeFalse();
    }

    [Fact]
    public void a_with_expression_keeps_the_label()
    {
        var descriptor = TypeDescriptor.For(typeof(ClaimReported)) with { AssemblyName = "Elsewhere" };

        descriptor.Label.ShouldBe("Schaden gemeldet");
    }

    [Fact]
    public void the_full_name_is_still_what_a_descriptor_prints()
    {
        TypeDescriptor.For(typeof(ClaimReported)).ToString().ShouldBe(typeof(ClaimReported).FullName);
    }
}
