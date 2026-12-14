using Shouldly;

namespace JasperFx.Events.SourceGenerator.Tests;

/// <summary>
/// jasperfx#1420: evolvers for the two single-tag forms. A <c>SingleTagProjection</c> subclass is found through its
/// <c>MultiStreamProjection</c> base like any aggregation projection, keyed on the projection's identity,
/// which is the tag or the simple value it wraps. An <c>[AggregateByTag]</c> document with no identity member of its
/// own is keyed on the tag type, which is what a store's <c>Snapshot&lt;T&gt;()</c> closes its projection over.
/// </summary>
public class SingleTagProjectionEvolverTests
{
    private const string Preamble = @"
using System;
using JasperFx.Events;
using JasperFx.Events.Aggregation;

namespace Test;

public record RoomNumber(int Value);
public record BookingId(Guid Value);

public record RoomBooked(RoomNumber Room, BookingId Booking);
public record RoomCleaned(RoomNumber Room);

// Stand-ins for a store's own subclasses, as the other fixtures here use
public abstract class MultiStreamProjection<TDoc, TId> : JasperFxMultiStreamProjectionBase<TDoc, TId, object, object>
    where TDoc : notnull where TId : notnull;

public class SingleTagProjection<TDoc, TTag, TId> : MultiStreamProjection<TDoc, TId>, ISingleTagProjection
    where TDoc : notnull where TTag : notnull where TId : notnull
{
    public Type TagType => typeof(TTag);
    public Type DocumentType => typeof(TDoc);
    public Type IdentityType => typeof(TId);
    public object ToIdentity(object tagValue) => tagValue;
}

public class SingleTagProjection<TDoc, TTag> : SingleTagProjection<TDoc, TTag, TTag>
    where TDoc : notnull where TTag : notnull;
";

    [Fact]
    public void a_projection_keyed_by_the_simple_value_gets_an_evolver_over_that_value()
    {
        var source = Preamble + @"
public class Folio
{
    public Guid Id { get; set; }
    public int Nights { get; set; }
}

public partial class FolioProjection : SingleTagProjection<Folio, BookingId, Guid>
{
    public Folio Create(RoomBooked e) => new Folio { Nights = 1 };
    public void Apply(RoomCleaned e, Folio folio) => folio.Nights++;
}
";
        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);
        var generated = string.Join("\n", generatedSources);

        generated.ShouldContain("global::JasperFx.Events.Aggregation.IGeneratedSyncEvolver<global::Test.Folio, global::System.Guid>");
        generated.ShouldContain("typeof(global::Test.FolioProjection)");
        generated.ShouldContain("typeof(global::Test.RoomBooked)");
        generated.ShouldContain("typeof(global::Test.RoomCleaned)");

        diagnostics.ShouldBeEmpty();
        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void a_projection_keyed_by_the_tag_gets_an_evolver_over_the_tag()
    {
        var source = Preamble + @"
public class Room
{
    public RoomNumber Id { get; set; } = null!;
    public int Bookings { get; set; }
}

public partial class RoomProjection : SingleTagProjection<Room, RoomNumber>
{
    public Room Create(RoomBooked e) => new Room { Bookings = 1 };
    public void Apply(RoomCleaned e, Room room) { }
}
";
        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);
        var generated = string.Join("\n", generatedSources);

        generated.ShouldContain("global::JasperFx.Events.Aggregation.IGeneratedSyncEvolver<global::Test.Room, global::Test.RoomNumber>");
        generated.ShouldContain("typeof(global::Test.RoomProjection)");

        diagnostics.ShouldBeEmpty();
        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void an_aggregate_by_tag_document_with_no_identity_member_is_keyed_by_the_tag()
    {
        var source = Preamble + @"
[AggregateByTag(typeof(RoomNumber))]
public class CleaningLog
{
    public int Cleanings { get; set; }

    public static CleaningLog Create(RoomBooked e) => new CleaningLog();
    public void Apply(RoomCleaned e) => Cleanings++;
}
";
        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);
        var generated = string.Join("\n", generatedSources);

        generated.ShouldContain("global::JasperFx.Events.Aggregation.IGeneratedSyncEvolver<global::Test.CleaningLog, global::Test.RoomNumber>");

        diagnostics.ShouldBeEmpty();
        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    [Fact]
    public void an_aggregate_by_tag_document_with_an_identity_member_is_keyed_by_it()
    {
        var source = Preamble + @"
[AggregateByTag(typeof(RoomNumber))]
public class RoomTally
{
    public int Id { get; set; }
    public int Cleanings { get; set; }

    public static RoomTally Create(RoomBooked e) => new RoomTally();
    public void Apply(RoomCleaned e) => Cleanings++;
}
";
        var (diagnostics, generatedSources) = GeneratorHarness.Run(source);
        var generated = string.Join("\n", generatedSources);

        generated.ShouldContain("global::JasperFx.Events.Aggregation.IGeneratedSyncEvolver<global::Test.RoomTally, int>");
        generated.ShouldNotContain("IGeneratedSyncEvolver<global::Test.RoomTally, global::Test.RoomNumber>");

        diagnostics.ShouldBeEmpty();
        GeneratorHarness.GeneratedCodeErrors(source).ShouldBeEmpty();
    }

    /// <summary>
    /// Without the attribute an identity-less document is no aggregate at all (it may only be a stub), which is the
    /// behaviour the tag fallback must not widen.
    /// </summary>
    [Fact]
    public void an_identity_less_document_without_the_attribute_still_gets_nothing()
    {
        var source = Preamble + @"
public class Unkeyed
{
    public int Cleanings { get; set; }

    public static Unkeyed Create(RoomBooked e) => new Unkeyed();
    public void Apply(RoomCleaned e) => Cleanings++;
}
";
        var (_, generatedSources) = GeneratorHarness.Run(source);

        generatedSources.ShouldNotContain(x => x.Contains("global::Test.Unkeyed"));
    }

    [Fact]
    public void a_same_named_attribute_from_another_namespace_is_not_the_tag_attribute()
    {
        // A type in the file's own namespace wins over the using-imported JasperFx one
        var source = Preamble + @"
[AttributeUsage(AttributeTargets.Class)]
public sealed class AggregateByTagAttribute : Attribute
{
    public AggregateByTagAttribute(Type tagType) { }
}

[AggregateByTag(typeof(RoomNumber))]
public class Impostor
{
    public int Cleanings { get; set; }

    public static Impostor Create(RoomBooked e) => new Impostor();
    public void Apply(RoomCleaned e) => Cleanings++;
}
";
        var (_, generatedSources) = GeneratorHarness.Run(source);

        generatedSources.ShouldNotContain(x => x.Contains("Impostor"));
    }
}
