using JasperFx.Events.Aggregation;
using JasperFx.Events.Projections;
using Shouldly;

namespace EventTests.Tags;

public record DockNumber(int Value);

public readonly record struct BerthId(Guid Value);

/// <summary>
/// jasperfx#1420: <see cref="SingleTagIdentity{TTag,TId}" />, which a store's single-tag projection uses to move between
/// a tag value and its document identity.
/// </summary>
public class single_tag_identity
{
    [Fact]
    public void the_identity_can_be_the_value_the_tag_wraps()
    {
        var identity = new SingleTagIdentity<DockNumber, int>();

        identity.ToIdentity(new DockNumber(7), "Docks").ShouldBe(7);
        identity.ToIdentity(7, "Docks").ShouldBe(7);
    }

    [Fact]
    public void the_identity_can_be_the_tag_itself()
    {
        var identity = new SingleTagIdentity<DockNumber, DockNumber>();

        identity.ToIdentity(new DockNumber(7), "Docks").ShouldBe(new DockNumber(7));
        identity.ToIdentity(7, "Docks").ShouldBe(new DockNumber(7));
    }

    [Fact]
    public void a_struct_tag_works_both_ways()
    {
        var id = Guid.NewGuid();

        new SingleTagIdentity<BerthId, Guid>().ToIdentity(new BerthId(id), "Berths").ShouldBe(id);
        new SingleTagIdentity<BerthId, BerthId>().ToIdentity(id, "Berths").ShouldBe(new BerthId(id));
    }

    [Fact]
    public void any_other_identity_type_is_refused_when_built()
    {
        Should.Throw<InvalidProjectionException>(() => new SingleTagIdentity<DockNumber, Guid>())
            .Message.ShouldContain(nameof(DockNumber));

        Should.Throw<InvalidProjectionException>(() => new SingleTagIdentity<DockNumber, long>());
    }

    [Fact]
    public void a_value_of_another_type_is_refused_naming_the_projection()
    {
        var identity = new SingleTagIdentity<DockNumber, int>();

        Should.Throw<ArgumentOutOfRangeException>(() => identity.ToIdentity("seven", "Docks"))
            .Message.ShouldContain("'Docks'");

        Should.Throw<ArgumentOutOfRangeException>(() => identity.ToIdentity(7L, "Docks"));
        Should.Throw<ArgumentNullException>(() => identity.ToIdentity(null!, "Docks"));
    }
}
