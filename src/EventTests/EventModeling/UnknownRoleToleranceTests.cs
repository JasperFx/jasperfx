using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;

namespace EventTests.EventModeling;

/// <summary>
/// jasperfx#1429, step 1: a reader one release behind a writer that added an <see cref="EventModelRole"/> (as
/// ViewLifecycle and ReadKeys were, in step 2) reads the rest of the model and leaves the role it does not know out,
/// where it used to throw and lose the model. Roles go on the wire by name as <c>ClaimedBy</c> keys always, and as a
/// hotspot's and an inferred hint's role under CritterWatch's <c>JsonStringEnumConverter</c>.
/// </summary>
public class UnknownRoleToleranceTests
{
    private static TypeDescriptor T<TType>() => TypeDescriptor.For(typeof(TType));

    private static readonly JsonSerializerOptions CritterWatchWire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static readonly JsonSerializerOptions Defaults = new();

    public record ShowCart(Guid CartId);
    public class Cart { public Guid Id { get; set; } }

    private static EventModelDescriptor model() => new("Shop", new[]
    {
        EventModelSliceDescriptor.Named("ShowCart") with
        {
            CommandType = T<ShowCart>(),
            AggregateTypes = new[] { T<Cart>() },
            ClaimedBy = new Dictionary<EventModelRole, EventModelProvenance>
            {
                [EventModelRole.CommandType] = EventModelProvenance.Derived,
                [EventModelRole.AggregateTypes] = EventModelProvenance.Declared,
            },
            Hotspots = new[]
            {
                HotspotDescriptor.SourceDisagreement(EventModelRole.AggregateTypes,
                    new EventModelClaim(EventModelProvenance.Derived, "Cart"),
                    new EventModelClaim(EventModelProvenance.Declared, "Basket")),
            },
            InferredHints = new[] { new InferredHintDescriptor(EventModelRole.AggregateTypes, "Cart") { Type = T<Cart>() } },
        }
    });

    private static string name(JsonSerializerOptions options, string role)
        => options == CritterWatchWire ? JsonNamingPolicy.CamelCase.ConvertName(role) : role;

    private static string propertyName(JsonSerializerOptions options, string property)
        => options.PropertyNamingPolicy?.ConvertName(property) ?? property;

    /// <summary>
    /// The model as a writer with a role this build does not know (<c>SomeFutureRole</c>) would put it on the wire:
    /// one more ClaimedBy entry, a disagreement about that role, and a hint of it.
    /// </summary>
    private static string fromANewerWriter(JsonSerializerOptions options)
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(model(), options))!;
        var slice = json[propertyName(options, "Slices")]![0]!;

        slice[propertyName(options, "ClaimedBy")]![name(options, "SomeFutureRole")] =
            JsonSerializer.SerializeToNode(EventModelProvenance.Declared, options);

        var hotspot = JsonSerializer.SerializeToNode(HotspotDescriptor.SourceDisagreement(EventModelRole.ReadsFrom,
            new EventModelClaim(EventModelProvenance.Derived, "Inline"),
            new EventModelClaim(EventModelProvenance.Declared, "Async")), options)!;
        hotspot[propertyName(options, "Role")] = name(options, "SomeFutureRole");
        slice[propertyName(options, "Hotspots")]!.AsArray().Add(hotspot);

        var hint = JsonSerializer.SerializeToNode(new InferredHintDescriptor(EventModelRole.Pattern, "Inline"), options)!;
        hint[propertyName(options, "Role")] = name(options, "SomeFutureRole");
        slice[propertyName(options, "InferredHints")]!.AsArray().Add(hint);

        return json.ToJsonString();
    }

    [Fact]
    public void a_role_this_build_does_not_know_is_left_out_and_the_rest_of_the_model_is_read()
    {
        var read = JsonSerializer.Deserialize<EventModelDescriptor>(fromANewerWriter(CritterWatchWire), CritterWatchWire)!;
        var slice = read.Slices.Single();

        slice.ClaimedBy.ShouldBe(new Dictionary<EventModelRole, EventModelProvenance>
        {
            [EventModelRole.CommandType] = EventModelProvenance.Derived,
            [EventModelRole.AggregateTypes] = EventModelProvenance.Declared,
        });

        // The disagreement is still shown, with its text; only the role it names is unknown here
        slice.Hotspots.Count.ShouldBe(2);
        slice.Hotspots[0].Role.ShouldBe(EventModelRole.AggregateTypes);
        slice.Hotspots[1].Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        slice.Hotspots[1].Role.ShouldBeNull();
        slice.Hotspots[1].Text.ShouldNotBeNullOrEmpty();

        // A hint names nothing without its role
        slice.InferredHints.ShouldHaveSingleItem().Role.ShouldBe(EventModelRole.AggregateTypes);
    }

    [Fact]
    public void under_the_stj_defaults_an_unknown_claimed_by_key_is_left_out_too()
    {
        // Under the defaults a hotspot's and a hint's role are numbers, which read whatever the value; the ClaimedBy
        // key is a name either way
        var read = JsonSerializer.Deserialize<EventModelDescriptor>(fromANewerWriter(Defaults), Defaults)!;
        var slice = read.Slices.Single();

        slice.ClaimedBy.Keys.ShouldBe(new[] { EventModelRole.CommandType, EventModelRole.AggregateTypes }, ignoreOrder: true);
        slice.Hotspots.Count.ShouldBe(2);
        slice.InferredHints.Count.ShouldBe(1);
    }

    /// <summary>
    /// jasperfx#1449: read from a stream, as Marten reads a stored document, the reader STJ hands a converter is not
    /// on its final block, although the whole value is buffered for it. ClaimedBy skipped past each value with
    /// <c>Skip()</c>, which refuses any such reader, so the first entry threw and the whole model was lost.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_model_read_from_a_stream_keeps_its_claimed_by(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : Defaults;

        var read = await readFromAStream(JsonSerializer.Serialize(model(), options), options);

        read.Slices.Single().ClaimedBy.ShouldBe(model().Slices.Single().ClaimedBy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_newer_writer_read_from_a_stream_has_its_unknown_roles_left_out(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : Defaults;

        // SomeFutureRole as fromANewerWriter puts it, and another unknown entry whose value is more than a name or a
        // number, which the converter skips whole
        var json = JsonNode.Parse(fromANewerWriter(options))!;
        json[propertyName(options, "Slices")]![0]![propertyName(options, "ClaimedBy")]![name(options, "AnotherFutureRole")] =
            new JsonObject { ["provenance"] = "Declared", ["keys"] = new JsonArray("cartId") };

        var read = await readFromAStream(json.ToJsonString(), options);
        var slice = read.Slices.Single();

        slice.ClaimedBy.ShouldBe(new Dictionary<EventModelRole, EventModelProvenance>
        {
            [EventModelRole.CommandType] = EventModelProvenance.Derived,
            [EventModelRole.AggregateTypes] = EventModelProvenance.Declared,
        });
        slice.Hotspots.Count.ShouldBe(2);
    }

    private static async Task<EventModelDescriptor> readFromAStream(string json, JsonSerializerOptions options)
    {
        // A small buffer, so that no reader STJ hands a converter is on its final block, whatever the model's size.
        // With the default 16 KB buffer, a model of a few hundred slices fails the same way.
        var smallBuffer = new JsonSerializerOptions(options) { DefaultBufferSize = 16 };

        using var forTheSynchronousRead = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var read = JsonSerializer.Deserialize<EventModelDescriptor>(forTheSynchronousRead, smallBuffer)!;

        using var forTheAsynchronousRead = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var readAsynchronously = (await JsonSerializer.DeserializeAsync<EventModelDescriptor>(forTheAsynchronousRead, smallBuffer))!;
        readAsynchronously.Slices.Single().ClaimedBy.ShouldBe(read.Slices.Single().ClaimedBy);

        return read;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void what_is_written_is_what_was_written_before(bool critterWatchWire)
    {
        var options = critterWatchWire ? CritterWatchWire : Defaults;
        var json = JsonSerializer.Serialize(model(), options);

        // Byte for byte what the options alone write for these members, and what reads back
        var slice = JsonNode.Parse(json)![propertyName(options, "Slices")]![0]!;
        var original = model().Slices.Single();

        slice[propertyName(options, "ClaimedBy")]!.ToJsonString()
            .ShouldBe(JsonSerializer.Serialize((IReadOnlyDictionary<EventModelRole, EventModelProvenance>)original.ClaimedBy, options));
        slice[propertyName(options, "InferredHints")]!.ToJsonString()
            .ShouldBe(JsonSerializer.Serialize(original.InferredHints, options));
        slice[propertyName(options, "Hotspots")]![0]![propertyName(options, "Role")]!.ToJsonString()
            .ShouldBe(JsonSerializer.Serialize(EventModelRole.AggregateTypes, options));

        var back = JsonSerializer.Deserialize<EventModelDescriptor>(json, options)!.Slices.Single();
        back.ClaimedBy.ShouldBe(original.ClaimedBy);
        back.InferredHints.ShouldBe(original.InferredHints);
        back.Hotspots.Single().Role.ShouldBe(EventModelRole.AggregateTypes);
    }

    [Fact]
    public void a_hotspot_with_no_role_still_round_trips()
    {
        var hotspot = HotspotDescriptor.Question("Who decides?");
        foreach (var options in new[] { CritterWatchWire, Defaults })
        {
            JsonSerializer.Deserialize<HotspotDescriptor>(JsonSerializer.Serialize(hotspot, options), options)!
                .Role.ShouldBeNull();
        }
    }
}
