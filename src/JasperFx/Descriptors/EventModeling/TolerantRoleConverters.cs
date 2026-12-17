using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace JasperFx.Events.EventModeling;

// jasperfx#1429. An EventModelRole goes on the wire by name: as a ClaimedBy key always, and as a hotspot's or an
// inferred hint's role under a JsonStringEnumConverter (CritterWatch's wire). A reader one release behind a writer
// that added a role (ViewLifecycle, ReadKeys) threw on the name it did not know and lost the whole model. These
// converters read what they know and leave out what they do not; what they write is exactly what the options would
// have written without them, so the wire does not change.

internal static class RoleWire
{
    internal static JsonConverter<T> ConverterFor<T>(JsonSerializerOptions options)
        => (JsonConverter<T>)options.GetTypeInfo(typeof(T)).Converter;

    internal static JsonTypeInfo<T> TypeInfoFor<T>(JsonSerializerOptions options)
        => (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    /// <summary>
    /// A role or provenance this build does not know: a name its converter refuses, or a token it cannot read.
    /// </summary>
    internal static bool IsUnknownValue(Exception e) => e is JsonException or InvalidOperationException;
}

/// <summary>
/// <see cref="HotspotDescriptor.Role"/>: a role this build does not know reads as no role. The hotspot itself, and
/// its text, are kept.
/// </summary>
internal sealed class TolerantHotspotRoleConverter : JsonConverter<EventModelRole?>
{
    public override EventModelRole? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        try
        {
            return RoleWire.ConverterFor<EventModelRole>(options).Read(ref reader, typeof(EventModelRole), options);
        }
        catch (Exception e) when (RoleWire.IsUnknownValue(e))
        {
            return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, EventModelRole? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        RoleWire.ConverterFor<EventModelRole>(options).Write(writer, value.Value, options);
    }
}

/// <summary>
/// <see cref="EventModelSliceDescriptor.ClaimedBy"/>: an entry whose role (or provenance) this build does not know
/// is left out. <see cref="EventModelSliceDescriptor.ProvenanceFor"/> then falls back to the slice's provenance for
/// it, which is what a reader that has never heard of the role can do with it anyway.
/// </summary>
internal sealed class TolerantClaimedByConverter : JsonConverter<IReadOnlyDictionary<EventModelRole, EventModelProvenance>>
{
    public override IReadOnlyDictionary<EventModelRole, EventModelProvenance>? Read(ref Utf8JsonReader reader,
        Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException($"Expected an object for {nameof(EventModelSliceDescriptor.ClaimedBy)}, not {reader.TokenType}");
        }

        var roles = RoleWire.ConverterFor<EventModelRole>(options);
        var provenances = RoleWire.ConverterFor<EventModelProvenance>(options);
        var claimedBy = new Dictionary<EventModelRole, EventModelProvenance>();

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            EventModelRole? role;
            try
            {
                role = roles.ReadAsPropertyName(ref reader, typeof(EventModelRole), options);
            }
            catch (Exception e) when (RoleWire.IsUnknownValue(e))
            {
                role = null;
            }

            reader.Read();

            EventModelProvenance? provenance;
            try
            {
                provenance = provenances.Read(ref reader, typeof(EventModelProvenance), options);
            }
            catch (Exception e) when (RoleWire.IsUnknownValue(e))
            {
                provenance = null;
            }

            // Past whatever the value was, should a later writer ever put more than a name or a number there.
            // TrySkip, not Skip (jasperfx#1449): read from a stream, the reader is not on its final block, and Skip
            // refuses such a reader outright. STJ buffers the whole ClaimedBy value before it calls a converter, so
            // the value's end is always in the buffer.
            if (!reader.TrySkip())
            {
                throw new JsonException($"The {nameof(EventModelSliceDescriptor.ClaimedBy)} value is not all in the buffer");
            }

            if (role is not null && provenance is not null)
            {
                claimedBy[role.Value] = provenance.Value;
            }
        }

        return claimedBy;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<EventModelRole, EventModelProvenance> value,
        JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value,
            RoleWire.TypeInfoFor<IReadOnlyDictionary<EventModelRole, EventModelProvenance>>(options));
}

/// <summary>
/// <see cref="EventModelSliceDescriptor.InferredHints"/>: a hint whose role this build does not know is left out,
/// since a hint names nothing without its role.
/// </summary>
internal sealed class TolerantInferredHintsConverter : JsonConverter<IReadOnlyList<InferredHintDescriptor>>
{
    public override IReadOnlyList<InferredHintDescriptor>? Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException($"Expected an array for {nameof(EventModelSliceDescriptor.InferredHints)}, not {reader.TokenType}");
        }

        var typeInfo = RoleWire.TypeInfoFor<InferredHintDescriptor>(options);
        using var document = JsonDocument.ParseValue(ref reader);

        var hints = new List<InferredHintDescriptor>();
        foreach (var element in document.RootElement.EnumerateArray())
        {
            try
            {
                if (element.Deserialize(typeInfo) is { } hint) hints.Add(hint);
            }
            catch (Exception e) when (RoleWire.IsUnknownValue(e))
            {
                // A role this build does not know
            }
        }

        return hints;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<InferredHintDescriptor> value,
        JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, RoleWire.TypeInfoFor<IReadOnlyList<InferredHintDescriptor>>(options));
}
