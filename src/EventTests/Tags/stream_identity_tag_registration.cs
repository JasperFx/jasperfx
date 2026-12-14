using JasperFx.Events;
using JasperFx.Events.Descriptors;
using JasperFx.Events.Tags;
using Shouldly;

namespace EventTests.Tags;

public record LedgerKey(string Value);

public record SeatNumber(int Value);

public record HoldId(Guid Value);

/// <summary>
/// jasperfx#1419: declaring a tag type a stream identity, <c>RegisterTagType&lt;TTag&gt;().AsStreamIdentity()</c>, and
/// the checks on which tags can be one. The routing it changes is in <see cref="EventBoundaryTests" />.
/// </summary>
public class stream_identity_tag_registration
{
    [Fact]
    public void a_tag_type_is_not_a_stream_identity_by_default()
    {
        var registration = TagTypeRegistration.Create<HoldId>();

        registration.IsStreamIdentity.ShouldBeFalse();
        registration.IsPrimaryStreamIdentity.ShouldBeFalse();
    }

    [Fact]
    public void a_guid_tag_can_be_declared_a_stream_identity()
    {
        var registration = TagTypeRegistration.Create<HoldId>();

        registration.AsStreamIdentity().ShouldBeSameAs(registration);

        registration.IsStreamIdentity.ShouldBeTrue();
        registration.IsPrimaryStreamIdentity.ShouldBeFalse();
    }

    [Fact]
    public void a_string_tag_can_be_declared_a_stream_identity()
    {
        TagTypeRegistration.FromUnwrapper<LedgerKey, string>(x => x.Value).AsStreamIdentity()
            .IsStreamIdentity.ShouldBeTrue();
    }

    [Fact]
    public void a_numeric_tag_cannot_be_a_stream_identity()
    {
        var registration = TagTypeRegistration.Create<SeatNumber>();

        var ex = Should.Throw<InvalidOperationException>(() => registration.AsStreamIdentity());

        ex.Message.ShouldContain(nameof(SeatNumber));
        ex.Message.ShouldContain("SingleTagProjection");
        registration.IsStreamIdentity.ShouldBeFalse();
    }

    [Fact]
    public void the_primary_flag_is_set_with_the_declaration()
    {
        var registration = TagTypeRegistration.Create<HoldId>().AsStreamIdentity(primary: true);

        registration.IsStreamIdentity.ShouldBeTrue();
        registration.IsPrimaryStreamIdentity.ShouldBeTrue();
    }

    [Fact]
    public void declaring_it_again_does_not_demote_a_primary()
    {
        var registration = TagTypeRegistration.Create<HoldId>().AsStreamIdentity(primary: true).AsStreamIdentity();

        registration.IsPrimaryStreamIdentity.ShouldBeTrue();
    }

    [Fact]
    public void it_composes_with_for_aggregate_in_either_order()
    {
        TagTypeRegistration.Create<HoldId>().AsStreamIdentity().ForAggregate<Student>()
            .ShouldSatisfyAllConditions(x => x.IsStreamIdentity.ShouldBeTrue(),
                x => x.AggregateType.ShouldBe(typeof(Student)));

        TagTypeRegistration.Create<HoldId>().ForAggregate<Student>().AsStreamIdentity()
            .ShouldSatisfyAllConditions(x => x.IsStreamIdentity.ShouldBeTrue(),
                x => x.AggregateType.ShouldBe(typeof(Student)));
    }

    [Fact]
    public void it_is_declared_through_the_registry_registration()
    {
        var registry = new EventRegistry();

        registry.RegisterTagType<HoldId>("hold").AsStreamIdentity();

        registry.FindTagType(typeof(HoldId))!.IsStreamIdentity.ShouldBeTrue();
    }

    /// <summary>
    /// An <see cref="ITagTypeRegistration" /> a store or a test wrote itself keeps compiling: the new members have
    /// defaults, and the declaration says plainly that such a registration does not support it.
    /// </summary>
    [Fact]
    public void a_registration_written_elsewhere_is_no_stream_identity_and_says_so_when_asked()
    {
        ITagTypeRegistration custom = new HandWrittenRegistration();

        custom.IsStreamIdentity.ShouldBeFalse();
        custom.IsPrimaryStreamIdentity.ShouldBeFalse();
        Should.Throw<NotSupportedException>(() => custom.AsStreamIdentity()).Message.ShouldContain("jasperfx#1419");
    }

    // ---- what only the store knows: its stream identity ----

    [Fact]
    public void a_string_stream_identity_tag_on_a_guid_store_is_reported()
    {
        var registry = new EventRegistry { StreamIdentity = StreamIdentity.AsGuid };
        registry.RegisterTagType<LedgerKey, string>(x => x.Value, "ledger").AsStreamIdentity();

        var message = registry.ValidateStreamIdentityTags().ShouldHaveSingleItem();

        message.ShouldContain(nameof(LedgerKey));
        message.ShouldContain("StreamIdentity.AsString");
    }

    [Fact]
    public void a_string_stream_identity_tag_on_a_string_store_is_fine()
    {
        var registry = new EventRegistry { StreamIdentity = StreamIdentity.AsString };
        registry.RegisterTagType<LedgerKey, string>(x => x.Value, "ledger").AsStreamIdentity();

        registry.ValidateStreamIdentityTags().ShouldBeEmpty();
    }

    [Fact]
    public void a_guid_stream_identity_tag_is_fine_on_either_store()
    {
        foreach (var identity in new[] { StreamIdentity.AsGuid, StreamIdentity.AsString })
        {
            var registry = new EventRegistry { StreamIdentity = identity };
            registry.RegisterTagType<HoldId>("hold").AsStreamIdentity();

            registry.ValidateStreamIdentityTags().ShouldBeEmpty();
        }
    }

    [Fact]
    public void a_plain_string_tag_on_a_guid_store_is_not_reported()
    {
        var registry = new EventRegistry { StreamIdentity = StreamIdentity.AsGuid };
        registry.RegisterTagType<LedgerKey, string>(x => x.Value, "ledger");

        registry.ValidateStreamIdentityTags().ShouldBeEmpty();
    }

    // ---- the descriptor a monitoring tool reads ----

    [Fact]
    public void the_descriptor_carries_the_declaration()
    {
        var registration = TagTypeRegistration.Create<HoldId>("hold").ForAggregate<Student>().AsStreamIdentity(primary: true);

        var descriptor = TagTypeDescriptor.For(registration);

        descriptor.TagType.ShouldBe(typeof(HoldId).FullName);
        descriptor.SimpleType.ShouldBe(typeof(Guid).FullName);
        descriptor.TableSuffix.ShouldBe("hold");
        descriptor.AggregateType.ShouldBe(typeof(Student).FullName);
        descriptor.IsStreamIdentity.ShouldBeTrue();
        descriptor.IsPrimaryStreamIdentity.ShouldBeTrue();
    }

    [Fact]
    public void the_descriptor_of_a_plain_tag_says_it_is_not_one()
    {
        var descriptor = TagTypeDescriptor.For(TagTypeRegistration.Create<SeatNumber>());

        descriptor.IsStreamIdentity.ShouldBeFalse();
        descriptor.IsPrimaryStreamIdentity.ShouldBeFalse();
        descriptor.AggregateType.ShouldBeNull();
    }

    private class HandWrittenRegistration : ITagTypeRegistration
    {
        public Type TagType => typeof(HoldId);
        public Type SimpleType => typeof(Guid);
        public string TableSuffix => "hold";
        public Type? AggregateType { get; set; }
        public object ExtractValue(object tagInstance) => ((HoldId)tagInstance).Value;
        public ITagTypeRegistration ForAggregate<T>() => this;
        public ITagTypeRegistration ForAggregate(Type aggregateType) => this;
    }
}
