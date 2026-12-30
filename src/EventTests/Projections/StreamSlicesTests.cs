using JasperFx.Events;
using JasperFx.Events.Projections;
using Shouldly;

namespace EventTests.Projections;

/// <summary>
/// marten#6005: the slice of a stream, by fixed values.
/// </summary>
/// <remarks>
/// <b>Never change a value here.</b> They were computed outside of .NET, with Python's <c>hashlib</c>, and Marten's
/// tests hold the same ones against PostgreSQL. A stream that gets another slice moves to another shard, which has
/// another position: its events would be applied twice, or not at all.
/// </remarks>
public class StreamSlicesTests
{
    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000000", 221)] // digest starts with 0x3747
    [InlineData("00000000-0000-0000-0000-000000000001", 496)] // 0x7c3c
    [InlineData("01234567-89ab-cdef-0123-456789abcdef", 136)] // 0x223e, and another value in the order of ToByteArray()
    [InlineData("6f9619ff-8b86-d011-b42d-00c04fc964ff", 968)] // 0xf23b
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff", 363)] // 0x5ac6
    [InlineData("018f3b1c-7e2a-7c3d-9a4b-5c6d7e8f9a0b", 792)] // 0xc610
    public void the_slice_of_a_guid(string id, int slice)
    {
        StreamSlices.For(Guid.Parse(id)).ShouldBe(slice);
    }

    [Theory]
    [InlineData("", 910)] // 0xe3b0
    [InlineData("a", 810)] // 0xca97
    [InlineData("A", 342)] // 0x559a
    [InlineData("order-1", 46)] // 0x0baf
    [InlineData("order-2", 245)] // 0x3d5e
    [InlineData("orders/2027/00042", 519)] // 0x81ee
    [InlineData("\u00c6r\u00f8sk\u00f8bing", 645)] // 0xa155
    [InlineData("\u6771\u4eac", 76)] // 0x1300
    [InlineData("back\\slash", 82)] // 0x1498
    [InlineData("\U0001F469\u200D\U0001F680", 747)] // 0xbaf3
    public void the_slice_of_a_string(string key, int slice)
    {
        StreamSlices.For(key).ShouldBe(slice);
    }

    [Fact]
    public void there_are_1024_and_they_are_used_evenly()
    {
        StreamSlices.Count.ShouldBe(1024);

        var counts = new int[StreamSlices.Count];
        for (var i = 0; i < 100_000; i++) counts[StreamSlices.For($"stream-{i}")]++;

        // About 98 each
        counts.Min().ShouldBeGreaterThan(50);
        counts.Max().ShouldBeLessThan(150);
    }

    private readonly record struct WrappedGuid(Guid Value);

    private readonly record struct WrappedString(string Value);

    [Fact]
    public void the_slice_of_a_projections_identity()
    {
        var id = Guid.Parse("018f3b1c-7e2a-7c3d-9a4b-5c6d7e8f9a0b");

        foreach (var identity in new object[] { id, id.ToString("D"), new WrappedGuid(id) })
        {
            StreamSlices.TryFor(identity, StreamIdentity.AsGuid, out var slice).ShouldBeTrue();
            slice.ShouldBe(792);
        }

        // Where streams have strings a Guid's text is a string like any other
        foreach (var identity in new object[] { "order-1", new WrappedString("order-1") })
        {
            StreamSlices.TryFor(identity, StreamIdentity.AsString, out var slice).ShouldBeTrue();
            slice.ShouldBe(46);
        }

        StreamSlices.TryFor(42, StreamIdentity.AsGuid, out _).ShouldBeFalse();
        StreamSlices.TryFor("not a guid", StreamIdentity.AsGuid, out _).ShouldBeFalse();
        StreamSlices.TryFor(new object(), StreamIdentity.AsString, out _).ShouldBeFalse();
    }
}
